// N.I.N.A. Polaris
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This program is free software: you can redistribute it and/or modify it
// under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT
// ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or
// FITNESS FOR A PARTICULAR PURPOSE. See the GNU Affero General Public License
// for more details. You should have received a copy of the license along with
// this program. If not, see <https://www.gnu.org/licenses/>.

using NINA.Core.Enum;

namespace NINA.Polaris.Services;

/// <summary>
/// Automated meridian flip orchestrator.
///
/// Math (LST + hour angle + time-to-meridian) is static so it can be
/// unit-tested without any equipment. The runtime flip workflow:
///   1. Wait for the exposure in progress to end, still guided, then stop
///      guiding
///   2. Re-slew to the current target, mount firmware flips when crossing
///      the meridian threshold; a mount that reports its pier side and stays
///      on the same one has not flipped, and the flip is tried again later
///   3. Wait for IsSlewing to clear + settle delay
///   4. Plate solve + center via SlewCenterService
///   5. Optional auto-focus after flip (filter offsets may shift focus)
///   6. Start guiding again and wait for it to settle, so the next
///      exposure starts guided
///
/// The service is driven by the SequenceEngine between frames. It only
/// reads mount state, never holds it for long, so a manual flip can be
/// triggered at any time without conflicting with the sequence.
/// </summary>
public class MeridianFlipService {
    private readonly EquipmentManager _equip;
    // Pause/resume target the ACTIVE guider (PHD2 or the native guider), not
    // PHD2 specifically, so the flip works the same with either backend.
    private readonly ActiveGuiderProvider _guiders;
    private readonly SlewCenterService _slewCenter;
    private readonly AutoFocusService _autoFocus;
    private readonly ProfileService _profile;
    private readonly CaptureProgressService _captureProgress;
    private readonly ILogger<MeridianFlipService> _logger;

    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;

    public MeridianFlipSettings Settings { get; private set; } = new();
    public MeridianFlipState State { get; private set; } = MeridianFlipState.Idle;
    public DateTime? LastFlipAt { get; private set; }
    public string? LastFlipError { get; private set; }
    public int FlipsCompleted { get; private set; }

    /// <summary>Set when the last flip did not happen (the re-slew failed, or
    /// left the mount on the pier side it started on): no new attempt before
    /// this time. Null once the attempts are used up, or after a success.</summary>
    public DateTime? RetryNotBefore { get; private set; }

    /// <summary>When the LIVE stacking auto flip will run, while one is armed
    /// for the target being stacked; null otherwise. Set by
    /// <see cref="MeridianFlipAutoLiveService"/>, read by the LIVE capture loop
    /// so it does not open an exposure the flip would cut short.</summary>
    public DateTime? LiveFlipDueUtc { get; set; }

    /// <summary>When the current flip started to move the mount, or null
    /// before it does.</summary>
    private DateTime? _moveStartedUtc;

    /// <summary>True when the flip in progress had already started to move the
    /// mount at <paramref name="utc"/>. A frame whose exposure ended before
    /// that was taken guided on a still mount and is good.</summary>
    public bool MountMovedBefore(DateTime utc) => _moveStartedUtc is { } m && m < utc;

    /// <summary>How far ahead of the LIVE flip the capture loop stops opening
    /// exposures, on top of the exposure length: the download, and the poll of
    /// the auto flip service.</summary>
    internal static readonly TimeSpan LiveFlipMargin = TimeSpan.FromSeconds(15);

    /// <summary>How long after the LIVE flip time the capture loop keeps
    /// waiting for the flip to start, before it goes back to imaging.</summary>
    internal static readonly TimeSpan LiveFlipGrace = TimeSpan.FromSeconds(90);

    /// <summary>Should the LIVE loop hold the next exposure for the flip? Yes
    /// when the flip is due before the exposure would end, and until a little
    /// after the flip time, so the flip starts with no exposure open.</summary>
    internal static bool HoldLiveExposureForFlip(DateTime nowUtc, DateTime? flipDueUtc, double exposureSeconds) {
        if (flipDueUtc is not { } due) return false;
        if (due < nowUtc - LiveFlipGrace) return false;
        return due < nowUtc + TimeSpan.FromSeconds(Math.Max(0, exposureSeconds)) + LiveFlipMargin;
    }

    /// <summary>Settle used when guiding starts again after the flip.</summary>
    internal const double GuideSettlePixels = 1.5;
    internal const int GuideSettleSeconds = 10;
    internal const int GuideSettleTimeoutSeconds = 60;

    /// <summary>How long to wait before re-slewing again after a mount that
    /// stayed on its side of the pier.</summary>
    internal static readonly TimeSpan StayedOnSideRetry = TimeSpan.FromMinutes(2);

    /// <summary>How long to wait before trying again after a flip whose
    /// re-slew failed (the mount refused the GoTo).</summary>
    internal static readonly TimeSpan FailedFlipRetry = TimeSpan.FromMinutes(1);

    /// <summary>Attempts at one flip before giving up and leaving it to the
    /// operator (and to the safety guard's past-meridian limit).</summary>
    internal const int MaxFlipAttempts = 15;

    /// <summary>Consecutive attempts that did not flip, for the current flip.</summary>
    public int FailedAttempts { get; private set; }
    private DateTime? _lastFailureAt;

    /// <summary>When to try again after an attempt that did not flip, or null
    /// when the attempts are used up.
    ///
    /// <para>A failed re-slew used to end the flip for good: no retry time was
    /// set, so the LIVE auto-flip marked the crossing as handled and never came
    /// back to it. On a ZWO AM5 at five minutes past the meridian the GoTo was
    /// refused, tracking stopped, guiding lost the star, and the session sat
    /// past the meridian until the operator flipped by hand a few minutes later
    /// (frames of 2026-11-05 and 2026-11-07, both at HA +5 min). The same flip
    /// a few minutes on succeeded, so the answer is to keep trying.</para></summary>
    internal static DateTime? NextAttemptAfter(int failedAttempts, DateTime nowUtc, TimeSpan wait)
        => failedAttempts >= MaxFlipAttempts ? null : nowUtc + wait;

    public MeridianFlipService(EquipmentManager equip, ActiveGuiderProvider guiders, SlewCenterService slewCenter,
        AutoFocusService autoFocus, ProfileService profile, CaptureProgressService captureProgress,
        ILogger<MeridianFlipService> logger) {
        _equip = equip;
        _guiders = guiders;
        _slewCenter = slewCenter;
        _autoFocus = autoFocus;
        _profile = profile;
        _captureProgress = captureProgress;
        _logger = logger;
        LoadSettingsForActiveRig();
        _profile.EquipmentProfileActivated += _ => {
            // Never swap the settings out from under a flip in progress.
            if (State == MeridianFlipState.Idle) LoadSettingsForActiveRig();
        };
    }

    /// <summary>
    /// The settings saved on the active rig, or the defaults when it has none.
    ///
    /// <para>They used to live only in memory, so every restart of the host,
    /// an update included, quietly turned the AUTORUN flip back off. The
    /// operator saw "Meridian in" instead of "Flip in" and a run that tracked
    /// on past the meridian with no flip (issue #30, after the update).</para>
    /// </summary>
    private void LoadSettingsForActiveRig() {
        try {
            var saved = _profile.ActiveEquipmentProfile.MeridianFlip;
            UpdateSettings(saved?.Clone() ?? new MeridianFlipSettings());
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Could not load the meridian flip settings for the active rig");
        }
    }

    /// <summary>Drop a run's temporary override (PLAN) and go back to what the
    /// operator saved on the active rig.</summary>
    public void RestoreSavedSettings() => LoadSettingsForActiveRig();

    /// <summary>Apply settings the operator chose and keep them on the active
    /// rig. <see cref="UpdateSettings"/> alone is for a run's own temporary
    /// override (PLAN), which must not outlive the run.</summary>
    public void SaveSettings(MeridianFlipSettings settings) {
        UpdateSettings(settings);
        try {
            var copy = Settings.Clone();
            _profile.UpdateEquipmentProfile(_profile.ActiveEquipmentProfile.Id, r => r.MeridianFlip = copy);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Could not persist the meridian flip settings");
        }
    }

    /// <summary>
    /// Block until no exposure is integrating, so the flip's slew never fires
    /// mid-frame — the mount will not move during a capture anyway, and a slew
    /// then would ruin the sub. The caller has already set State away from Idle,
    /// so the LIVE loop's ShouldPause() is holding off the NEXT exposure while
    /// this waits out the current one. Bounded: a capture wedged in the driver
    /// must not park the flip past the meridian limit forever, so after the cap
    /// we proceed and let the frame be the price of a safe flip.
    /// </summary>
    internal async Task WaitForExposureIdleAsync(CancellationToken ct) {
        var snap = _captureProgress.Snapshot();
        if (!snap.Active) return;
        // Wait at most a little longer than the exposure that is running, with a
        // hard ceiling so a stuck capture can't block the flip indefinitely.
        double expSec = snap.ExposureSeconds > 0 ? snap.ExposureSeconds : 30;
        var deadline = DateTime.UtcNow.AddSeconds(Math.Min(expSec + 15, 300));
        _logger.LogInformation(
            "Meridian flip: waiting for the current {Exp:F0}s exposure to finish before slewing",
            expSec);
        while (_captureProgress.Snapshot().Active && DateTime.UtcNow < deadline) {
            try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
        }
        if (_captureProgress.Snapshot().Active) {
            _logger.LogWarning(
                "Meridian flip: exposure still active after the wait cap — proceeding with the flip anyway");
        }
    }

    public void UpdateSettings(MeridianFlipSettings settings) {
        // Defensive normalisation
        if (settings.MinutesAfterMeridian < 0) settings.MinutesAfterMeridian = 0;
        if (settings.MinutesAfterMeridian > 60) settings.MinutesAfterMeridian = 60;
        if (settings.PauseBeforeMeridianMinutes < 0) settings.PauseBeforeMeridianMinutes = 0;
        if (settings.RecenterToleranceArcsec < 1) settings.RecenterToleranceArcsec = 1;
        if (settings.SettleSecondsAfterFlip < 0) settings.SettleSecondsAfterFlip = 0;
        // Safety-guard normalisation (anti cable-wrap + guide circuit breaker).
        if (settings.MaxMinutesPastMeridian < 0) settings.MaxMinutesPastMeridian = 0;
        if (settings.MaxMinutesPastMeridian > 720) settings.MaxMinutesPastMeridian = 720;
        if (settings.MaxConsecutiveGuideFailures < 0) settings.MaxConsecutiveGuideFailures = 0;
        Settings = settings;
    }

    /// <summary>
    /// Compute approximate Greenwich Mean Sidereal Time (in hours, 0-24) for a
    /// given UTC instant. Based on the Meeus formula (USNO Astronomical Almanac).
    /// Accurate to ~1 second within ±50 years of J2000.
    /// </summary>
    public static double ComputeGmstHours(DateTime utc) {
        // Julian Date
        double jd = ToJulianDate(utc);
        double t = (jd - 2451545.0) / 36525.0;

        // GMST in degrees (Meeus eq. 12.4)
        double gmstDeg = 280.46061837
                        + 360.98564736629 * (jd - 2451545.0)
                        + t * t * 0.000387933
                        - t * t * t / 38710000.0;

        gmstDeg = ((gmstDeg % 360) + 360) % 360;
        return gmstDeg / 15.0; // hours
    }

    /// <summary>
    /// Local Sidereal Time in hours (0–24) for a given UTC and longitude
    /// (degrees east positive).
    /// </summary>
    public static double ComputeLstHours(DateTime utc, double longitudeDeg) {
        double gmst = ComputeGmstHours(utc);
        double lst = gmst + longitudeDeg / 15.0;
        return ((lst % 24) + 24) % 24;
    }

    /// <summary>The RA of date, the one the hour angle is measured on, of a
    /// J2000 position (every RA Polaris holds above the mount backends is
    /// J2000). The difference is about 1.4 minutes of hour angle in 2026.</summary>
    public static double RaOfDate(double raJ2000Hours, double decJ2000Deg)
        => NINA.Core.Utility.EquatorialEpoch.J2000ToJNow(raJ2000Hours, decJ2000Deg, DateTime.UtcNow).RaHours;

    /// <summary>
    /// Hours until the given RA of date crosses the meridian (HA = 0).
    ///   HA = LST − RA       (hours, signed in -12..+12)
    /// If HA &lt; 0, target is east of meridian (rising)  → time-to-meridian = -HA
    /// If HA &gt; 0, target is west of meridian (already passed) → time-to-next = 24 - HA
    /// </summary>
    public static double HoursUntilMeridian(double raHours, DateTime utc, double longitudeDeg) {
        double lst = ComputeLstHours(utc, longitudeDeg);
        double ha = lst - raHours;
        // Normalise HA to -12..+12
        while (ha > 12) ha -= 24;
        while (ha < -12) ha += 24;
        if (ha <= 0) return -ha; // rising target, meridian crossing is in (0..12]
        return 24 - ha;          // already past, wraps to next sidereal day
    }

    /// <summary>
    /// Signed hours until the flip point (HA = MinutesAfterMeridian/60) for a
    /// target at <paramref name="raHours"/>, an RA of date (see
    /// <see cref="RaOfDate"/>). Positive = the flip is still in
    /// the future; negative = the target is already past the flip point (or a
    /// flip just happened). The UI shows a countdown when this is a small
    /// positive value; the auto-flip service triggers when it crosses 0.
    /// </summary>
    public static double HoursUntilFlip(double raHours, DateTime utc,
            double longitudeDeg, double minutesAfterMeridian) {
        double lst = ComputeLstHours(utc, longitudeDeg);
        double ha = lst - raHours;
        while (ha > 12) ha -= 24;
        while (ha < -12) ha += 24;
        return minutesAfterMeridian / 60.0 - ha;
    }

    /// <summary>Minutes past the flip point the mount has to keep tracking:
    /// a refused flip is retried for several minutes (<see cref="RetryNotBefore"/>).</summary>
    internal const double DriverLimitMarginMinutes = 15;

    /// <summary>
    /// A mount whose own driver stops tracking at its meridian limit before
    /// Polaris gets to flip: the flip GoTo is then refused, the star drifts out
    /// and guiding is lost (a ZWO AM5 with "After Meridian" = STOP and a 0°
    /// limit, 2026-11-05 and 2026-11-07). Returns the warning to show, or null
    /// when the driver keeps tracking long enough. The limit is in degrees of
    /// hour angle past the meridian (4 min each).
    /// </summary>
    public static string? DriverStopsBeforeFlip(bool stopsAtLimit, double limitDeg,
            double minutesAfterMeridian) {
        if (!stopsAtLimit) return null;
        if (limitDeg * 4.0 >= minutesAfterMeridian + DriverLimitMarginMinutes) return null;
        return $"The mount's driver stops tracking {limitDeg:0.#}° past the meridian (\"After Meridian\" is STOP), "
            + $"before the meridian flip at {minutesAfterMeridian:0.#} min past it, so the flip will be refused. "
            + "Set \"After Meridian\" to TRACK in RIGS → INDI Control Panel.";
    }

    private string? _loggedMountWarning;

    /// <summary>
    /// <see cref="DriverStopsBeforeFlip"/> for the connected mount, when a
    /// meridian flip is turned on (AUTORUN or LIVE). Null otherwise. Logged
    /// once each time it changes.
    /// </summary>
    public string? MountMeridianWarning() {
        string? warning = null;
        if ((Settings.Enabled || Settings.AutoFlipDuringLiveStack)
                && _equip.Telescope is NINA.INDI.Devices.IndiTelescope scope
                && scope.IsConnected
                && scope.DriverMeridianLimit is { } limit) {
            warning = DriverStopsBeforeFlip(limit.StopsAtLimit, limit.LimitDeg, Settings.MinutesAfterMeridian);
        }
        if (warning != _loggedMountWarning) {
            _loggedMountWarning = warning;
            if (warning != null) _logger.LogWarning("Meridian flip: {Warning}", warning);
        }
        return warning;
    }

    /// <summary>
    /// How long to hold before opening the shutter on an exposure of this
    /// length, so that it does not run past the flip point. Zero when it is
    /// safe to start now.
    ///
    /// <para>Without this, the only question asked was "is a flip due at this
    /// instant", which a five minute exposure started at meridian plus two
    /// answers with "no" and then spends until meridian plus seven tracking
    /// past the point the operator set. Reported from the field with a five
    /// minute setting: the operator stopped the run by hand rather than find
    /// out whether the mount would reach the tripod.</para>
    ///
    /// <para>The wait is always shorter than one exposure: it is only ever
    /// returned when the exposure is longer than the time remaining, and what
    /// it returns is that remaining time. So a run gives up at most one
    /// exposure's worth of sky, once, at the flip.</para>
    /// </summary>
    public TimeSpan WaitBeforeExposure(double raHours, double decDeg, double exposureSeconds) {
        if (!Settings.Enabled || exposureSeconds <= 0) return TimeSpan.Zero;
        if (_equip.Telescope == null || !_equip.Telescope.IsConnected) return TimeSpan.Zero;

        double hours = HoursUntilFlip(RaOfDate(raHours, decDeg), DateTime.UtcNow,
            _profile.Active.Longitude, Settings.MinutesAfterMeridian);
        // Already past the flip point: ShouldFlipNow owns that case, and
        // holding here would only delay the flip it is about to perform.
        if (hours <= 0) return TimeSpan.Zero;
        // Comfortably inside the window.
        if (exposureSeconds / 3600.0 <= hours) return TimeSpan.Zero;
        return TimeSpan.FromHours(hours);
    }

    /// <summary>
    /// Does the current target require a flip *now*? True when the target has
    /// crossed the meridian by at least Settings.MinutesAfterMeridian, and no
    /// flip has completed since it did (see <see cref="FlippedSinceFlipPoint"/>).
    ///
    /// Returns false if no telescope, no settings, no target RA, or flip disabled.
    /// The target is J2000, like every target Polaris holds.
    /// </summary>
    public bool ShouldFlipNow(double targetRaHours, double targetDecDeg) {
        if (!Settings.Enabled) return false;
        if (_equip.Telescope == null || !_equip.Telescope.IsConnected) return false;
        if (RetryNotBefore is { } retry && DateTime.UtcNow < retry) return false;

        double lon = _profile.Active.Longitude;
        double lst = ComputeLstHours(DateTime.UtcNow, lon);
        double ha = lst - RaOfDate(targetRaHours, targetDecDeg);
        while (ha > 12) ha -= 24;
        while (ha < -12) ha += 24;

        // Need HA past 0 by >= MinutesAfterMeridian / 60 hours
        if (ha < Settings.MinutesAfterMeridian / 60.0 || ha >= 6.0) return false; // sanity: not way past meridian

        return !FlippedSinceFlipPoint(ha, Settings.MinutesAfterMeridian, LastFlipAt, DateTime.UtcNow);
    }

    /// <summary>
    /// Has a flip already completed since the target reached the flip point?
    ///
    /// <para>Nothing here reads the pier side, so a target still past the flip
    /// point after its flip looked due again on the next frame, and the whole
    /// routine (re-slew, settle, plate solve, autofocus when enabled) ran
    /// before every frame for the rest of the night. A slew to a new target
    /// picks the right pier side by itself, so one flip after the point is
    /// enough whatever the target.</para>
    /// </summary>
    public static bool FlippedSinceFlipPoint(double haHours, double minutesAfterMeridian,
            DateTime? lastFlipAtUtc, DateTime nowUtc) {
        if (lastFlipAtUtc == null) return false;
        double siderealHoursPast = haHours - minutesAfterMeridian / 60.0;
        var reachedAt = nowUtc - TimeSpan.FromHours(siderealHoursPast * SolarPerSidereal);
        return lastFlipAtUtc.Value >= reachedAt;
    }

    private const double SolarPerSidereal = 0.9972695663;

    internal enum FlipOutcome { Flipped, Unverified, StayedOnSide }

    /// <summary>
    /// Did the re-slew change the pier side?
    ///
    /// <para>The flip is a GoTo to the same target, and the driver decides the
    /// pier side. An EQMod Star Adventurer GTi five minutes past the meridian
    /// moved 87 steps, stayed on its side, and the flip was logged as complete:
    /// its sync points shifted the RA it works in by 18 minutes, so to the
    /// driver the target was still east.</para>
    /// </summary>
    internal static FlipOutcome Judge(PierSide before, PierSide after) {
        if (before == PierSide.pierUnknown || after == PierSide.pierUnknown) return FlipOutcome.Unverified;
        return before == after ? FlipOutcome.StayedOnSide : FlipOutcome.Flipped;
    }

    private static string SideName(PierSide side) => side switch {
        PierSide.pierEast => "East",
        PierSide.pierWest => "West",
        _ => "unknown",
    };

    private PierSide ReadPierSide() {
        var scope = _equip.Telescope;
        if (scope == null || !scope.Capabilities.SupportsPierSide) return PierSide.pierUnknown;
        try { return scope.SideOfPier; } catch { return PierSide.pierUnknown; }
    }

    /// <summary>The pier side after the slew, read again for a few seconds
    /// while it still equals <paramref name="before"/>, in case the driver
    /// reports it a poll later than the end of the slew.</summary>
    private async Task<PierSide> PierSideAfterSlewAsync(PierSide before, CancellationToken ct) {
        var after = ReadPierSide();
        for (int i = 0; i < 6 && Judge(before, after) == FlipOutcome.StayedOnSide; i++) {
            await Task.Delay(500, ct);
            after = ReadPierSide();
        }
        return after;
    }

    /// <summary>
    /// Execute the flip workflow for the given target. Caller is responsible
    /// for guaranteeing this is invoked only when ShouldFlipNow returned true
    /// (or for manual / forced triggers). Returns true on success.
    /// </summary>
    public Task<bool> ExecuteFlipAsync(double targetRaHours, double targetDecDeg, CancellationToken ct = default)
        => ExecuteFlipAsync(targetRaHours, targetDecDeg, null, ct);

    /// <summary>When the mount's coordinates are at least this far from the
    /// solved field before a flip, in degrees, the log says that the polar
    /// alignment may be off.</summary>
    internal const double PolarAlignmentHintDeg = 0.5;

    /// <summary>
    /// Where the flip re-slews and where it recentres. The mount re-slews to
    /// its own coordinates unless a solve before the flip synced it, because
    /// only then does it agree with the sky. The recentre goes to the caller's
    /// sky position, else to the field solved before the flip, else to the
    /// mount's coordinates.
    /// </summary>
    internal static (double SlewRa, double SlewDec, double CenterRa, double CenterDec) PlanFlipTargets(
            double mountRa, double mountDec, FlipSkyTarget? sky, (double RaHours, double DecDeg)? solvedField) {
        double centerRa = mountRa, centerDec = mountDec;
        if (sky is { RaHours: double sra, DecDeg: double sdec }) { centerRa = sra; centerDec = sdec; }
        else if (solvedField is { } f) { centerRa = f.RaHours; centerDec = f.DecDeg; }
        return solvedField != null
            ? (centerRa, centerDec, centerRa, centerDec)
            : (mountRa, mountDec, centerRa, centerDec);
    }

    /// <summary>Plate-solve where the telescope points, sync the mount there
    /// and return the solved field, without moving the telescope. Null when
    /// the solve fails.</summary>
    private async Task<(double RaHours, double DecDeg)?> SolveAndSyncBeforeFlipAsync(
            double mountRa, double mountDec, CancellationToken ct) {
        State = MeridianFlipState.Recentering;
        _logger.LogInformation(
            "Meridian flip: solving the field before the flip and syncing the mount (it reports RA={Ra:F4}h Dec={Dec:F4})",
            mountRa, mountDec);
        var job = _slewCenter.StartJob(mountRa, mountDec, Settings.RecenterToleranceArcsec,
            solveAndSyncOnly: true);
        while (job.State != SlewCenterState.Centered
            && job.State != SlewCenterState.Failed
            && job.State != SlewCenterState.Cancelled) {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(500, ct);
        }
        if (job.State != SlewCenterState.Centered || !job.Synced
                || job.ActualRa is not double ra || job.ActualDec is not double dec) {
            _logger.LogWarning("Meridian flip: the solve before the flip did not succeed ({State}): {Error}",
                job.State, job.Error);
            return null;
        }
        double offDeg = MountSlewSafety.AngularSeparationDeg(mountRa, mountDec, ra, dec);
        if (offDeg >= PolarAlignmentHintDeg)
            _logger.LogWarning(
                "Meridian flip: the mount reported a position {Off:F2} deg away from the field the camera sees "
                + "(RA={Ra:F4}h Dec={Dec:F4}); synced it to the field. A gap this large usually means the polar alignment is off.",
                offDeg, ra, dec);
        else
            _logger.LogInformation("Meridian flip: field solved at RA={Ra:F4}h Dec={Dec:F4} ({Off:F2} deg from the mount's coordinates); mount synced",
                ra, dec, offDeg);
        return (ra, dec);
    }

    /// <summary>
    /// Execute the flip. <paramref name="targetRaHours"/> / <paramref name="targetDecDeg"/>
    /// is where the mount re-slews; <paramref name="sky"/>, when given, says
    /// where the field really is on the sky and whether to solve and sync
    /// before the flip.
    ///
    /// <para>A caller that only knows the mount's own coordinates (the LIVE
    /// stacking auto-flip) must not recentre on them. On a mount whose polar
    /// alignment is off, the coordinates it reports drift away from the sky
    /// over a night: on 2026-12-04 two ZWO AM3s reported a field 2 and 3
    /// degrees from where the camera was, and the post-flip plate solve then
    /// centred the telescope exactly on that wrong spot, so no frame after the
    /// flip lined up with the stack. Solving and syncing before the flip makes
    /// the mount agree with the sky, and the recentre goes to the field the
    /// stack was built on.</para>
    /// </summary>
    public async Task<bool> ExecuteFlipAsync(double targetRaHours, double targetDecDeg,
            FlipSkyTarget? sky, CancellationToken ct) {
        lock (_stateLock) {
            if (State != MeridianFlipState.Idle) {
                _logger.LogWarning("ExecuteFlipAsync called while state={State}", State);
                return false;
            }
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // The attempt count belongs to one flip: an hour after the last
            // failure this is another target or another night.
            if (_lastFailureAt is { } lf && DateTime.UtcNow - lf > TimeSpan.FromHours(1)) FailedAttempts = 0;
            State = MeridianFlipState.Pausing;
            LastFlipError = null;
            RetryNotBefore = null;
            _moveStartedUtc = null;
        }

        // Capture the active guider once so pause + resume target the same
        // backend even if the active rig were swapped mid-flip.
        var guider = _guiders.Active;
        bool wasGuiding = false;
        bool? trackingBefore = null;
        try {
            // 1. Never slew mid-exposure, and keep guiding until it ends. State
            // is already non-Idle, so the LIVE loop is holding off the next
            // exposure; the one still running finishes guided and is kept.
            // Guiding used to be paused first, so the end of that exposure ran
            // unguided and the frame was lost at every flip.
            await WaitForExposureIdleAsync(_cts!.Token);

            // 1b. Stop the guider. After the flip and the recentre the guide
            // star is somewhere else on the guide camera, so guiding starts
            // again from scratch rather than resuming on the old lock position.
            if (guider.IsConnected && guider.IsGuiding) {
                _logger.LogInformation("Meridian flip: stopping guider ({Backend})", guider.Backend);
                wasGuiding = true;
                try { await guider.StopAsync(); } catch (Exception ex) {
                    _logger.LogWarning(ex, "Guider stop failed (continuing)");
                }
            }

            // 1c. Where the field is on the sky, and the mount synced to it.
            (double RaHours, double DecDeg)? solvedField = null;
            bool solveTried = sky is { SolveAndSyncFirst: true } && Settings.RecenterAfterFlip
                && _equip.Camera != null && _equip.Telescope != null;
            if (solveTried) {
                solvedField = await SolveAndSyncBeforeFlipAsync(targetRaHours, targetDecDeg, _cts.Token);
                if (solvedField == null)
                    _logger.LogWarning(sky!.RaHours != null && sky.DecDeg != null
                        ? "Meridian flip: the solve before the flip failed, so the mount re-slews to its own coordinates "
                          + "and the recentre goes to the stack's field."
                        : "Meridian flip: the solve before the flip failed and the stack's field is unknown, so the recentre "
                          + "uses the mount's coordinates. If the polar alignment is off, they may not match the sky.");
            }
            var plan = PlanFlipTargets(targetRaHours, targetDecDeg, sky, solvedField);
            targetRaHours = plan.SlewRa;
            targetDecDeg = plan.SlewDec;
            double centerRa = plan.CenterRa, centerDec = plan.CenterDec;

            // 2. Re-slew to target, mount firmware decides to flip based on its own
            // meridian-limit configuration. Most ASCOM/INDI mounts auto-flip on any
            // slew that crosses the limit.
            State = MeridianFlipState.Slewing;
            if (_equip.Telescope == null) throw new InvalidOperationException("Telescope disconnected");

            var pierBefore = ReadPierSide();
            trackingBefore = ReadTracking();
            _moveStartedUtc = DateTime.UtcNow;
            _logger.LogInformation("Meridian flip: re-slewing to RA={Ra:F4} Dec={Dec:F4} (pier side {Pier}, attempt {N})",
                targetRaHours, targetDecDeg, SideName(pierBefore), FailedAttempts + 1);
            await _equip.Telescope.SlewAsync(targetRaHours, targetDecDeg, _cts!.Token);
            await WaitForSlewComplete(_cts.Token);

            var pierAfter = await PierSideAfterSlewAsync(pierBefore, _cts.Token);
            if (Judge(pierBefore, pierAfter) == FlipOutcome.StayedOnSide) {
                int attempts = FailedAttempts + 1;
                var retryAt = NextAttemptAfter(attempts, DateTime.UtcNow, StayedOnSideRetry);
                _logger.LogWarning(
                    "Meridian flip: the mount is still on the {Pier} side of the pier after the re-slew (attempt {N}); its driver " +
                    "judged the target reachable without a flip. Imaging carries on; {Next}. " +
                    "If this repeats, check the mount's meridian limit and its sync / alignment points.",
                    SideName(pierAfter), attempts,
                    retryAt == null ? "no further automatic attempts" : $"the flip is tried again in {StayedOnSideRetry.TotalMinutes:F0} min");
                await RestoreTrackingAsync(trackingBefore);
                if (wasGuiding) await RestartGuidingAsync(guider, waitForSettle: true, _cts.Token);
                lock (_stateLock) {
                    State = MeridianFlipState.Idle;
                    FailedAttempts = attempts;
                    _lastFailureAt = DateTime.UtcNow;
                    LastFlipError = retryAt == null
                        ? $"The mount stayed on the {SideName(pierAfter)} side of the pier after {attempts} attempts; flip it by hand"
                        : $"The mount stayed on the {SideName(pierAfter)} side of the pier; trying again in {StayedOnSideRetry.TotalMinutes:F0} min";
                    RetryNotBefore = retryAt;
                }
                return false;
            }

            // 3. Settle delay (mount-mechanical & cable wrap)
            if (Settings.SettleSecondsAfterFlip > 0) {
                State = MeridianFlipState.Settling;
                _logger.LogInformation("Meridian flip: settling for {Sec}s", Settings.SettleSecondsAfterFlip);
                await Task.Delay(TimeSpan.FromSeconds(Settings.SettleSecondsAfterFlip), _cts.Token);
            }

            // 4. Plate solve + recenter
            if (Settings.RecenterAfterFlip && _equip.Camera != null) {
                State = MeridianFlipState.Recentering;
                _logger.LogInformation("Meridian flip: recentering via plate solve on RA={Ra:F4}h Dec={Dec:F4}",
                    centerRa, centerDec);
                // Center-only: the flip slew just went to the target, so the
                // first step is a solve, never another GoTo. A GoTo here, with
                // the mount's coordinates off the sky, could swing it back to
                // the side it came from.
                var job = _slewCenter.StartJob(centerRa, centerDec, Settings.RecenterToleranceArcsec,
                    skipInitialSlew: true);
                while (job.State != SlewCenterState.Centered
                    && job.State != SlewCenterState.Failed
                    && job.State != SlewCenterState.Cancelled) {
                    _cts.Token.ThrowIfCancellationRequested();
                    await Task.Delay(500, _cts.Token);
                }
                if (job.State != SlewCenterState.Centered) {
                    _logger.LogWarning("Recenter did not converge ({State}): {Error}", job.State, job.Error);
                }
            }

            // 5. Optional auto-focus after flip
            if (Settings.AutoFocusAfterFlip && _equip.Focuser != null && _equip.Camera != null) {
                State = MeridianFlipState.AutoFocusing;
                _logger.LogInformation("Meridian flip: running auto-focus after flip");
                try {
                    // AFPORT: run with the rig's AutoFocus profile settings;
                    // only skip the confirmation frame (the flip sequence
                    // resumes imaging right away anyway).
                    _autoFocus.Start(new AutoFocusRequest { TakeConfirmationFrame = false });
                    while (_autoFocus.State == AutoFocusState.Running) {
                        _cts.Token.ThrowIfCancellationRequested();
                        await Task.Delay(1000, _cts.Token);
                    }
                } catch (Exception ex) {
                    _logger.LogWarning(ex, "Post-flip auto-focus failed, continuing");
                }
            }

            // 6. Start guiding again, and hold the capture until it settles,
            // so the first exposure after the flip is guided from its start.
            // PHD2 flips its calibration through its own setting; the native
            // guider mirrors its saved calibration for the new pier side when
            // guiding starts.
            if (wasGuiding) {
                State = MeridianFlipState.ResumingGuiding;
                await RestartGuidingAsync(guider, waitForSettle: true, _cts.Token);
            }

            lock (_stateLock) {
                State = MeridianFlipState.Idle;
                LastFlipAt = DateTime.UtcNow;
                FlipsCompleted++;
                FailedAttempts = 0;
            }
            _logger.LogInformation("Meridian flip complete (pier side {Before} -> {After})",
                SideName(pierBefore), SideName(pierAfter));
            return true;

        } catch (OperationCanceledException) {
            _logger.LogInformation("Meridian flip cancelled");
            lock (_stateLock) {
                State = MeridianFlipState.Idle;
                LastFlipError = "Cancelled";
            }
            // Start guiding again even on cancel
            if (wasGuiding) await RestartGuidingAsync(guider, waitForSettle: false, CancellationToken.None);
            return false;
        } catch (Exception ex) {
            int attempts = FailedAttempts + 1;
            var retryAt = NextAttemptAfter(attempts, DateTime.UtcNow, FailedFlipRetry);
            _logger.LogError(ex, "Meridian flip failed (attempt {N}); {Next}", attempts,
                retryAt == null ? "no further automatic attempts" : $"trying again in {FailedFlipRetry.TotalMinutes:F0} min");
            // A refused GoTo can leave the mount not tracking (a ZWO AM5 at its
            // meridian limit), and the star then drifts off while we wait to
            // try again. Put tracking back the way it was.
            await RestoreTrackingAsync(trackingBefore);
            lock (_stateLock) {
                State = MeridianFlipState.Idle;
                FailedAttempts = attempts;
                _lastFailureAt = DateTime.UtcNow;
                LastFlipError = retryAt == null
                    ? $"{ex.Message} (gave up after {attempts} attempts; flip it by hand)"
                    : $"{ex.Message} (trying again in {FailedFlipRetry.TotalMinutes:F0} min)";
                RetryNotBefore = retryAt;
            }
            if (wasGuiding) await RestartGuidingAsync(guider, waitForSettle: false, CancellationToken.None);
            return false;
        } finally {
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>Start the guider again after the flip and, when asked, wait
    /// until it has settled. A guider that does not start or settle is logged
    /// and the flip carries on: imaging resumes either way.</summary>
    private async Task RestartGuidingAsync(IGuider guider, bool waitForSettle, CancellationToken ct) {
        if (!guider.IsConnected) return;
        var settled = new TaskCompletionSource<SettleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSettled(SettleResult r) => settled.TrySetResult(r);
        guider.Settled += OnSettled;
        try {
            _logger.LogInformation("Meridian flip: starting guider again ({Backend})", guider.Backend);
            await guider.StartGuidingAsync(GuideSettlePixels, GuideSettleSeconds, GuideSettleTimeoutSeconds,
                recalibrate: false, ct);
            if (!waitForSettle) return;
            if (!guider.IsGuiding) {
                _logger.LogWarning("Meridian flip: the guider did not start guiding (state {State}); imaging resumes unguided",
                    guider.AppState);
                return;
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(GuideSettleTimeoutSeconds + 10));
            try {
                var r = await settled.Task.WaitAsync(wait.Token);
                if (r.Status == 0) _logger.LogInformation("Meridian flip: guiding settled");
                else _logger.LogWarning("Meridian flip: guiding did not settle ({Error}); imaging resumes", r.Error);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                _logger.LogWarning("Meridian flip: guiding did not settle within {Sec}s; imaging resumes",
                    GuideSettleTimeoutSeconds + 10);
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Meridian flip: starting the guider again failed");
        } finally {
            guider.Settled -= OnSettled;
        }
    }

    private bool? ReadTracking() {
        try { return _equip.Telescope is { IsConnected: true } t ? t.IsTracking : null; }
        catch { return null; }
    }

    /// <summary>After an attempt that did not flip: if the mount was tracking
    /// before it and is not now, switch tracking back on.</summary>
    private async Task RestoreTrackingAsync(bool? trackingBefore) {
        if (trackingBefore != true) return;
        var scope = _equip.Telescope;
        if (scope == null || !scope.IsConnected) return;
        try {
            if (scope.IsTracking) return;
            _logger.LogWarning("Meridian flip: the mount stopped tracking during the attempt; switching tracking back on");
            await scope.SetTrackingAsync(true);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Meridian flip: could not switch tracking back on");
        }
    }

    public void Abort() {
        lock (_stateLock) {
            _cts?.Cancel();
        }
    }

    private async Task WaitForSlewComplete(CancellationToken ct) {
        if (_equip.Telescope == null) return;
        for (int i = 0; i < 600; i++) { // up to 10 min, flip can be slow
            ct.ThrowIfCancellationRequested();
            if (!_equip.Telescope.IsSlewing) {
                await Task.Delay(500, ct); // brief settle
                return;
            }
            await Task.Delay(1000, ct);
        }
        _logger.LogWarning("Slew did not complete within 10 minutes");
    }

    private static double ToJulianDate(DateTime utc) {
        // Standard algorithm valid for Gregorian dates
        int y = utc.Year, m = utc.Month;
        int d = utc.Day;
        if (m <= 2) { y--; m += 12; }
        int a = y / 100;
        int b = 2 - a + a / 4;
        double dayFrac = (utc.Hour + (utc.Minute + (utc.Second + utc.Millisecond / 1000.0) / 60.0) / 60.0) / 24.0;
        return Math.Floor(365.25 * (y + 4716)) + Math.Floor(30.6001 * (m + 1)) + d + dayFrac + b - 1524.5;
    }
}

public class MeridianFlipSettings {
    /// <summary>Enable automatic flip during sequence execution.</summary>
    public bool Enabled { get; set; }

    /// <summary>Every field is a value, so a member-wise copy is a full one.</summary>
    public MeridianFlipSettings Clone() => (MeridianFlipSettings)MemberwiseClone();
    /// <summary>How many minutes past the meridian to wait before triggering the flip.</summary>
    public double MinutesAfterMeridian { get; set; } = 5;
    /// <summary>Minutes before the meridian at which to pause new exposures (0 = disabled).</summary>
    public double PauseBeforeMeridianMinutes { get; set; }
    /// <summary>Run plate-solve recenter after the flip.</summary>
    public bool RecenterAfterFlip { get; set; } = true;
    /// <summary>Tolerance (arcsec) for the post-flip recenter loop.</summary>
    public double RecenterToleranceArcsec { get; set; } = 30;
    /// <summary>Wait this many seconds after the flip slew before plate-solving.</summary>
    public double SettleSecondsAfterFlip { get; set; } = 5;
    /// <summary>Run auto-focus after the flip (focus often shifts after pier-side change).</summary>
    public bool AutoFocusAfterFlip { get; set; }
    /// <summary>Automatically perform the flip during LIVE stacking when the
    /// target crosses the meridian (HA past MinutesAfterMeridian). Independent
    /// of <see cref="Enabled"/> (which governs the sequencer). Driven by
    /// MeridianFlipAutoLiveService.</summary>
    public bool AutoFlipDuringLiveStack { get; set; }

    // ---- Mount safety guard (anti cable-wrap + guiding circuit breaker) ----
    // Independent of the flip flags above; protects against the failure mode
    // where the mount keeps tracking past the meridian WITHOUT a flip (cables
    // corkscrew around the head) and where a clouded-out session loops on
    // guide-star recovery forever. Driven by MountSafetyGuardService.

    /// <summary>Master switch for the safety guard. Default on; it only ever
    /// halts (stop tracking / abort), never commands a risky move.</summary>
    public bool SafetyStopEnabled { get; set; } = true;

    /// <summary>Stop tracking + abort the session if the target tracks more
    /// than this many minutes past the meridian without a flip having
    /// happened. 0 disables this guard. Default 60.</summary>
    public double MaxMinutesPastMeridian { get; set; } = 60;

    /// <summary>Stop tracking + abort the session after this many consecutive
    /// guide-star failures (lost lock / select failed) with no recovery.
    /// 0 disables the circuit breaker. Default 20.</summary>
    public int MaxConsecutiveGuideFailures { get; set; } = 20;

    /// <summary>Also park the mount (not just stop tracking) when the safety
    /// guard trips. Opt-in; default off to avoid an unexpected re-home.</summary>
    public bool ParkOnSafetyStop { get; set; }

    /// <summary>How long the OTA may sit below the flip floor during a meridian
    /// flip before the guard aborts it. A flip's transit legitimately sweeps
    /// below the horizon for a few seconds on some geometries; 0 restores the
    /// old behaviour of aborting on the first sample below.</summary>
    public double FlipTransitGraceSeconds { get; set; } = MountSlewSafety.FlipTransitGraceSeconds;

    /// <summary>Anti-crash altitude floor (degrees). While the mount is slewing,
    /// if its pointing drops below this the guard aborts the slew + stops (a
    /// wrong-way slew driving the OTA down toward the pier/tripod). 0 disables.
    /// Default 5° — below any sane imaging target, so it only ever catches a
    /// slew heading for the ground.</summary>
    public double MinAltitudeLimitDeg { get; set; } = 5.0;

    /// <summary>After a safety-guard trip, block "Go To" / slew-and-center until
    /// the mount has been re-homed (Find Home), so a post-trip slew can't run on
    /// a confused pointing model. A confirmed override still gets through.
    /// Default on.</summary>
    public bool RequireHomeAfterSafetyStop { get; set; } = true;
}

/// <summary>
/// Where the field of a flip is on the sky, when the caller knows better than
/// the mount: <see cref="RaHours"/> / <see cref="DecDeg"/> (J2000) are where
/// the post-flip recentre goes, and <see cref="SolveAndSyncFirst"/> plate-solves
/// the current field and syncs the mount before the flip slew. With no sky
/// position and a solve, the recentre goes to the solved field.
/// </summary>
public sealed record FlipSkyTarget(double? RaHours, double? DecDeg, bool SolveAndSyncFirst);

public enum MeridianFlipState {
    Idle,
    Pausing,
    Slewing,
    Settling,
    Recentering,
    AutoFocusing,
    ResumingGuiding
}