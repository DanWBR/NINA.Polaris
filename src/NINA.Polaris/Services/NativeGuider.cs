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
using NINA.Guider.Portable;
using NINA.Image.Interfaces;
using PortableGuideStep = NINA.Guider.Portable.GuideStep;

namespace NINA.Polaris.Services;

/// <summary>
/// In-process native autoguider. A drop-in alternative to the external
/// PHD2 integration, selected per-rig via <c>EquipmentProfile.GuiderDriver
/// == "native"</c>. Drives the rig's own guide camera + mount pulse
/// guiding through the ported PHD2 math in <c>NINA.Guider.Portable</c>.
///
/// <para>Implements <see cref="IGuider"/> so GuiderEndpoints, the status
/// WebSocket and the GUIDE tab consume it identically to PHD2. The DTO
/// shapes it emits (<see cref="GuideStep"/>, <see cref="SettleResult"/>,
/// <see cref="CalibrationData"/>) are the existing PHD2 records, so the
/// WebSocket JSON is byte-identical.</para>
///
/// <para>Scope: single- or multi-star centroid, RA+Dec calibration,
/// per-axis algorithms (Hysteresis/ResistSwitch/Lowpass/Lowpass2),
/// pulse guide (INDI/ASCOM/Alpaca), Dec backlash compensation, basic
/// dither. Deferred: pier-side/parity, ZFilter/GaussianProcess.</para>
/// </summary>
public sealed partial class NativeGuider : IGuider, IDisposable {
    private readonly EquipmentManager _equipment;
    private readonly ProfileService _profiles;
    private readonly ILogger<NativeGuider> _logger;

    private const int MaxSteps = 300;
    private const double Deg2Rad = Math.PI / 180.0;
    // Star search half-window (px) around the lock position each frame.
    private const int SearchRegion = 15;
    // GUIDEREC: how far the per-frame search may widen while the star is lost.
    // Capped because GuideStar.Find takes the BRIGHTEST peak in the window — search
    // too wide and it locks a neighbour, and the jump lands as a correction that
    // walks the target out of frame. Past this, re-acquisition takes over (it picks
    // by proximity, so it can look further safely).
    private const int MaxRecoverySearchRegion = 60;
    // Lost frames before the one-shot full-frame re-acquisition fires. ~10 frames
    // is a few seconds of thin cloud at typical guide exposures — long enough not to
    // fire on a satellite streak or a gust, short enough that a real cloud-out
    // recovers on its own instead of waiting for the operator.
    private const int ReacquireAfterLostFrames = 10;
    // Wait between re-acquisition attempts while the star stays lost. One
    // attempt was all a loss ever got, and a rig still moving at that moment
    // stayed unguided until the operator restarted it.
    private const long ReacquireRetryMs = 15_000;
    // Max distance (px) from the old lock that re-acquisition will accept a star.
    // Bounds how far the pointing can shift in one recovery.
    private const double ReacquireRadiusPx = 150;
    // Default guide-scope focal length when the rig hasn't set one.
    private const double DefaultGuiderFocalLengthMm = 200.0;

    private readonly object _stepsLock = new();
    private readonly List<GuideStep> _recentSteps = new();
    private readonly RmsCalculator _rms = new(100);

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _calCts;
    private Task? _loopTask;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Lock-position + calibration state (guarded by the loop being single).
    private double _lockX, _lockY;
    private bool _haveLock;
    // During calibration the star deliberately sweeps the frame and _lockX/_lockY
    // follow it (so the search window tracks the moving star). The displayed
    // crosshair, however, must stay pinned at the position where calibration
    // began -- the moving star is shown by its own marker circle. These hold that
    // fixed display anchor while _calAnchorActive is set.
    private double _calAnchorX, _calAnchorY;
    private bool _calAnchorActive;
    private GuideCalibration _calibration = GuideCalibration.Invalid;
    // Running pier-side reference for the guide loop's meridian-flip watch.
    // Seeded from the mount at guiding start (and lazily on the first frame that
    // reports a side). The loop mirrors the calibration only when the pier side
    // CHANGES relative to this baseline while guiding — it must never mirror a
    // freshly measured calibration, which is already ground truth for the
    // current side, just because the side stamped at calibration time is stale.
    /// <summary>Set when a restore was refused because the stored calibrations
     /// belong to different gear. Surfaced once on connect so "the calibration is
     /// gone" reads as what it is: still saved, just not for this equipment.</summary>
    public string? LastRestoreMismatch { get; private set; }

    private PierSide _loopPierBaseline = PierSide.pierUnknown;
    /// <summary>True while the mount is slewing under a guiding session, so the
    /// end of the slew can be detected on the frame after it stops.</summary>
    private bool _slewSeen;
    /// <summary>Settle dwell after the mount reports the slew finished, before
    /// a star is picked: the mount is still ringing down at that moment.</summary>
    private const int SlewSettleMs = 2000;
    // Human-readable calibration step, surfaced to the GUIDE UI so the user
    // sees what's happening (ASIAIR-style "Dec (south) step 4, dist 12.3 px").
    private volatile string? _calProgress;
    // Snapshot of the last completed calibration (rates, angles, steps, plot
    // points) for the "Review Calibration" panel. Null until one completes.
    private object? _calDetails;
    // Short-lived activity phase surfaced to the GUIDE UI so Loop / Auto-select
    // aren't a silent wait: "Exposing" while a guide frame is downloading,
    // "Selecting" while star detection runs, etc. Null when idle between phases.
    // The exposure the current phase is waiting on (ms), for a client-side
    // countdown; 0 when not exposing.
    private volatile string? _activity;
    private volatile int _activityExposureMs;

    // Multi-star field tracker (primary + secondaries). Engaged only when the
    // rig enables it and more than one star was locked; otherwise the single
    // star ROI path below is used.
    private readonly MultiStarTracker _multiStar = new(SearchRegion);

    // Live view snapshot for the PHD2-style GUIDE UI (frame + overlay). The
    // guide loop captures frames already; we keep a reference to the latest one
    // plus the star/lock overlay so the WS payload (ViewState) and the JPEG
    // endpoint (EncodeViewJpeg) can surface them without re-capturing.
    private IImageData? _lastFrame;
    // What the last FindStarDetailedAsync saw: null when no frame arrived at
    // all (budget / dropped BLOB / capture error), otherwise the detector's
    // verdict plus its numbers. Lets the calibration retry say WHY it retries
    // instead of blaming every miss on a dropped frame.
    private GuideStarStatus? _lastFindStatus;
    private double _lastFindSnr, _lastFindHfd, _lastFindMass;
    private int _lastFrameOriginX, _lastFrameOriginY;
    private volatile ViewFrame? _view;
    private long _viewSeq;

    /// <summary>Immutable-ish snapshot of one guide frame + its overlay. The
    /// pixel buffer is the camera's own (not cloned); it is not mutated after
    /// capture, and the reference swap is atomic.</summary>
    private sealed class ViewFrame {
        public ushort[] Pixels = Array.Empty<ushort>();
        public int Width, Height, BitDepth, OriginX, OriginY;
        public double LockX, LockY;
        public bool HaveLock;
        // True when the source guide frame is a raw Bayer mosaic (colour guide
        // camera); the JPEG preview then collapses 2x2 quads to grayscale so it
        // doesn't render as a checkerboard.
        public bool IsBayered;
        // (x, y) in full-sensor coords, per-star SNR, primary flag, found flag.
        public List<(double x, double y, double snr, bool primary, bool found)> Stars = new();
        public long FrameId;
    }

    // Per-axis algorithms (rebuilt from profile on guiding start).
    private IGuideAlgorithm _raAlgo = new HysteresisAlgorithm();
    private IGuideAlgorithm _decAlgo = new ResistSwitchAlgorithm();
    private BacklashComp _backlashComp = new(0);
    // PHD2's two frame-rejection gates plus the running error they consult.
    private readonly MassChecker _massChecker = new();
    private readonly DistanceChecker _distanceChecker = new();
    private readonly CurrentErrorTracker _errorTracker = new();
    // Consecutive frames the mass check has dropped. A dropped frame never
    // reaches the checker's history, so on its own the band never moves.
    private int _massRejectStreak;
    /// <summary>Stall / frozen-offset / big-star watch over the session (see
    /// <see cref="GuidePerformanceMonitor"/>).</summary>
    private readonly GuidePerformanceMonitor _perf = new();
    // Timestamp of the previous guide frame, for the predictor's frame interval.
    private long _lastGuideMs;

    // Dither bookkeeping.
    private volatile bool _paused;
    // Raised for the whole of a stop, which is not instant: the wait for the
    // loop task to observe its cancellation can take seconds, and AppState
    // still reads "Guiding" until the teardown finishes. A dither request
    // arriving in that window passed its IsGuiding check and installed itself
    // after the cleanup had already run, leaving IsDithering raised with no
    // loop to lower it.
    private volatile bool _stopping;
    // True while the guide loop is holding because the mount is slewing (a GoTo /
    // slew-and-center under an active guide loop). On the slew's completion the
    // loop drops the stale lock, auto-selects a NEW star and resumes guiding.
    private volatile bool _slewHold;
    // Guards every write to the settle state (_settler, IsSettling, IsDithering,
    // _settleActive and the progress snapshot). The guide loop advances the
    // settler on its own thread while DitherAsync arrives from the caller's
    // (the live-stack trigger, the sequencer, a button). Unserialized, the loop
    // could finish an old settle in the same instant a dither installed a new
    // one, and the interleaving left IsSettling true with no settler to ever
    // clear it: "Settling" on screen for the rest of the night.
    private readonly object _settleLock = new();
    private GuidingSettler? _settler;
    // One guide-camera exposure at a time. IndiCamera keeps a single pending
    // exposure, so two overlapping CaptureAsync calls on the guide camera hand
    // the BLOB to whichever asked last and time the other out, and that one
    // then aborts the exposure the winner was waiting on. Calibration, star
    // selection and the loop all capture from here; this makes them take turns.
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private double _settleThresholdPx = 1.5;
    private double _settleTimeSec = 10;
    private double _settleTimeoutSec = 40;
    // Live settle snapshot (written by the guide loop, read by the WS payload)
    // so the UI can show an ASIAIR-style "settling: err / tol, t / settleTime"
    // readout. _settleActive mirrors IsSettling for a lock-free read.
    private volatile bool _settleActive;
    private double _settleErrPx, _settleBelowSec, _settleElapsedSec;
    private int _starLostCount;
    private long _lastReacquireMs;
    private int _mountLostCount;

    public string Backend => "native";

    public bool IsConnected { get; private set; }
    public string AppState { get; private set; } = "Stopped";
    /// <summary>A guiding session is running: the steady state, plus the
    /// transients it passes through (star lost, mount slewing) that must not
    /// read as "stopped" to the UI or to a caller waiting on the guider.</summary>
    public bool IsGuidingSession => IsSessionState(AppState);

    /// <summary>The session-state list itself, as a pure function so the UI
    /// gating contract can be tested without standing up a guider.</summary>
    public static bool IsSessionState(string? appState) =>
        appState is "Guiding" or "LostLock" or "Slewing" or "Paused";

    public bool IsGuiding => AppState == "Guiding";
    public bool IsCalibrating => AppState == "Calibrating";
    public string? CalibrationProgress => _calProgress;
    public object? CalibrationDetails => _calDetails;
    public string? Activity => _activity;
    public int ActivityExposureMs => _activityExposureMs;
    // Fall back to 1 s (not the 50 ms floor) when the rig has no stored
    // exposure yet (legacy rig / unset → 0). Reporting 50 ms made the GUIDE
    // panel's dropdown snap to its smallest option (0.1 s) and look like the
    // default was 0.1 s; 1 s is the sensible guiding default.
    public int ExposureMs => Rig.NativeGuideExposureMs > 0
        ? Math.Max(50, Rig.NativeGuideExposureMs)
        : 1000;
    public bool IsPaused => AppState == "Paused";
    public bool IsLooping => AppState == "Looping";
    public bool IsSettling { get; private set; }
    public double RaAggression => Rig.NativeRaAggression;
    public double DecAggression => Rig.NativeDecAggression;
    public double MinMoveRaPx => Rig.NativeMinMoveRaPx;
    public double MinMoveDecPx => Rig.NativeMinMoveDecPx;
    public string DecGuideMode => string.IsNullOrWhiteSpace(Rig.NativeDecGuideMode)
        ? "auto" : Rig.NativeDecGuideMode;
    // True from the moment a dither offset is applied until the settle that
    // follows it completes. Distinct from IsSettling (which also covers the
    // post-start settle) so the UI can show a "Dithering" state and so we can
    // freeze RMS/error history while the star is deliberately being chased to
    // the new lock point (otherwise the dither delta inflates RMS).
    public bool IsDithering { get; private set; }

    /// <summary>Live settle telemetry (null unless settling) for the ASIAIR-style
    /// readout: current total error vs the tolerance, how long it has been within
    /// tolerance vs the required settle time, and elapsed vs timeout.</summary>
    public object? SettleProgress => _settleActive ? new {
        errorPx = _settleErrPx,
        thresholdPx = _settleThresholdPx,
        belowSec = _settleBelowSec,
        settleSec = _settleTimeSec,
        elapsedSec = _settleElapsedSec,
        timeoutSec = _settleTimeoutSec,
        dithering = IsDithering
    } : null;

    public double PixelScale { get; private set; }
    public string? LastAlert { get; private set; }
    public DateTime? LastAlertAt { get; private set; }
    public string? LastSettleStatus { get; private set; }
    public DateTime? LastSettleAt { get; private set; }

    public double RmsRA { get; private set; }
    public double RmsDec { get; private set; }
    public double RmsTotal { get; private set; }
    public double PeakRA { get; private set; }
    public double PeakDec { get; private set; }

    public event Action<string>? AppStateChanged;
    public event Action<GuideStep>? GuideStepReceived;
    public event Action<string>? Alert;
    public event Action<SettleResult>? Settled;
    /// <summary>Raised once per applied dither with the offset in mount RA/Dec
    /// pixels and the new lock position. GuideSessionLogService writes it as the
    /// guide log's PHD2 "DITHER by" marker.</summary>
    public event Action<GuideDitherInfo>? Dithered;

    public NativeGuider(EquipmentManager equipment, ProfileService profiles,
                        ILogger<NativeGuider> logger) {
        _equipment = equipment;
        _profiles = profiles;
        _logger = logger;
    }

    private EquipmentProfile Rig => _profiles.ActiveEquipmentProfile;

    private void SetAppState(string s) {
        if (AppState == s) return;
        AppState = s;
        AppStateChanged?.Invoke(s);
    }

    // Set (or clear, with null) the short-lived activity phase shown in the
    // GUIDE UI. exposureMs feeds a client-side countdown while "Exposing".
    private void SetActivity(string? phase, int exposureMs = 0) {
        _activity = phase;
        _activityExposureMs = phase == null ? 0 : exposureMs;
    }

    // Severity of the most recent alert ("info" | "warn" | "error"), surfaced
    // to the GUIDE callout so an informational message (e.g. "dark library
    // built") isn't styled like an error.
    public string LastAlertSeverity { get; private set; } = "warn";

    private void RaiseAlert(string msg, string severity = "warn") {
        LastAlert = msg;
        LastAlertAt = DateTime.UtcNow;
        LastAlertSeverity = severity;
        if (severity == "info") _logger.LogInformation("Native guider: {Msg}", msg);
        else _logger.LogWarning("Native guider alert: {Msg}", msg);
        Alert?.Invoke(msg);
    }

    /// <summary>Convenience for non-error notifications (styled as info, logged
    /// at Information level).</summary>
    private void RaiseInfo(string msg) => RaiseAlert(msg, "info");

    // Guards the one-shot "gain clamped" alert so it doesn't fire per frame.
    private int _gainClampAnnouncedFor = int.MinValue;

    /// <summary>The gain the guide loop actually captures with: the rig's
    /// stored value clamped to the connected camera's advertised range.
    /// ToupTek's INDI driver publishes Gain min=100, and the rig default is
    /// 40 — the driver then rejected the write, and worse, the dark library
    /// was keyed by the STORED gain while the frames came off the sensor at
    /// the driver's minimum, so the darks no longer matched the lights.
    /// One resolver, used by the capture path, the dark library and the log.
    /// Falls back to the stored value when the camera reports no range.</summary>
    internal int EffectiveGuideGain {
        get {
            var stored = Rig.NativeGuideGain;
            var cam = _equipment.GuideCamera;
            if (cam == null || cam.GainMax <= cam.GainMin || cam.GainMax <= 0) return stored;
            var clamped = Math.Clamp(stored, cam.GainMin, cam.GainMax);
            if (clamped != stored && _gainClampAnnouncedFor != stored) {
                _gainClampAnnouncedFor = stored;
                RaiseAlert($"Guide gain {stored} is outside the camera's range "
                    + $"({cam.GainMin}-{cam.GainMax}); using {clamped}.");
            }
            return clamped;
        }
    }

    private void RecomputePixelScale() {
        var cam = _equipment.GuideCamera;
        // OAG: the guide camera images through the main OTA, so its focal
        // length is the main scope's, not the dedicated guide scope's. The
        // guide camera's own pixel size is unchanged.
        var fl = Rig.EffectiveGuiderFocalLengthMm;
        if (fl <= 0) {
            _logger.LogWarning(
                "Guider focal length is {Fl} (OAG={Oag}); falling back to {Default}mm for pixel scale",
                fl, Rig.GuiderIsOag, DefaultGuiderFocalLengthMm);
            fl = DefaultGuiderFocalLengthMm;
        }
        if (cam != null && cam.PixelSizeX > 0 && fl > 0) {
            PixelScale = 206.265 * cam.PixelSizeX / fl;
        } else {
            PixelScale = 0;
        }
    }

    // ----- Connection -----

    public async Task ConnectAsync(string host = "localhost", int port = 4400,
                                   CancellationToken ct = default) {
        var cam = _equipment.GuideCamera;
        if (cam == null) {
            throw new InvalidOperationException(
                "No guide camera selected for native guiding. Pick one in RIGS.");
        }
        if (_equipment.Camera != null &&
            ReferenceEquals(_equipment.Camera, cam)) {
            throw new InvalidOperationException(
                "Guide camera must be different from the imaging camera.");
        }
        if (!cam.IsConnected) {
            await cam.ConnectAsync(ct);
        }
        RecomputePixelScale();
        IsConnected = true;
        SetAppState("Stopped");
        // Auto-restore the last saved calibration for this rig so a fresh session
        // can guide without recalibrating (PHD2-style restore).
        LastRestoreMismatch = null;
        if (!_calibration.IsValid && TryRestoreCalibration()) {
            // Information, not a fault: it reads as an error in the GUIDE tab
            // otherwise, which is what the operator sees first on connect.
            RaiseAlert(LastRestoreNote
                ?? "Restored last calibration for this rig. Recalibrate if the setup changed.", "info");
        } else if (LastRestoreMismatch != null) {
            RaiseAlert(LastRestoreMismatch, "info");
        }
        _logger.LogInformation(
            "Native guider connected: cam={Cam}, pixelScale={Scale:F2} arcsec/px",
            cam.DeviceName, PixelScale);
    }

    public async Task DisconnectAsync(CancellationToken ct = default) {
        _stopping = true;
        try { await StopLoopAsync(); } finally { _stopping = false; }
        IsConnected = false;
        // StopLoopAsync's session reset already dropped the lock, the settle
        // and the frame markers. A disconnect goes further and drops the
        // picture too: there is no camera behind it any more.
        _view = null;
        _lastFrame = null;
        _logger.LogInformation("Native guider disconnected");
    }

    // ----- Commands -----

    public async Task StartGuidingAsync(double settlePixels = 1.5, int settleTime = 10,
            int settleTimeout = 40, bool recalibrate = false, CancellationToken ct = default) {
        EnsureConnected();
        // Clear any stale alert from a previous session so the GUIDE banner
        // doesn't keep showing an error that no longer applies once a fresh
        // run begins. A genuine new failure below re-raises its own alert.
        LastAlert = null;
        LastAlertAt = null;
        // Guard the mount up-front: with a restored calibration we skip the
        // calibration step (which had its own check), so without this a
        // disconnected mount would let guiding "run" while every pulse is
        // silently dropped -- the star drifts uncorrected and RMS explodes.
        var startMount = _equipment.Telescope;
        if (startMount == null || !startMount.IsConnected || !startMount.Capabilities.SupportsPulseGuide) {
            RaiseAlert("Native guiding aborted: connect a pulse-guide-capable mount first.");
            SetAppState("Stopped");
            return;
        }
        // Calibration and the star pick below capture from the guide camera
        // themselves. A loop still running from Loop (or from the guiding session
        // being restarted) captures from it too, and the two fight over the one
        // pending exposure: calibration read "no frame from the guide camera"
        // and failed at its first step. Stop the loop first; it is restarted in
        // Guide mode at the end either way. The dark-library build does the same.
        // No session reset: the star the operator just tapped during the Loop is
        // the one this run must guide on, and the pick below only runs when
        // there is no lock.
        await StopLoopAsync(resetSession: false);
        // A fresh calibration is ground truth for the CURRENT pier side; a reused
        // (restored) one may be for the other side if a flip happened while we
        // weren't guiding. Remember which case this is before calibrating.
        bool freshCal = recalibrate || !_calibration.IsValid;
        if (freshCal) {
            // Run calibration under a cancellable token so the Stop button can
            // abort it (the request token alone isn't cancelled by /stop).
            _calCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try {
                await CalibrateAsync(_calCts.Token);
            } finally {
                _calCts.Dispose(); _calCts = null;
            }
            if (!_calibration.IsValid) {
                RaiseAlert("Native guiding aborted: calibration failed.");
                return;
            }
        }
        // Reconcile a REUSED calibration with the current pier side: if the mount
        // is now on the other side from where the saved calibration was measured
        // (a meridian flip happened between sessions), mirror it up front so
        // guiding starts with the right directions. A fresh calibration is exempt
        // — mirroring it would guide the wrong way, which is exactly the post-flip
        // recalibration failure. Only when the driver reports a definite side both
        // then and now, and only in the default "mirror" mode.
        var startSide = startMount.SideOfPier;
        var pierMode0 = (Rig.NativePierSideHandling ?? "mirror").Trim().ToLowerInvariant();
        if (!freshCal && pierMode0 == "mirror" &&
            startSide != PierSide.pierUnknown &&
            _calibration.CalibrationPierSide != PierSide.pierUnknown &&
            startSide != _calibration.CalibrationPierSide) {
            _calibration = MountCoordTransform
                .FlipForPierChange(_calibration, Rig.NativeReverseDecAfterFlip)
                with { CalibrationPierSide = startSide };
            PersistFlippedCalibration();
            RaiseInfo("Mirrored the saved calibration for the meridian flip since last guiding.");
        }
        // Seed the loop's pier-change watch on the current side so a freshly
        // measured (or just-reconciled) calibration is never re-mirrored on the
        // first frame; the loop reacts only to a side that changes while guiding.
        _loopPierBaseline = startSide;
        if (!_haveLock) {
            await AutoSelectStarAsync(ct);
            if (!_haveLock) {
                RaiseAlert("Native guiding aborted: no guide star found.");
                return;
            }
        }
        BuildAlgorithms();
        _raAlgo.GuidingStarted(startMount.RightAscension, startSide);
        _decAlgo.GuidingStarted(startMount.RightAscension, startSide);
        await BuildMultiStarAsync(ct);
        lock (_settleLock) {
            _settleThresholdPx = settlePixels;
            _settleTimeSec = settleTime;
            _settleTimeoutSec = settleTimeout;
            _settleActive = true;
            _settleErrPx = 0; _settleBelowSec = 0; _settleElapsedSec = 0;
            _settler = new GuidingSettler(settlePixels, settleTime, settleTimeout, NowMs());
        }
        await StartLoopAsync(LoopMode.Guide);
    }

    public async Task StopAsync(CancellationToken ct = default) {
        // Cancel an in-progress calibration too (it runs outside the loop CTS).
        try { _calCts?.Cancel(); } catch { }
        _stopping = true;
        try { await StopLoopAsync(); } finally { _stopping = false; }
    }

    public Task LoopAsync(CancellationToken ct = default) {
        EnsureConnected();
        // Loop always reads the rig's saved calibration (the file and the
        // profile), so whatever happened since connecting, a profile that lost
        // its list or gear that came back on another address, guiding starts
        // from the calibration on disk.
        bool had = _calibration.IsValid;
        LastRestoreMismatch = null;
        if (_calibrationCleared) {
            // Cleared on purpose: the next calibration starts from nothing.
        } else if (TryRestoreCalibration()) {
            if (!had || LastRestoreNote != null)
                RaiseAlert(LastRestoreNote ?? "Loaded the saved calibration for this rig.", "info");
        } else if (!had && LastRestoreMismatch != null) {
            RaiseAlert(LastRestoreMismatch, "info");
        }
        return StartLoopAsync(LoopMode.Loop);
    }

    public Task PauseAsync(CancellationToken ct = default) {
        if (IsGuiding) {
            _paused = true;
            // A pause (e.g. during a meridian flip) supersedes any in-flight
            // dither/settle, so the UI shows "Paused" (waiting) instead of
            // staying stuck on the "Dithering" banner through the whole flip.
            // The settler itself stays: on resume the loop picks it back up and
            // finishes it (done or timed out), so a caller waiting on Settled
            // still gets its answer.
            lock (_settleLock) {
                IsDithering = false;
                IsSettling = false;
                _settleActive = false;
            }
            SetAppState("Paused");
        }
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken ct = default) {
        if (IsPaused) {
            _paused = false;
            // A pause (a meridian flip) is not a stall.
            _perf.Rearm(NowMs());
            SetAppState("Guiding");
        }
        return Task.CompletedTask;
    }

    public Task DitherAsync(double pixels = 5.0, bool raOnly = false, double settlePixels = 1.5,
            int settleTime = 10, int settleTimeout = 40, CancellationToken ct = default) {
        // Only the guide loop advances a settle to its end, so a dither without
        // one behind it can never finish: it would sit on the frame as
        // "Dithering: settling" and hold the LIVE loop with it. IsGuiding alone
        // does not say the loop is there, because a stop keeps that state until
        // its teardown completes.
        if (!IsGuiding || !_haveLock || _stopping || _loopCts == null) {
            return Task.CompletedTask;
        }
        // Nor while the star is lost: there is nothing to settle on, and the
        // settle just times out a minute later.
        if (_starLostCount > 0) {
            _logger.LogInformation("Native dither skipped: the guide star is lost");
            return Task.CompletedTask;
        }
        // Offset the lock position by a random vector of the requested
        // magnitude; the guide loop then chases the star back, and the
        // settler reports done/timeout. raOnly picks the offset on the mount's
        // RA axis with a random sign and converts it through the calibration,
        // as PHD2 does: the guide camera can sit at any rotation, so camera X
        // is not RA in general.
        var rng = Random.Shared;
        double mag = pixels * (0.5 + rng.NextDouble() * 0.5);
        double offX, offY;
        if (raOnly && _calibration.IsValid) {
            double ra = rng.Next(2) == 0 ? mag : -mag;
            (offX, offY) = MountCoordTransform.MountToCamera(_calibration, ra, 0.0);
        } else {
            double angle = rng.NextDouble() * 2.0 * Math.PI;
            offX = mag * Math.Cos(angle);
            offY = mag * Math.Sin(angle);
        }
        _lockX += offX;
        _lockY += offY;
        // PHD2 does not shift the secondary references by the dither vector: it
        // re-reads each secondary where it actually is once the primary has
        // settled at the new lock.
        _multiStar.NoteLockPositionMoved();
        var (ditherRa, ditherDec) = _calibration.IsValid
            ? MountCoordTransform.CameraToMount(_calibration, offX, offY)
            : (offX, offY);
        // Positive RA is where a west pulse moves the star, which turns the
        // worm ahead of the clock.
        double siderealPx = SiderealRatePx();
        _raAlgo.Dithered(ditherRa, siderealPx);
        _decAlgo.Dithered(ditherDec, siderealPx);
        // Installed as one unit against the guide loop's settle update: a settle
        // still running from a previous dither (or from the start of guiding) is
        // simply replaced, and the loop's next frame measures against this one.
        lock (_settleLock) {
            IsSettling = true;
            IsDithering = true;
            LastSettleStatus = "settling";
            _settleThresholdPx = settlePixels;
            _settleTimeSec = settleTime;
            _settleTimeoutSec = settleTimeout;
            _settleActive = true;
            _settleErrPx = mag; _settleBelowSec = 0; _settleElapsedSec = 0;
            _settler = new GuidingSettler(settlePixels, settleTime, settleTimeout, NowMs());
        }
        Dithered?.Invoke(new GuideDitherInfo(ditherRa, ditherDec, _lockX, _lockY));
        _logger.LogInformation("Native dither: {Px}px (raOnly={RaOnly})", pixels, raOnly);
        return Task.CompletedTask;
    }

    public async Task SetExposureAsync(int milliseconds, CancellationToken ct = default) {
        if (milliseconds <= 0) return;
        // 0.5 s is the product minimum for guide exposures (shorter ones
        // chase seeing and starve the pulse-guide dwell); keep stored values
        // inside the range the GUIDE dropdown offers.
        var ms = Math.Clamp(milliseconds, 500, 30000);
        _profiles.UpdateEquipmentProfile(Rig.Id, r => r.NativeGuideExposureMs = ms);
        await Task.CompletedTask;
    }

    public async Task AutoSelectStarAsync(CancellationToken ct = default) {
        EnsureConnected();
        var cam = _equipment.GuideCamera!;
        // Clear any ROI so detection sees the full sensor.
        try { await cam.SetSubframeAsync(0, 0, 0, 0, ct); } catch { }
        var img = await CaptureFullAsync(cam, ct, "Exposing");
        if (img == null) {
            RaiseAlert("Auto-select failed: no guide frame.");
            return;
        }
        SetActivity("Selecting");
        try {
            int w = img.Properties.Width, h = img.Properties.Height;
            var stars = GuideStarDetector().Detect(img.Data, w, h);

            int margin = StarEdgeMargin();
            double satGuard = SaturationLevelFor(img);
            bool classic = IsClassicDetection(Rig);
            var pick = PickGuideStar(stars, w, h, margin, satGuard,
                                     allowSat: !classic && AllowSaturatedStars(), classic,
                                     FrameMax(img.Data));
            var best = pick.Star;
            int interior = pick.Interior, saturated = pick.Saturated;
            if (best != null && pick.SaturatedFallback) {
                RaiseAlert($"Every star found is saturated; guiding on the brightest anyway "
                    + $"(peak {best.Peak:F0} of {satGuard:F0}). Lower the guide gain or exposure for better precision.");
            }
            if (best == null) {
                RaiseAlert(stars.Count == 0
                    ? "Auto-select failed: the detector found no stars in this frame. "
                      + "Lower the detection sigma or the minimum star size in GUIDE > Star selection."
                    : $"Auto-select failed: {stars.Count} star(s) found, none of them far enough "
                      + $"from the frame edge (margin {margin} px). Lower the edge margin in "
                      + "GUIDE > Star selection, or re-centre the field.");
                return;
            }
            _logger.LogInformation(
                "Native auto-select: {N} stars ({Interior} interior, {Sat} saturated, {Big} too large, level {Lvl}); "
                + "best peak {Peak:F0} flux {Flux:F0} HFR {Hfr:F1} (field median {Med:F1})",
                stars.Count, interior, saturated, pick.Big, satGuard, best.Peak, best.Flux, best.HFR, pick.MedianHfr);
            LastStarSelection = $"{stars.Count} found, {interior} usable"
                + (saturated > 0 ? $", {saturated} saturated" : "")
                + (pick.Big > 0 ? $", {pick.Big} too large" : "");
            _lockX = best.X;
            _lockY = best.Y;
            _haveLock = true;
            ResetFrameChecks(pick.StarIsBig);
            SetAppState("Selected");
            _logger.LogInformation("Native guide star locked at ({X:F1},{Y:F1})", _lockX, _lockY);
        } finally {
            SetActivity(null);
        }
    }

    /// <summary>Lock the detected star nearest to a clicked full-sensor point.
    /// Captures a fresh frame, detects stars and picks the closest interior one
    /// to (targetX, targetY). A saturated star is locked with a warning rather
    /// than refused: the operator pointed at it. Rebuilds the view so the
    /// overlay updates immediately.</summary>
    public async Task SelectStarNearAsync(double targetX, double targetY, CancellationToken ct = default) {
        EnsureConnected();
        var cam = _equipment.GuideCamera!;
        try { await cam.SetSubframeAsync(0, 0, 0, 0, ct); } catch { }
        var img = await CaptureFullAsync(cam, ct);
        if (img == null) { RaiseAlert("Select star failed: no guide frame."); return; }

        int w = img.Properties.Width, h = img.Properties.Height;
        _lastFrame = img; _lastFrameOriginX = 0; _lastFrameOriginY = 0;
        var stars = GuideStarDetector().Detect(img.Data, w, h);

        double satGuard = SaturationLevelFor(img);
        var pick = PickStarNear(stars, targetX, targetY, w, h, StarEdgeMargin(), satGuard,
                                StarTapRadius(), IsClassicDetection(Rig));
        LastStarSelection = $"{stars.Count} found";
        if (pick.Star == null) {
            RaiseAlert(pick.Reason ?? "No star near the tap.");
            _logger.LogInformation("Native select-star near ({Tx:F0},{Ty:F0}): {Reason} ({N} stars detected)",
                targetX, targetY, pick.Reason, stars.Count);
            return;
        }
        var best = pick.Star;
        // A reason alongside a star is a warning, not a refusal (saturation):
        // the lock happens and the operator is told what it costs.
        if (pick.Reason != null) RaiseAlert(pick.Reason);

        _lockX = best.X;
        _lockY = best.Y;
        _haveLock = true;
        _multiStar.Clear();
        ResetFrameChecks();
        SetAppState("Selected");
        BuildView(_lockX, _lockY, 0, true);
        _logger.LogInformation("Native guide star picked near ({Tx:F0},{Ty:F0}) -> ({X:F1},{Y:F1})",
            targetX, targetY, _lockX, _lockY);
    }

    /// <summary>Outcome of <see cref="PickGuideStar"/>.</summary>
    internal sealed record GuideStarPick(
        NINA.Image.ImageAnalysis.DetectedStar? Star, bool StarIsBig, bool SaturatedFallback,
        int Interior, int Saturated, int Big, double MedianHfr);

    /// <summary>A star this much wider than the field's median (HFR) is "big".</summary>
    internal const double BigStarHfrFactor = 1.8;
    /// <summary>Or covering this many times the median star's pixel count.</summary>
    internal const double BigStarAreaFactor = 4.0;

    /// <summary>
    /// The guide star to lock: the brightest interior star that is neither
    /// saturated (when the full scale is known) nor much larger than the
    /// field's typical star.
    ///
    /// <para>Brightest alone was the rule, and when the saturation level is
    /// unknown (most drivers do not report a significant depth) the brightest
    /// is routinely a bloated, clipped blob. Its centroid wanders with the
    /// seeing across a flat top, so it reports large errors with nothing
    /// moving, and every one of them is sent to the mount as a correction
    /// (field report 2026-11-08). The size test needs no saturation level:
    /// HFR and pixel count against the field's median, plus a peak at the
    /// frame's own maximum on a star already wider than typical.</para>
    ///
    /// <para>Big stars stay as the fallback, and the saturated fallback is
    /// unchanged, so a field with nothing better still guides. Classic
    /// selection keeps its old rule. <paramref name="avoid"/> excludes a
    /// region (the star being left behind on a re-selection).</para>
    /// </summary>
    internal static GuideStarPick PickGuideStar(
            IReadOnlyList<NINA.Image.ImageAnalysis.DetectedStar> stars, int w, int h, int margin,
            double satGuard, bool allowSat, bool classic, double frameMax,
            (double X, double Y, double R)? avoid = null) {
        var interior = new List<NINA.Image.ImageAnalysis.DetectedStar>();
        var sat = new List<NINA.Image.ImageAnalysis.DetectedStar>();
        foreach (var s in stars) {
            if (s.X < margin || s.Y < margin || s.X > w - margin || s.Y > h - margin) continue;
            if (avoid is { } a && (s.X - a.X) * (s.X - a.X) + (s.Y - a.Y) * (s.Y - a.Y) < a.R * a.R) continue;
            if (!allowSat && IsSaturated(s, satGuard)) { sat.Add(s); continue; }
            interior.Add(s);
        }
        int interiorCount = interior.Count + sat.Count;

        double medHfr = Median(interior.Select(s => s.HFR).Where(v => v > 0));
        double medArea = Median(interior.Select(s => (double)s.PixelCount).Where(v => v > 0));
        bool IsBig(NINA.Image.ImageAnalysis.DetectedStar s) {
            if (classic || interior.Count < 3) return false;
            if (medHfr > 0 && s.HFR > BigStarHfrFactor * medHfr) return true;
            if (medArea > 0 && s.PixelCount > BigStarAreaFactor * medArea) return true;
            // Saturation level unknown: a star whose peak sits at the frame's
            // own maximum and that is already wider than typical is clipped.
            if (satGuard <= 1 && frameMax > 0 && s.Peak >= 0.98 * frameMax && medHfr > 0 && s.HFR > 1.3 * medHfr)
                return true;
            return false;
        }

        var ok = interior.Where(s => !IsBig(s)).OrderByDescending(s => s.Flux).FirstOrDefault();
        int big = interior.Count(IsBig);
        if (ok != null) return new GuideStarPick(ok, false, false, interiorCount, sat.Count, big, medHfr);
        var anyBig = interior.OrderByDescending(s => s.Flux).FirstOrDefault();
        if (anyBig != null) return new GuideStarPick(anyBig, IsBig(anyBig), false, interiorCount, sat.Count, big, medHfr);
        // Every candidate saturated: the brightest anyway (not in classic,
        // which refuses a saturated star outright).
        var s0 = classic ? null : sat.OrderByDescending(s => s.Flux).FirstOrDefault();
        return new GuideStarPick(s0, false, s0 != null, interiorCount, sat.Count, big, medHfr);
    }

    private static double Median(IEnumerable<double> values) {
        var v = values.OrderBy(x => x).ToArray();
        if (v.Length == 0) return 0;
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    internal static double FrameMax(ushort[]? data) {
        if (data == null) return 0;
        ushort max = 0;
        foreach (var x in data) if (x > max) max = x;
        return max;
    }

    /// <summary>What the last selection actually saw, for the GUIDE panel:
    /// "14 found, 11 usable, 3 saturated". Tuning the selection knobs is
    /// guesswork without it.</summary>
    public string? LastStarSelection { get; private set; }

    /// <summary>How far from a tap a star may sit and still count as the one
    /// tapped: finger accuracy on a phone showing a downscaled frame is tens of
    /// sensor pixels, not the 15 px search window. Overridable per rig
    /// (NativeStarTapRadiusPx).</summary>
    private const double TapRadiusPx = 60;

    /// <summary>The detector as the guider needs it: a bright guide star with
    /// its skirt above a 5-sigma threshold covers far more than the 200 pixels
    /// the default allows, and those were the stars silently dropped, leaving
    /// the faint ones as the only candidates.
    ///
    /// Every value here is overridable per rig, because a guide camera is not
    /// an imaging camera: small chip, often binned, sometimes a bright sky, and
    /// stars only a few pixels across. When the defaults do not suit one, the
    /// symptom is "no suitable guide star" over a frame the operator can see
    /// stars in, and a constant cannot be argued with.</summary>
    /// <summary>Which star-selection method this rig uses.
    ///
    /// The tuned one is the default and the one that gets worked on. Classic is
    /// the behaviour from before 2026-09-14, kept because that change was a
    /// regression for at least one rig and an operator in the field needs a way
    /// back that does not involve downgrading the whole application:
    ///
    ///   - the stock detector (5 px of area, 5 sigma, blobs up to 200 px)
    ///     rather than the guide-sized one
    ///   - full scale straight from the container depth, so in practice
    ///     nothing is ever called saturated
    ///   - a tap locks the nearest star anywhere in the frame, with no radius
    ///     and no speck guard
    ///
    /// The per-rig numeric knobs still override whichever baseline is
    /// selected; a blank field means that method's own default.</summary>
    internal const string DetectionModeClassic = "classic";

    internal static bool IsClassicDetection(EquipmentProfile? rig)
        => string.Equals(rig?.NativeStarDetectionMode, DetectionModeClassic,
            StringComparison.OrdinalIgnoreCase);

    internal static NINA.Image.ImageAnalysis.StarDetector NewGuideStarDetector(
            EquipmentProfile? rig = null) {
        var d = IsClassicDetection(rig)
            // Stock, exactly as `new StarDetector()` was called before
            // 2026-09-14: MinStarSize 5, MaxStarSize 200, SigmaThreshold 5.
            ? new NINA.Image.ImageAnalysis.StarDetector()
            : new NINA.Image.ImageAnalysis.StarDetector {
            MaxStarSize = 6000,
            // The stock 5 is a pixel COUNT, and it is sized for an imaging
            // frame. On a binned guide frame a real star covers 2x2 pixels, so
            // 4, and it was thrown away before anything else got to look at
            // it. That is the whole of "the frame plainly has stars in it and
            // Polaris says it found none": measured on an ASI678MC at bin 2,
            // f/4 240 mm, a field with half a dozen visible stars detected
            // ZERO. Two still excludes a single hot pixel (one pixel), and
            // MinHfr keeps rejecting the tight ones.
            MinStarSize = 2,
            // Likewise the threshold: median + n x MAD at n = 5 is tuned for
            // long imaging subs. A 1 s guide exposure of a sparse field puts
            // its stars a few sigma over the noise, not five.
            SigmaThreshold = 3.5,
        };
        if (rig?.NativeStarSigma is double sig) d.SigmaThreshold = Math.Clamp(sig, 1, 20);
        if (rig?.NativeStarMinSize is int min) d.MinStarSize = Math.Clamp(min, 1, 200);
        if (rig?.NativeStarMaxSize is int max) d.MaxStarSize = Math.Clamp(max, 50, 20000);
        if (rig?.NativeStarMaxHfd is double hfd) d.MaxHfr = Math.Clamp(hfd, 1, 100);
        return d;
    }

    /// <summary>The detector configured for THIS rig.</summary>
    private NINA.Image.ImageAnalysis.StarDetector GuideStarDetector() => NewGuideStarDetector(Rig);

    /// <summary>Edge margin for star selection: enough room for the tracking
    /// window by default, or the operator's value when it is larger. Never
    /// smaller than the search region, or the window would run off frame.</summary>
    private int StarEdgeMargin() =>
        Math.Max(SearchRegion + 5, Math.Clamp(Rig?.NativeStarEdgeMarginPx ?? 0, 0, 200));

    /// <summary>Tap radius for "the star I meant", per rig.</summary>
    private double StarTapRadius() =>
        Math.Clamp(Rig?.NativeStarTapRadiusPx ?? TapRadiusPx, 5, 300);

    /// <summary>Whether saturated stars are fair game for this rig.</summary>
    private bool AllowSaturatedStars() => Rig?.NativeStarAllowSaturated == true;

    /// <summary>Full-scale sample value for this frame, or 0 when it cannot be
    /// known. The driver's BitDepth is 16 for every 16-bit container, while the
    /// samples inside may be raw 12-bit counts (indi_asi_ccd) or left-aligned
    /// ones (the native SDKs), so the significant depth is what decides it.
    ///
    /// It used to be INFERRED from the data when the driver reported no
    /// significant depth: the smallest standard depth holding the frame's
    /// brightest pixel. That is circular, and it produced the complaint that
    /// closed this loop. A frame whose brightest star peaks at 4000 was read as
    /// a 12-bit frame, full scale 4095, and the saturation test (peak within 5%
    /// of full scale) then flagged THAT star, the brightest one, as saturated.
    /// The operator taps the obvious star and is told it is saturated, every
    /// time, on a frame that is nowhere near clipping.
    ///
    /// So: no guessing. Without a reported significant depth the level is
    /// unknown, callers get 0, and <see cref="IsSaturated"/> answers false.
    /// Better to guide on a genuinely clipped star than to refuse a good
    /// one.</summary>
    /// <summary>Full scale the way the classic method read it: straight from
    /// the container depth. A 16-bit frame gives 65535, so the 95% test needs a
    /// peak of 62258 and effectively never fires. That is the point: before
    /// 2026-09-14 saturation was not a reason to reject a star, and a rig on
    /// the classic method gets that back.</summary>
    internal static double ClassicSaturationLevel(int bitDepth)
        => (1L << Math.Clamp(bitDepth <= 0 ? 16 : bitDepth, 1, 16)) - 1;

    /// <summary>The saturation level for this rig's method.</summary>
    private double SaturationLevelFor(IImageData img)
        => IsClassicDetection(Rig)
            ? ClassicSaturationLevel(img.Properties.BitDepth)
            : SaturationLevel(img.Properties.BitDepth, img.Properties.SignificantBitDepth, img.Data);

    internal static double SaturationLevel(int bitDepth, int significantBits, ushort[] data) {
        double cap = (1L << Math.Clamp(bitDepth <= 0 ? 16 : bitDepth, 1, 16)) - 1;
        ushort max = 0;
        foreach (var v in data) if (v > max) max = v;

        if (significantBits is >= 8 and <= 16) {
            double reported = Math.Min(cap, (1L << significantBits) - 1);
            // Only if the data actually fits inside it. The ZWO SDK path on an
            // ASI678MC reports 12 significant bits and then hands over samples
            // of 13314, so "full scale 4095" called a star at a fifth of the
            // range saturated and auto-select refused the only star in the
            // frame. A depth the data walks straight past is not a depth: fall
            // back to the container, which the samples do fit.
            if (max <= reported) return reported;
            return max >= cap ? cap : 0;
        }
        // A frame that really does contain the container's maximum sample is
        // clipped whatever the driver says about depth.
        return max >= cap ? cap : 0;
    }

    /// <summary>A star whose core has run out of range. Only meaningful with a
    /// known full scale (see <see cref="SaturationLevel"/>); unknown reads as
    /// not saturated, never as a reason to reject.</summary>
    internal static bool IsSaturated(NINA.Image.ImageAnalysis.DetectedStar s, double satLevel) =>
        satLevel > 1 && s.Peak >= satLevel * 0.95;

    /// <summary>The star a tap meant: the nearest one within <paramref name="radius"/>,
    /// with a reason instead of a silent jump to some other star when it is
    /// saturated, on the edge, or simply not there.</summary>
    internal static (NINA.Image.ImageAnalysis.DetectedStar? Star, string? Reason) PickStarNear(
            IReadOnlyList<NINA.Image.ImageAnalysis.DetectedStar> stars, double targetX, double targetY,
            int width, int height, int margin, double satLevel, double radius,
            bool classic = false) {
        // The classic method: nearest interior star that is not saturated,
        // anywhere in the frame. No radius, so a tap on empty sky still locks
        // something, and a saturated star is refused rather than warned about.
        if (classic) {
            NINA.Image.ImageAnalysis.DetectedStar? old = null;
            double oldD = double.MaxValue;
            foreach (var s in stars) {
                if (s.X < margin || s.Y < margin || s.X > width - margin || s.Y > height - margin) continue;
                if (IsSaturated(s, satLevel)) continue;
                double dx = s.X - targetX, dy = s.Y - targetY;
                double d = dx * dx + dy * dy;
                if (d < oldD) { oldD = d; old = s; }
            }
            return old == null ? (null, "No suitable star near the click.") : (old, null);
        }
        // The nearest candidate, but not a speck. At the guider's detection
        // threshold a couple of adjacent noise pixels can qualify as a star,
        // and a speck like that sitting a few pixels from the star the
        // operator actually tapped would win on distance alone and then be
        // gone on the next frame. So a candidate has to carry a real fraction
        // of the flux of the best star near the tap to be considered.
        const double specksFraction = 0.1;
        double brightestNear = 0;
        foreach (var s in stars) {
            double dx = s.X - targetX, dy = s.Y - targetY;
            if (dx * dx + dy * dy <= radius * radius && s.Flux > brightestNear) brightestNear = s.Flux;
        }

        NINA.Image.ImageAnalysis.DetectedStar? nearest = null;
        double nearestD = double.MaxValue;
        foreach (var s in stars) {
            if (s.Flux < brightestNear * specksFraction) continue;
            double dx = s.X - targetX, dy = s.Y - targetY;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d < nearestD) { nearestD = d; nearest = s; }
        }
        if (nearest == null || nearestD > radius)
            return (null, "No star near the tap.");
        if (nearest.X < margin || nearest.Y < margin || nearest.X > width - margin || nearest.Y > height - margin)
            return (null, "That star is too close to the edge of the frame.");
        // Saturation is a warning, never a refusal. The operator pointed at
        // this star; a flat-topped core costs some centroid precision, and
        // that is their call to make, not a reason to hand back nothing.
        if (IsSaturated(nearest, satLevel))
            return (nearest, $"Locked on a saturated star (peak {nearest.Peak:F0} of {satLevel:F0}); "
                + "lower the guide gain or exposure for better precision.");
        return (nearest, null);
    }

    public Task ClearCalibrationAsync(CancellationToken ct = default) {
        _calibration = GuideCalibration.Invalid;
        _calDetails = null;
        // Drop only the calibration for the CURRENT equipment signature, plus the
        // legacy single slot. Other rigs' / other equipment's saved calibrations
        // are left intact so they can still be restored later.
        var key = CalibrationKey();
        try {
            _profiles.UpdateEquipmentProfile(Rig.Id, r => {
                r.NativeCalibrations?.RemoveAll(c =>
                    string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
                r.NativeCalibration = null;
            });
        } catch (Exception ex) { _logger.LogWarning(ex, "Failed to clear persisted calibration"); }
        FileRemove(key);
        _calibrationCleared = true;
        _logger.LogInformation("Native calibration cleared for {Key}", key);
        return Task.CompletedTask;
    }

    /// <summary>Manually mirror the stored calibration for a German-equatorial
    /// meridian flip: RA angle +180° (and Dec +180° when the rig reverses Dec
    /// after a flip), per <see cref="MountCoordTransform.FlipForPierChange"/>.
    /// This is the manual counterpart to the loop's automatic pier-side handler
    /// (<c>HandlePierSideChangeAsync</c>): that one only fires when the mount
    /// reports SideOfPier, but many mounts/INDI drivers don't, so restarting
    /// guiding after a flip silently reused the pre-flip calibration and the
    /// star ran away. The user flips, taps this, and keeps the existing
    /// calibration instead of recalibrating. Safe whether stopped or guiding
    /// (the loop reads <c>_calibration</c> each frame); the flipped calibration
    /// is persisted so it survives a restart, and the recorded pier side is
    /// toggled so a later auto-detect stays consistent.</summary>
    public Task FlipCalibrationAsync(CancellationToken ct = default) {
        if (!_calibration.IsValid) {
            RaiseAlert("No calibration to flip — calibrate first.");
            return Task.CompletedTask;
        }
        // Toggle the recorded pier side (East<->West); leave Unknown as Unknown
        // so drivers that never report it don't get a fabricated side.
        var oldSide = _calibration.CalibrationPierSide;
        var newSide = oldSide == PierSide.pierEast ? PierSide.pierWest
                    : oldSide == PierSide.pierWest ? PierSide.pierEast
                    : oldSide;
        _calibration = MountCoordTransform
            .FlipForPierChange(_calibration, Rig.NativeReverseDecAfterFlip)
            with { CalibrationPierSide = newSide };
        _raAlgo.Reset();
        _decAlgo.Reset();
        _backlashComp.Reset();
        // Adopt the mount's current side as the loop baseline so the automatic
        // pier-change watch doesn't immediately try to revert this manual mirror.
        var curSide = _equipment.Telescope?.SideOfPier ?? PierSide.pierUnknown;
        if (curSide != PierSide.pierUnknown) _loopPierBaseline = curSide;
        PersistFlippedCalibration();
        // Rebuild the Review-panel snapshot from the persisted (flipped) record so
        // the camera angle + pier side shown there reflect the mirror. Falls back
        // to leaving the prior details if nothing was persisted (rare).
        TryRestoreCalibration();
        RaiseInfo("Calibration mirrored for meridian flip.");
        _logger.LogInformation(
            "Native calibration manually flipped (pier {Old}->{New})", oldSide, newSide);
        return Task.CompletedTask;
    }

    /// <summary>Write the current (just-flipped) calibration angles + pier side
    /// back to the persisted record for the active rig so the mirror survives a
    /// restart. Updates the keyed entry matching the current equipment (or the
    /// legacy slot on a pre-migration rig) — the same record
    /// <see cref="TryRestoreCalibration"/> would pick — leaving the rates,
    /// declination, backlash and scatter untouched.</summary>
    private void PersistFlippedCalibration() {
        var cal = _calibration;
        var key = CalibrationKey();
        // Mirror the recorded plot points to match the flipped axes, so the
        // Review-Calibration scatter reflects the mirror (the field report:
        // "flip doesn't change the graph"). A 180° axis rotation negates both
        // coordinates. RA always flips (+180°); Dec only when the rig reverses
        // Dec after a flip — the same rule FlipForPierChange applies to the
        // angles. Applying the mirror twice restores the original (involutive),
        // consistent with flipping the angles twice.
        bool reverseDec = Rig.NativeReverseDecAfterFlip;
        static double[][] Mirror(double[][]? pts) =>
            (pts ?? Array.Empty<double[]>())
                .Select(p => p is { Length: >= 2 } ? new[] { -p[0], -p[1] } : p)
                .ToArray();
        void Apply(NativeCalibrationData t) {
            t.XAngle = cal.XAngle;
            t.YAngle = cal.YAngle;
            t.PierSide = (int)cal.CalibrationPierSide;
            t.RaPoints = Mirror(t.RaPoints);
            if (reverseDec) t.DecPoints = Mirror(t.DecPoints);
        }
        try {
            _profiles.UpdateEquipmentProfile(Rig.Id, r => {
                NativeCalibrationData? target = null;
                if (r.NativeCalibrations is { Count: > 0 }) {
                    target = r.NativeCalibrations.LastOrDefault(c =>
                        string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
                }
                target ??= r.NativeCalibration;   // legacy fallback (pre-migration rig)
                if (target != null) Apply(target);
                // Keep the legacy "last cal" slot in sync when it's a different
                // record but the same equipment key.
                if (r.NativeCalibration != null && !ReferenceEquals(r.NativeCalibration, target) &&
                    string.Equals(r.NativeCalibration.Key, key, StringComparison.OrdinalIgnoreCase)) {
                    Apply(r.NativeCalibration);
                }
            });
        } catch (Exception ex) { _logger.LogWarning(ex, "Failed to persist flipped calibration"); }
        FileUpsert(Rig.NativeCalibrations?.LastOrDefault(c =>
            string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Equipment signature for the active rig: identifies the gear whose
    /// geometry/rates a calibration is valid for. Swapping any of these (guide
    /// camera, its driver, binning, guider focal length, mount, its driver)
    /// yields a different key, so a stale calibration is never reused and the
    /// matching one is restored when the original gear is refitted.</summary>
    private string CalibrationKey() {
        static string N(string? v) => (v ?? "").Trim().ToLowerInvariant();
        // Effective FL: for an OAG this is the main OTA (the scale the
        // calibration was measured at), so toggling OAG or changing the main
        // focal length invalidates a stale calibration.
        int focal = (int)Math.Round(Rig.EffectiveGuiderFocalLengthMm);
        int bin = Math.Clamp(Rig.NativeGuideBin <= 0 ? 1 : Rig.NativeGuideBin, 1, 4);
        return $"cam={N(Rig.GuideCameraDriver)}:{N(Rig.GuideCamera)}"
             + $"|bin={bin}|fl={focal}"
             + $"|mount={N(Rig.TelescopeDriver)}:{N(Rig.Telescope)}";
    }

    public List<GuideStep> SnapshotSteps() {
        lock (_stepsLock) return new List<GuideStep>(_recentSteps);
    }

    public void ClearStepHistory() {
        lock (_stepsLock) {
            _recentSteps.Clear();
            _rms.Reset();
            RmsRA = RmsDec = RmsTotal = PeakRA = PeakDec = 0;
        }
    }

}
