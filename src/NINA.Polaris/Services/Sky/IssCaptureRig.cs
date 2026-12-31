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

using CosineKitty;
using NINA.Core.Utility;
using NINA.Image.Interfaces;
using NINA.Polaris.Services.Planetary;

namespace NINA.Polaris.Services.Sky;

/// <summary>The real rig behind <see cref="IssCaptureService"/>.</summary>
public sealed class IssCaptureRig : IIssCaptureRig {
    /// <summary>Farther from the target than this and the mount goes again.</summary>
    private const double MissDeg = 0.3;

    private readonly EquipmentManager _equip;
    private readonly ProfileService _profiles;
    private readonly SlewCenterService _slewCenter;
    private readonly SolarSystemCenterService _bodies;
    private readonly CameraStreamService _stream;
    private readonly VideoRecordingService _video;
    private readonly SatelliteTleService _sats;
    private readonly SatelliteTleUpdater _orbits;
    private readonly NotificationService _notify;
    private readonly ActiveGuiderProvider _guiders;
    private readonly IServiceProvider _services;
    private readonly ILogger<IssCaptureRig> _logger;

    // How the rig was found.
    private StreamConfig? _streamBefore;
    private bool _moved, _wasTracking, _wasParked, _onMoonRate;

    public IssCaptureRig(EquipmentManager equip, ProfileService profiles, SlewCenterService slewCenter,
            SolarSystemCenterService bodies, CameraStreamService stream, VideoRecordingService video,
            SatelliteTleService sats, SatelliteTleUpdater orbits, NotificationService notify,
            ActiveGuiderProvider guiders, IServiceProvider services, ILogger<IssCaptureRig> logger) {
        _equip = equip;
        _profiles = profiles;
        _slewCenter = slewCenter;
        _bodies = bodies;
        _stream = stream;
        _video = video;
        _sats = sats;
        _orbits = orbits;
        _notify = notify;
        _guiders = guiders;
        _services = services;
        _logger = logger;
    }

    public DateTime UtcNow => DateTime.UtcNow;
    public Task Delay(TimeSpan time, CancellationToken ct) => Task.Delay(time, ct);
    public void Notify(string kind, string text) => _notify.Push(kind, text, 15000);

    private MountSafetyGuardService? Guard =>
        _services.GetService(typeof(MountSafetyGuardService)) as MountSafetyGuardService;

    // ---- the sky ----

    public IssCapturePlan? Plan(IssCaptureRequest req) {
        var p = _profiles.Active;
        if (_sats.Find(SatelliteTleService.IssNorad) is not { } iss) return null;
        SatellitePassFinder finder;
        List<SatellitePass> passes;
        List<SatelliteTransit> transits;
        try {
            finder = new SatellitePassFinder(new Sgp4(iss.Tle.Line1, iss.Tle.Line2),
                p.Latitude, p.Longitude, p.Altitude, iss.StdMag ?? -0.5);
            (passes, transits) = finder.Find(req.Utc.AddMinutes(-20), 40 / 1440.0, 60);
        } catch (InvalidOperationException) { return null; }
        if (req.IsTransit) {
            var t = transits.Where(x => x.Visible && string.Equals(x.Body, req.Body, StringComparison.OrdinalIgnoreCase)
                    && Math.Abs((x.Utc - req.Utc).TotalMinutes) < 3)
                .MinBy(x => Math.Abs((x.Utc - req.Utc).TotalSeconds));
            return t == null ? null : IssCapturePlan.ForTransit(t, req.MarginSec, SunAltitude(t.Utc));
        }
        var pass = passes.Where(x => Math.Abs((x.Highest.Utc - req.Utc).TotalMinutes) < 5)
            .MinBy(x => Math.Abs((x.Highest.Utc - req.Utc).TotalSeconds));
        if (pass == null) return null;
        var rig = _profiles.ActiveEquipmentProfile;
        return IssCapturePlan.ForPass(pass, finder.LookAt,
            rig == null ? 0 : IssCapturePlan.FrameDiagonalDeg(rig.SensorWidthMm, rig.SensorHeightMm, rig.FocalLengthMm),
            req.MarginSec, SunAltitude(pass.Highest.Utc));
    }

    private Observer Site => new(_profiles.Active.Latitude, _profiles.Active.Longitude, _profiles.Active.Altitude);

    private double SunAltitude(DateTime utc) {
        var time = new AstroTime(utc);
        var eq = Astronomy.Equator(Body.Sun, time, Site, EquatorEpoch.OfDate, Aberration.Corrected);
        return Astronomy.Horizon(time, Site, eq.ra, eq.dec, Refraction.None).altitude;
    }

    public async Task RefreshOrbitAsync(CancellationToken ct) {
        if (_sats.Find(SatelliteTleService.IssNorad) is { } iss
                && DateTime.UtcNow - iss.Tle.EpochUtc < TimeSpan.FromHours(24)) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try { await _orbits.RefreshAsync(limit.Token); }
        catch (Exception ex) when (!ct.IsCancellationRequested) {
            _logger.LogInformation("No newer ISS orbit ({Reason}); using the one at hand", ex.Message);
        }
    }

    /// <summary>J2000 coordinates to send the mount to. A mount that can't stop
    /// tracking is sent where it will be looking the right way when the station
    /// comes; the others when they stop.</summary>
    public (double RaHours, double DecDeg) Target(IssCapturePlan plan) {
        var when = _equip.Telescope?.Capabilities.SupportsTrackingToggle == false ? plan.AimUtc : plan.HoldUtc;
        var p = _profiles.Active;
        var (ra, dec) = IssCapturePlan.AltAzToRaDec(plan.AltDeg, plan.AzDeg, when, p.Latitude, p.Longitude);
        return EquatorialEpoch.JNowToJ2000(ra, dec, when);
    }

    // ---- may it run ----

    public void CheckReady(IssCaptureRequest req, IssCapturePlan plan) {
        if (_equip.Camera is not { IsConnected: true })
            throw new IssCaptureException("Connect the camera first.");
        if (VideoRecordingService.FreeBytesFor(Path.Combine(_profiles.Active.ImageOutputDir, "x"))
                is >= 0 and < VideoRecordingService.MinFreeBytes)
            throw new IssCaptureException("There isn't enough space on the capture disk for a video.");
        if (!req.MoveMount) return;
        if (_equip.Telescope is not { IsConnected: true })
            throw new IssCaptureException("Connect the mount first.");
        if (Guard is { RequireHomeAfterTrip: true })
            throw new IssCaptureException("The mount safety guard has stopped the mount. Find Home first.");
        if (Guard is { AltitudeFloorDeg: > 0 } g && plan.AltDeg < g.AltitudeFloorDeg)
            throw new IssCaptureException("The ISS is lower there than the lowest altitude your rig allows.");
    }

    public void ThrowIfBusy() {
        var busy = (_services.GetService(typeof(HostActivityService)) as HostActivityService)?.Current()
            .FirstOrDefault(a => a != HostActivityService.CameraStream && a != IssCaptureService.Activity);
        if (busy != null) throw new IssCaptureException("Something else was running at that time.", busy);
        if (CameraCaptureGate.CaptureInFlight)
            throw new IssCaptureException("The camera was taking a picture at that time.");
    }

    // ---- the run ----

    public async Task BeginAsync(IssCaptureRequest req, CancellationToken ct) {
        _streamBefore = null;
        _moved = _onMoonRate = false;
        if (_stream.IsRunning) {
            _streamBefore = new StreamConfig(_stream.ExposureSeconds, _stream.Gain, _stream.BinX, _stream.BinY);
            await _stream.StopAsync();
        }
        if (!req.MoveMount || _equip.Telescope is not { } mount) return;
        _wasTracking = mount.IsTracking;
        _wasParked = mount.IsParked;
        _moved = true;
        // The guide star leaves the frame, and corrections would fight the move.
        try {
            if (_guiders.Active is { IsConnected: true, IsGuiding: true } guider) await guider.StopAsync(ct);
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            _logger.LogWarning(ex, "Could not stop guiding before the ISS move");
        }
        if (_wasParked) await mount.UnparkAsync(ct);
        if (_profiles.ActiveEquipmentProfile?.AutoSyncMountBeforeSlew != false)
            await MountTimeSync.SyncAsync(mount, _profiles.Active, ct);
    }

    public async Task<string?> PointAtAsync(IssCapturePlan plan, CancellationToken ct) {
        var (ra, dec) = Target(plan);
        var job = _slewCenter.StartJob(ra, dec, 120, force: true);
        await FinishBy(job.Task, plan.HoldUtc - TimeSpan.FromSeconds(40), () => _slewCenter.CancelJobAsync(job.Id), ct);
        if (job.State == SlewCenterState.Centered) return null;
        await GoToAsync(ra, dec, plan.HoldUtc, ct);
        return "The field couldn't be plate-solved, so the pointing is only as good as the mount's own.";
    }

    public async Task<string?> PointAtMoonAsync(DateTime deadline, CancellationToken ct) {
        var job = _bodies.StartJob("Moon");
        await FinishBy(job.Task, deadline - TimeSpan.FromSeconds(60), () => _bodies.CancelJobAsync(job.Id), ct);
        _onMoonRate = true;
        if (job.State == SolarSystemCenterState.Done) return null;
        var (ra, dec) = SolarSystemCenterService.ComputeApparent(Body.Moon, Site, DateTime.UtcNow);
        await GoToAsync(ra, dec, deadline, ct);
        try {
            if (_equip.Telescope is { Capabilities.SupportsTrackingModes: true } mount)
                await mount.SetTrackingModeAsync(TrackingMode.Lunar, ct);
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            _logger.LogWarning(ex, "Could not set the lunar tracking rate (continuing)");
        }
        return "The field couldn't be plate-solved, so the pointing is only as good as the mount's own.";
    }

    /// <summary>Waits for a pointing job, and calls it off at the deadline or
    /// when the run is canceled.</summary>
    private static async Task FinishBy(Task? job, DateTime deadline, Func<Task> cancel, CancellationToken ct) {
        if (job == null) return;
        var left = deadline - DateTime.UtcNow;
        var timer = Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct);
        if (await Task.WhenAny(job, timer) != job) {
            await cancel();
            try { await job.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); } catch { /* it has stopped the mount */ }
        }
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>A plain GoTo, unless the mount is there already.</summary>
    private async Task GoToAsync(double ra, double dec, DateTime deadline, CancellationToken ct) {
        var mount = _equip.Telescope ?? throw new IssCaptureException("Connect the mount first.");
        double Miss() => MountSlewSafety.AngularSeparationDeg(mount.RightAscension, mount.Declination, ra, dec);
        if (!mount.IsSlewing && Miss() < MissDeg) return;
        await mount.SlewAsync(ra, dec, ct);
        await Task.Delay(1500, ct);
        while (mount.IsSlewing && DateTime.UtcNow < deadline) await Task.Delay(500, ct);
        // "Not (miss under)" so that a mount without a position is refused too.
        if (mount.IsSlewing || !(Miss() < MissDeg * 2))
            throw new IssCaptureException("The mount didn't reach the position in time.");
    }

    public async Task<string?> StandStillAsync(CancellationToken ct) {
        if (_equip.Telescope is not { Capabilities.SupportsTrackingToggle: true } mount) return null;
        await mount.SetTrackingAsync(false, ct);
        for (int i = 0; i < 10 && mount.IsTracking; i++) await Task.Delay(500, ct);
        return mount.IsTracking ? "The mount kept tracking, so the station may cross a little off the middle." : null;
    }

    public async Task StartCameraAsync(IssCaptureRequest req, CancellationToken ct) {
        var cam = _equip.Camera ?? throw new IssCaptureException("Connect the camera first.");
        // A cropped frame left by a planet would let the station go by outside
        // of it. In front of the Moon or the Sun the operator chose the crop.
        if (!req.IsTransit && cam.Capabilities.SupportsRoi) await cam.SetSubframeAsync(0, 0, 0, 0, ct);
        var exposure = Math.Max(req.ExposureSec, cam.MinExposureSeconds ?? 0);
        _stream.Start(new StreamConfig(exposure, req.Gain, req.Binning, req.Binning));
        for (int i = 0; i < 60 && _stream.FrameCount == 0; i++) await Task.Delay(500, ct);
        if (_stream.FrameCount == 0)
            throw new IssCaptureException("The camera didn't deliver any frames.", _stream.LastError);
    }

    public void StartRecording(IssCaptureRequest req, IssCapturePlan plan) =>
        _video.Start(new RecordingConfig(req.IsTransit ? "ISS " + req.Body : "ISS",
            // Stopped by the run; this is for a run that can't.
            MaxDuration: plan.StopUtc - plan.StartUtc + TimeSpan.FromSeconds(30),
            BitDepth: req.BitDepth == 8 ? 8 : 16));

    public async Task<IssRecording?> StopRecordingAsync(IssCapturePlan plan) {
        var path = _video.OutputPath;
        await _video.StopAsync();
        if (path == null || !File.Exists(path)) return null;
        using var ser = new SerFileReader(path);
        if (ser.FrameCount == 0) return null;
        var middle = Enumerable.Range(0, ser.FrameCount)
            .MinBy(i => Math.Abs((ser.TimestampOf(i) - plan.AimUtc).Ticks));
        return new IssRecording(path, ser.FrameCount, _video.DroppedFrames, middle + 1);
    }

    public async Task RestoreAsync() {
        await Try("stop the recording", _video.StopAsync);
        await Try("stop the camera", _stream.StopAsync);
        if (_streamBefore is { } before && _equip.Camera is { IsConnected: true })
            await Try("start the camera view again", () => { _stream.Start(before); return Task.CompletedTask; });
        if (!_moved || _equip.Telescope is not { IsConnected: true } mount) return;
        if (_onMoonRate && mount.Capabilities.SupportsTrackingModes)
            await Try("go back to the sidereal rate", () => mount.SetTrackingModeAsync(TrackingMode.Sidereal));
        if (_wasParked) await Try("park", () => mount.ParkAsync());
        else await Try("restore tracking", () => mount.SetTrackingAsync(_wasTracking));
    }

    private async Task Try(string what, Func<Task> step) {
        try { await step(); }
        catch (Exception ex) { _logger.LogWarning(ex, "After the ISS recording: could not {What}", what); }
    }
}
