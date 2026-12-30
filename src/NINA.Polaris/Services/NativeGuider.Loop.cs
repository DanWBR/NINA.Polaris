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

// Part of the NativeGuider class — split from NativeGuider.cs for
// readability. See NativeGuider.cs for the type overview + fields.
public sealed partial class NativeGuider {
    // ----- Guide loop -----

    private enum LoopMode { Loop, Guide }

    private async Task StartLoopAsync(LoopMode mode) {
        // Guide mode keeps the session state: StartGuidingAsync has already
        // installed this run's settler and lock, and resetting here threw both
        // away whenever a Loop was running first, which is the documented way
        // to pick a star. Loop mode is a fresh session and resets.
        await StopLoopAsync(resetSession: mode == LoopMode.Loop);
        _loopCts = new CancellationTokenSource();
        var token = _loopCts.Token;
        _paused = false;
        _slewHold = false;
        _starLostCount = 0;
        _lastReacquireMs = 0;
        _warned8Bit = false;
        _badFrameStreak = 0;
        _badFrameAlerted = false;
        SetAppState(mode == LoopMode.Guide ? "Guiding" : "Looping");
        _loopTask = Task.Run(() => LoopAsync(mode, token), token);
    }

    /// <summary>Tear the guide loop down, and optionally end the session with
    /// it. <paramref name="resetSession"/> is what STOP means: no settle, no
    /// dither, no lock, no markers on the frame, badge back to Stopped.
    ///
    /// The old version returned early when no loop was running, which made STOP
    /// a no-op in exactly the case that needed it. A dither installed while a
    /// stop was in flight (the wait for the loop task below can take seconds,
    /// and IsGuiding is still true throughout) ended up with no loop to finish
    /// it, and every later press of STOP took that early return: the
    /// "Dithering: settling" banner stayed up for the rest of the night, and
    /// LiveCaptureService.ShouldPause, which holds the LIVE loop while
    /// IsDithering is raised, held it for just as long. Field report
    /// 2026-10-01: target behind the roof during a guided live stack.</summary>
    private async Task StopLoopAsync(bool resetSession = true) {
        var cts = _loopCts;
        var task = _loopTask;
        if (cts != null) {
            try { cts.Cancel(); } catch { }
            if (task != null) {
                try { await task.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            }
            _loopCts = null;
            _loopTask = null;
            // Keep what the predictive algorithm learned about this mount's worm
            // before the run's state goes away. Here rather than per frame: one
            // profile write per session instead of one per guide frame.
            PersistPredictiveModel();
            _raAlgo.GuidingStopped();
            _decAlgo.GuidingStopped();
            PersistPpecPeriod();
        }
        if (resetSession) ResetSessionState();
        // MEMOPT2: guiding retains almost nothing but churns ~2-3 full guide
        // frames + a preview JPEG per capture; under Workstation GC those freed
        // LOH segments sit as a high plateau (hundreds of MB) until the next
        // collection. Stopping the loop is a user-paced action, so compact once
        // here to hand that memory back to the OS on the SBC. Never per frame.
        if (cts != null) {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
    }

    /// <summary>Everything a guiding session owns, dropped in one place: the
    /// settle and dither state with the settler behind it, the activity phase,
    /// the lock and the multi-star references, the markers drawn on the guide
    /// frame, and the badge. Unconditional on purpose, so pressing STOP twice,
    /// or pressing it when the loop has already gone, still leaves the guider
    /// in the one state the operator asked for.
    ///
    /// The frame itself stays: the operator keeps seeing the guide camera's
    /// last picture, without the crosshair and star boxes of a session that is
    /// over. They come back when guiding starts again, from their own pick or
    /// from the auto-selection.</summary>
    private void ResetSessionState() {
        SettleResult? abandoned = null;
        lock (_settleLock) {
            // A waiter (the live-stack dither trigger, the sequencer) is owed an
            // answer. Dropping the settler without one left it waiting for an
            // event that could no longer come.
            if (_settler != null) {
                abandoned = new SettleResult {
                    Status = 1, Error = "Guiding stopped before the settle finished",
                    TotalFrames = 0, DroppedFrames = 0
                };
            }
            IsSettling = false;
            IsDithering = false;
            _settleActive = false;
            _settler = null;
            LastSettleStatus = null;
            LastSettleAt = null;
            _settleErrPx = 0; _settleBelowSec = 0; _settleElapsedSec = 0;
        }
        _paused = false;
        // Preview carries its own slew hold beside HandleMountSlewAsync; the
        // session owns it too, so the reset drops it with the rest.
        _slewHold = false;
        _starLostCount = 0;
        _haveLock = false;
        _perf.Reset(NowMs());
        _calAnchorActive = false;
        _multiStar.Clear();
        ClearViewMarkers();
        SetActivity(null);
        SetAppState("Stopped");
        if (abandoned != null) RaiseSettled(abandoned);
    }

    private async Task LoopAsync(LoopMode mode, CancellationToken ct) {
        var cam = _equipment.GuideCamera!;
        var mount = _equipment.Telescope;
        // Field-diagnostic: confirm the exposure/gain/bin the loop is
        // actually capturing with, so the debug log makes it obvious the
        // settings are being applied (and at what values).
        _logger.LogInformation(
            "Native guide loop ({Mode}) starting: exposure={ExpMs}ms gain={Gain} bin={Bin}",
            mode, Math.Max(50, Rig.NativeGuideExposureMs), EffectiveGuideGain, Rig.NativeGuideBin);
        try {
            while (!ct.IsCancellationRequested) {
                long iterStart = NowMs();
                try {
                    if (mode == LoopMode.Loop) {
                        var limg = await CaptureFullAsync(cam, ct, "Exposing");
                        if (limg != null) {
                            _lastFrame = limg; _lastFrameOriginX = 0; _lastFrameOriginY = 0;
                            BuildView(double.NaN, double.NaN, 0, false);
                        }
                    } else if (_paused) {
                        await SettleAfterPulse(200, ct);
                    } else if (MountIsSlewing(mount)) {
                        // A GoTo / slew-and-center is moving the mount under the
                        // guide loop: the locked star is leaving the frame. Hold —
                        // never pulse on a moving star — and remember a slew
                        // happened so we re-acquire once it stops.
                        if (!_slewHold) {
                            _slewHold = true;
                            SetAppState("Slewing");
                            _logger.LogInformation("Native guiding: mount slewing, holding");
                        }
                        await SettleAfterPulse(300, ct);
                    } else if (_slewHold) {
                        // Slew finished: settle mechanically, drop the stale lock,
                        // pick a FRESH star on the new field and resume guiding —
                        // exactly what the operator expects after any slew.
                        _slewHold = false;
                        try {
                            await Task.Delay(TimeSpan.FromSeconds(2), ct);
                            _haveLock = false;
                            await AutoSelectStarAsync(ct);
                            if (_haveLock) {
                                _raAlgo?.Reset(); _decAlgo?.Reset();
                                await BuildMultiStarAsync(ct);
                                SetAppState("Guiding");
                                _logger.LogInformation("Native guiding re-acquired a star after the slew");
                            } else {
                                RaiseAlert("Guiding paused after slew: no guide star found; select one manually.");
                            }
                        } catch (OperationCanceledException) { throw; }
                        catch (Exception ex) {
                            _logger.LogWarning(ex, "Post-slew guide re-acquire failed");
                        }
                    } else {
                        await GuideOnceAsync(cam, mount, ct);
                    }
                } catch (OperationCanceledException) {
                    break;
                } catch (Exception ex) {
                    // Never throw out of the loop. Log + continue.
                    _logger.LogError(ex, "Native guide loop iteration failed");
                    await SettleAfterPulse(500, ct);
                }
                // MEMOPT2: cadence floor. The loop was paced only by the camera
                // blocking for the exposure; a cam that returns faster than the
                // nominal exposure (short exposures, cached/streamed frames, or a
                // capture that fails fast) spun the loop and churned a full guide
                // frame + preview per iteration — the +500 MB GC plateau. Sleep
                // the remainder of the exposure period so the loop runs at ~1
                // frame / exposure. The star-lost + error paths already dwell,
                // so their elapsed >= period and this adds nothing there.
                int period = Math.Max(50, Rig.NativeGuideExposureMs);
                int rest = period - (int)(NowMs() - iterStart);
                if (rest > 0) {
                    try { await Task.Delay(rest, ct); }
                    catch (OperationCanceledException) { break; }
                }
            }
        } finally {
            _logger.LogInformation("Native guide loop exited");
        }
    }

    /// <summary>True when the mount reports it is slewing. Guarded: a driver that
    /// throws on the IsSlewing read must never break the guide loop (it just means
    /// "not slewing" for this frame).</summary>
    private static bool MountIsSlewing(ITelescope? mount) {
        if (mount == null || !mount.IsConnected) return false;
        try { return mount.IsSlewing; }
        catch { return false; }
    }

    private async Task GuideOnceAsync(ICamera cam, ITelescope? mount, CancellationToken ct) {
        int expMs = Math.Max(50, Rig.NativeGuideExposureMs);

        // React to a German-equatorial meridian flip (pier-side change) before
        // measuring, so this frame's correction uses the adjusted calibration.
        // A slew is not a stall: restart the monitor's clock while it runs.
        if (await HandleMountSlewAsync(cam, mount, ct)) { _perf.Rearm(NowMs()); return; }

        await HandlePierSideChangeAsync(cam, mount, ct);

        var (curX, curY, found, snr, hfd) = await MeasureGuideStarAsync(cam, ct);

        if (!found) {
            _starLostCount++;
            // PHD2 arms the distance checker on a lost frame: the offsets that
            // come back right after a loss are not to be trusted yet.
            _distanceChecker.Activate();
            // Surface a distinct state the GUIDE UI already understands (PHD2
            // parity: StarLost -> "LostLock"). Without this the badge stayed
            // green "Guiding" through a whole cloud-out and the user had no
            // signal the star was gone. Skip the pulse; alert occasionally.
            if (AppState == "Guiding") SetAppState("LostLock");
            if (_starLostCount % 5 == 1) RaiseAlert("Guide star lost; skipping correction.");
            int blindMs = await DeducedMoveAsync(mount, expMs, ct);
            PushStep(new PortableGuideStep(NowMs(), 0, 0, 0, 0, blindMs, 0, snr, hfd, false));
            BuildView(curX, curY, snr, false);

            // A settle in progress keeps its clock running while the star is
            // gone. Until this the settler was only consulted on frames that
            // found the star, so a dither that pushed the star out of the search
            // window (or a cloud over a settle) left IsSettling raised for the
            // whole loss: "Settling" on screen with no way out, and the LIVE
            // loop parked behind it well past the timeout it had been given.
            AdvanceSettle(null);

            // RE-ACQUISITION. Widening the search (see RecoverySearchRegionFor)
            // handles a star that merely drifted; it can't help once the star has
            // left even the widened window. Then the ONLY thing that recovered
            // guiding was the user doing stop → loop → start by hand, which
            // re-detects on the full frame. Field report: "a guiagem nativa não
            // sobrevive a alguns instantes de nuvens — não consegue pegar a estrela
            // de volta e realinhar. Tenho que dar stop, loop e depois start guiding
            // manualmente. Isso é crítico para processos de captura longa."
            // Do that automatically instead, once, after the widened search has had
            // its chance.
            await MaybeReacquireAsync(cam, ct);
            _perf.NoteNotApplied(NowMs());
            await CheckPerformanceAsync(cam, ct);

            // Back off while the star is gone so a long cloud-out doesn't spin
            // the loop at full tilt hammering captures (and, on short exposures,
            // the shared INDI link). The dwell scales with the exposure period.
            int dwell = Math.Clamp(Math.Max(50, Rig.NativeGuideExposureMs), 200, 2000);
            try { await Task.Delay(dwell, ct); } catch (OperationCanceledException) { }
            return;
        }
        double dx = curX - _lockX;
        double dy = curY - _lockY;

        // PHD2 runs two gates before it will move the mount on a measurement.
        //
        // The mass check asks whether the thing just centroided is the same
        // star: a cloud, a satellite or a neighbour drifting into the window
        // changes the mass, and guiding on that is guiding on noise.
        bool measuring = AppState == "Guiding" && !_paused && !IsSettling;
        _massChecker.SetExposure(expMs, isAutoExposure: false);
        if (measuring && _massChecker.CheckMass(_lastFindMass)) {
            var lim = _massChecker.LastLimits;
            _logger.LogDebug("Frame dropped: star mass {Mass:F0} outside ({Low:F0}, {High:F0}), median {Med:F0}",
                             _lastFindMass, lim.Low, lim.High, lim.Median);
            if (MassGateStuck(++_massRejectStreak)) {
                _logger.LogWarning(
                    "Native guide: {N} frames in a row dropped on star mass ({Mass:F0} against a median of {Med:F0}); "
                    + "resetting the mass check to the star now being measured",
                    _massRejectStreak, _lastFindMass, lim.Median);
                RaiseAlert("Guide star brightness changed; the mass check now follows the new level.", "info");
                _massChecker.Reset();
                _massRejectStreak = 0;
            }
            SetActivity(null);
            int blindMs = await DeducedMoveAsync(mount, expMs, ct);
            PushStep(new PortableGuideStep(NowMs(), 0, 0, 0, 0, blindMs, 0, snr, hfd, false));
            BuildView(curX, curY, snr, true);
            _distanceChecker.Activate();
            await NoteRejectedWhileLostAsync(cam, ct);
            _perf.NoteNotApplied(NowMs());
            await CheckPerformanceAsync(cam, ct);
            return;
        }
        _massChecker.AppendData(_lastFindMass);
        _massRejectStreak = 0;

        // The distance check drops an implausible jump while recovering from a
        // star loss. With PHD2's default (tolerate jumps off) the tolerance is
        // effectively infinite and this only bites in the five seconds after a
        // loss, where PHD2 forces a tolerance of 2.
        double distPx = Math.Sqrt(dx * dx + dy * dy);
        if (!_distanceChecker.CheckDistance(distPx, double.MaxValue,
                                            _errorTracker.AvgDistanceLong,
                                            _errorTracker.FrameCount, measuring)) {
            _logger.LogDebug("Frame dropped: offset {Dist:F2}px against a smoothed average of {Avg:F2}px",
                             distPx, _errorTracker.AvgDistanceLong);
            SetActivity(null);
            int blindMs = await DeducedMoveAsync(mount, expMs, ct);
            PushStep(new PortableGuideStep(NowMs(), 0, 0, 0, 0, blindMs, 0, snr, hfd, false));
            BuildView(curX, curY, snr, true);
            await NoteRejectedWhileLostAsync(cam, ct);
            _perf.NoteNotApplied(NowMs());
            await CheckPerformanceAsync(cam, ct);
            return;
        }

        // The star is back only when a measurement passes both gates. A
        // widened search that finds something the distance check then drops
        // used to clear the loss: the count never reached the re-acquisition,
        // and the state flicked back to Guiding long enough to let a dither
        // through with no star (field, 2026-10-18).
        if (_starLostCount > 0 && AppState == "LostLock") SetAppState("Guiding");
        _starLostCount = 0;

        var (raPx, decPx) = MountCoordTransform.CameraToMount(_calibration, dx, dy);
        // PHD2 Guider::UpdateCurrentDistance, the averages the gate above reads.
        if (measuring) _errorTracker.Update(distPx, Math.Abs(raPx));
        else _errorTracker.Seed(distPx, Math.Abs(raPx));

        // Did the last compensated Dec reversal overshoot? Halve the amount
        // when it did, and stop compensating after repeated overshoots.
        var blc = _backlashComp.Observe(decPx, Math.Max(0.3, Rig.NativeMinMoveDecPx));
        if (blc == BacklashObservation.Reduced) {
            _logger.LogInformation("Native guide: Dec backlash compensation overshot; reduced to {Ms} ms",
                                   _backlashComp.AppliedMs);
        } else if (blc == BacklashObservation.Disabled) {
            _logger.LogWarning("Native guide: Dec backlash compensation kept overshooting; turned off for this session");
            RaiseAlert("Dec backlash compensation kept overshooting; turned off for this session.");
        }

        // Frame interval for the (time-aware) predictive algorithm; reactive
        // algorithms ignore it. First frame falls back to the exposure period.
        long nowMs = NowMs();
        double dtSec = _lastGuideMs > 0 ? (nowMs - _lastGuideMs) / 1000.0 : expMs / 1000.0;
        _lastGuideMs = nowMs;

        // Per-axis algorithm: correction (pixels) to apply this frame.
        var frame = new GuideFrameInfo(dtSec, snr, expMs / 1000.0);
        double raCorr = _raAlgo.Result(raPx, frame);
        double decCorr = _decAlgo.Result(decPx, frame);

        // Predicted next-frame error (pixels) when a predictive algorithm is
        // active, for the guide-chart overlay; 0 for reactive algorithms.
        double scaleP = PixelScale > 0 ? PixelScale : 1.0;
        double predRaAs = ((_raAlgo as PpecAlgorithm)?.LastPrediction
                           ?? (_raAlgo as PredictiveAlgorithm)?.LastPredictedError ?? 0.0) * scaleP;
        double predDecAs = (_decAlgo as PredictiveAlgorithm)?.LastPredictedError * scaleP ?? 0.0;

        // Rates: RA scaled for declination, Dec from calibration.
        double decRad = (mount != null && !double.IsNaN(mount.Declination))
            ? mount.Declination * Deg2Rad : _calibration.DeclinationRad;
        double raRate = MountCoordTransform.RaRateAtDec(_calibration, decRad);
        double decRate = _calibration.YRate;

        // Only the per-axis Max Duration bounds the pulse, as in PHD2's
        // Scope::MoveAxis. It used to be capped at the exposure as well, so a
        // one-second exposure silently turned a 2500 ms limit into 1000 ms and
        // a large excursion took several frames to come back.
        int maxRaMs  = Math.Max(0, Rig.NativeMaxRaDurationMs);
        int maxDecMs = Math.Max(0, Rig.NativeMaxDecDurationMs);

        int raMs = MountCoordTransform.ComputeMoveDurationMs(raCorr, raRate, maxRaMs);
        int decMs = MountCoordTransform.ComputeMoveDurationMs(decCorr, decRate, maxDecMs);

        // Direction: correction moves the star back toward lock. PHD2
        // calibration measured WEST as +X-rate and SOUTH as +Y-rate, so a
        // positive RA error (star drifted +RA-px) is corrected by pulsing
        // EAST, positive Dec by NORTH.
        var raDir = raCorr >= 0 ? GuideDirections.guideEast : GuideDirections.guideWest;
        var decDir = decCorr >= 0 ? GuideDirections.guideNorth : GuideDirections.guideSouth;

        // Declination guide mode: applied here, at the move stage, so the
        // algorithm still sees every error.
        if (SuppressesDecPulse(Rig.NativeDecGuideMode, decDir)) decMs = 0;

        // Dec backlash compensation: on a direction reversal, add the measured
        // slack take-up, re-clamped to the runaway guard.
        if (decMs > 0) decMs = Math.Min(_backlashComp.Adjust(decDir, decMs), maxDecMs);

        if (mount != null && mount.IsConnected && mount.Capabilities.SupportsPulseGuide) {
            _mountLostCount = 0;
            try {
                if (raMs > 0) await mount.PulseGuideAsync(raDir, raMs, ct);
                if (decMs > 0) await mount.PulseGuideAsync(decDir, decMs, ct);
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Pulse guide failed");
            }
        } else {
            // Mount went away mid-session: pulses are dropped, so the star drifts
            // and RMS climbs. Make that visible instead of failing silently.
            _mountLostCount++;
            if (_mountLostCount % 5 == 1)
                RaiseAlert("Mount not connected: guide pulses are being dropped.");
        }

        double scale = PixelScale > 0 ? PixelScale : 1.0;
        var step = new PortableGuideStep(
            NowMs(),
            raPx * scale, decPx * scale,
            raPx, decPx,
            raMs, decMs,
            snr, hfd, true,
            predRaAs, predDecAs);
        PushStep(step);
        BuildView(curX, curY, snr, true);

        // Settle progress (dither / start).
        AdvanceSettle(Math.Sqrt(raPx * raPx + decPx * decPx));

        // Performance watch: the camera-frame offset, before any correction.
        _perf.NoteApplied(NowMs(), dx, dy);
        await CheckPerformanceAsync(cam, ct);

        // Delay so the loop cadence ≈ exposure period (capture already
        // consumed most of it; the camera blocks for the exposure).
        await Task.CompletedTask;
    }

    /// <summary>Dead reckoning, as PHD2 does it: while no star can be measured,
    /// an algorithm that knows the gear goes on correcting what it predicts.
    /// Only PPEC does, and only on RA. Returns the pulse sent, ms.</summary>
    private async Task<int> DeducedMoveAsync(ITelescope? mount, int expMs, CancellationToken ct) {
        double corr = _raAlgo.Deduce(expMs / 1000.0);
        if (corr == 0.0 || !_calibration.IsValid) return 0;
        if (mount is not { IsConnected: true } || !mount.Capabilities.SupportsPulseGuide) return 0;
        double decRad = double.IsNaN(mount.Declination) ? _calibration.DeclinationRad : mount.Declination * Deg2Rad;
        int ms = MountCoordTransform.ComputeMoveDurationMs(
            corr, MountCoordTransform.RaRateAtDec(_calibration, decRad), Math.Max(0, Rig.NativeMaxRaDurationMs));
        if (ms <= 0) return 0;
        try {
            await mount.PulseGuideAsync(corr >= 0 ? GuideDirections.guideEast : GuideDirections.guideWest, ms, ct);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.LogWarning(ex, "Pulse guide failed");
            return 0;
        }
        return ms;
    }

    /// <summary>Test seam: a guiding session as the loop leaves it between
    /// frames, without a camera, a mount or a star: a lock, a frame with the
    /// marker drawn on it, and the state the operator reads on the badge. What
    /// STOP has to undo.</summary>
    internal void InstallSessionForTest(string appState) {
        _lockX = 8; _lockY = 8;
        _haveLock = true;
        _view = new ViewFrame {
            Pixels = new ushort[16 * 16], Width = 16, Height = 16, BitDepth = 16,
            LockX = 8, LockY = 8, HaveLock = true, FrameId = ++_viewSeq
        };
        _view.Stars.Add((8, 8, 42.0, true, true));
        SetAppState(appState);
    }

    /// <summary>Test seam: is a star locked? The lock itself is internal
    /// geometry; whether there is one decides if a start picks again.</summary>
    internal bool HasLockForTest => _haveLock;

    /// <summary>Test seam: a calibration and a (never started) guide loop, so a
    /// dither is accepted and applied without a camera or a mount.</summary>
    internal void InstallCalibratedLoopForTest(GuideCalibration cal) {
        _calibration = cal;
        _loopCts = new CancellationTokenSource();
    }

    /// <summary>Test seam: the current lock position (camera pixels).</summary>
    internal (double X, double Y) LockForTest => (_lockX, _lockY);

    /// <summary>Test seam: install a settle exactly as DitherAsync or StartAsync
    /// would, without needing a camera, a mount or a star. The state machine is
    /// what the tests drive; the guide loop that normally feeds it is not.</summary>
    internal void InstallSettleForTest(double settlePixels, double settleSec, double timeoutSec, bool dithering) {
        lock (_settleLock) {
            IsSettling = true;
            IsDithering = dithering;
            LastSettleStatus = "settling";
            _settleThresholdPx = settlePixels;
            _settleTimeSec = settleSec;
            _settleTimeoutSec = timeoutSec;
            _settleActive = true;
            _settleErrPx = 0; _settleBelowSec = 0; _settleElapsedSec = 0;
            _settler = new GuidingSettler(settlePixels, settleSec, timeoutSec, NowMs());
        }
    }

    /// <summary>Test seam: the invariant the settle lock exists to keep. A raised
    /// IsSettling with no settler behind it is the orphaned state that showed
    /// "Settling" for the rest of a night. (The reverse, a settler with the flag
    /// lowered, is the legitimate paused state.)</summary>
    internal bool SettleInvariantHolds {
        get { lock (_settleLock) return !IsSettling || _settler != null; }
    }

    /// <summary>Advance the settle in progress, if any, by one guide frame.
    /// <paramref name="totalErrPx"/> is the measured distance to the lock, or
    /// null on a frame that did not find the star (which still counts against
    /// the timeout). Runs under the settle lock so a dither arriving from
    /// another thread cannot interleave with the terminal branch; the
    /// <see cref="Settled"/> event is raised after the lock is released, so a
    /// handler that turns straight around and dithers again cannot deadlock.
    /// Its own method so the two frame paths cannot drift apart again.</summary>
    internal void AdvanceSettle(double? totalErrPx) {
        SettleResult? result = null;
        lock (_settleLock) {
            if (_settler == null) return;
            long now = NowMs();
            var state = totalErrPx.HasValue
                ? _settler.Update(totalErrPx.Value, now)
                : _settler.Tick(now);
            // Snapshot live progress for the WS/UI ASIAIR-style readout. A lost
            // star keeps the last measured error on screen rather than a zero
            // that would read as "settled".
            if (totalErrPx.HasValue) _settleErrPx = totalErrPx.Value;
            _settleBelowSec = _settler.BelowSeconds(now);
            _settleElapsedSec = _settler.ElapsedSeconds(now);
            if (state == GuidingSettler.State.Settling) {
                IsSettling = true;
                return;
            }
            IsSettling = false;
            _settleActive = false;
            bool ok = state == GuidingSettler.State.Done;
            LastSettleStatus = ok ? "done" : "failed";
            LastSettleAt = DateTime.UtcNow;
            // A dither just finished settling: drop the error history that
            // accumulated against the old lock so the RMS reflects only
            // post-dither guiding, not the dither excursion itself.
            if (IsDithering) _rms.Reset();
            IsDithering = false;
            _settler = null;
            result = new SettleResult {
                Status = ok ? 0 : 1,
                Error = ok ? null : (totalErrPx.HasValue ? "Settle timed out" : "Settle timed out (star lost)"),
                TotalFrames = 0,
                DroppedFrames = 0
            };
        }
        _raAlgo.SettleDone(result.Status == 0);
        _decAlgo.SettleDone(result.Status == 0);
        RaiseSettled(result);
    }

    /// <summary>Raised outside the settle lock, always: a handler that turns
    /// straight around and dithers again would otherwise deadlock.</summary>
    private void RaiseSettled(SettleResult result) {
        if (result.Status != 0)
            _logger.LogWarning("Native settle failed: {Why}", result.Error);
        Settled?.Invoke(result);
    }

    // ----- Capture + centroid helpers -----

    // Hard ceiling on how long a single guide/calibration capture may wait
    // for its BLOB. IndiCamera's own deadline is exposure + 60 s, sized for
    // big imaging downloads; for a guide cam that turns ONE dropped frame
    // into a 60 s+ stall (and, during calibration, aborts the whole run).
    // A guide BLOB is tiny, so exposure + this cushion is plenty even on a
    // Pi over USB + LAN, while failing fast enough to retry.
    private const int GuideCaptureCushionMs = 8000;

    // One-shot guard so we warn at most once per loop session (reset in
    // StartLoop) when the guide camera is actually delivering 8-bit frames.
    private bool _warned8Bit;

    /// <summary>Warn (once per session) when the guide frames come back
    /// effectively 8-bit despite the RAW16 enforcement in the camera adapter.
    /// An 8-bit FITS frame is decoded into the HIGH byte of each 16-bit sample
    /// (value &lt;&lt; 8), so every pixel's low byte is zero and only 256 grey
    /// levels exist — the preview posterizes ("totally pixelated", few B&amp;W
    /// nuances) even though guiding still works on the raw star peaks. The fix
    /// is to set the camera capture format to RAW16 (RIGS / INDI panel); this
    /// just tells the user that's what's happening.</summary>
    private void WarnIfEightBitOnce(IImageData img) {
        if (_warned8Bit) return;
        var d = img.Data;
        if (d == null || d.Length == 0) return;
        // Sample evenly across the frame: if every non-zero sample has a zero
        // low byte, the data is 8-bit shifted into the high byte. A genuine
        // 12/16-bit frame has varied low bytes, so this won't false-positive.
        int n = d.Length;
        int step = Math.Max(1, n / 4096);
        bool anyNonZero = false, anyLowByte = false;
        for (int i = 0; i < n; i += step) {
            ushort v = d[i];
            if (v == 0) continue;
            anyNonZero = true;
            if ((v & 0xFF) != 0) { anyLowByte = true; break; }
        }
        if (!anyNonZero) return;   // empty / dropped frame; re-check next time
        _warned8Bit = true;
        if (!anyLowByte) {
            RaiseAlert(
                "Guide camera is sending 8-bit (RAW8) frames — the preview will look " +
                "posterized/pixelated. Set the camera capture format to RAW16 " +
                "(RIGS or the INDI control panel) for smooth guide images.", "warn");
        }
    }

    /// <summary>Captures in a row that gave no usable frame, and whether that
    /// streak has been announced. A Loop that only ever got empty or failed
    /// frames used to keep reporting "Looping" with nothing said anywhere
    /// except one log line per failed capture.</summary>
    private int _badFrameStreak;
    private bool _badFrameAlerted;
    internal const int BadFrameAlertAfter = 3;

    internal void NoteBadFrame(string why) {
        _badFrameStreak++;
        if (_badFrameStreak < BadFrameAlertAfter || _badFrameAlerted) return;
        _badFrameAlerted = true;
        RaiseAlert($"No usable guide frame in {_badFrameStreak} captures in a row: {why}");
    }

    internal void NoteGoodFrame() {
        if (_badFrameAlerted) RaiseInfo("Guide frames are arriving again.");
        _badFrameStreak = 0;
        _badFrameAlerted = false;
    }

    /// <summary>True when every pixel is 0. A sensor read always carries
    /// offset and noise, so this is a frame whose data never arrived.</summary>
    internal static bool IsEmptyFrame(ushort[]? data)
        => data is { Length: > 0 } && data.AsSpan().IndexOfAnyExcept((ushort)0) < 0;

    private async Task<IImageData?> CaptureFullAsync(ICamera cam, CancellationToken ct, string? phase = null) {
        int expMs = Math.Max(50, Rig.NativeGuideExposureMs);
        int bin = Math.Clamp(Rig.NativeGuideBin <= 0 ? 1 : Rig.NativeGuideBin, 1, 4);
        // Gain comes from the single resolver (EffectiveGuideGain) so the
        // capture, the dark library and the log can never disagree about
        // which gain the sensor is running at.
        int? gain = Rig.NativeGuideGain > 0 ? EffectiveGuideGain : null;
        // FailFast: the next guide frame is the retry. A lost frame costs one
        // frame instead of a close/reopen and a second exposure.
        var opts = new CaptureOptions(Gain: gain, BinX: bin, BinY: bin, FailFast: true);
        // Bound the capture to a guide-sized budget. CaptureAsync honours the
        // token (it registers cancellation on its BLOB TCS), so a linked CTS
        // that fires our deadline unblocks the await without waiting on the
        // imaging-sized 60 s budget. A dropped BLOB is common at RA direction
        // reversal on USB guide cams (e.g. ASI120MM Mini) when motor inrush
        // glitches the camera/USB; here it fails in seconds so the caller can
        // re-capture instead of the whole sequence dying.
        int budgetMs = expMs + GuideCaptureCushionMs;
        using var capCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        capCts.CancelAfter(budgetMs);
        // Surface the wait to the GUIDE UI so Loop / Auto-select aren't silent.
        if (phase != null) SetActivity(phase, expMs);
        // Wait for any exposure already in flight from this guider rather than
        // start a second one over it. The budget covers the wait too: a frame
        // stuck behind a wedged one is not worth more than one frame's time.
        try {
            await _captureGate.WaitAsync(capCts.Token);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            _logger.LogWarning("Guide capture waited {Ms} ms for the camera and gave up", budgetMs);
            NoteBadFrame("the guide camera stays busy with an earlier exposure.");
            if (phase != null) SetActivity(null);
            return null;
        } catch (OperationCanceledException) {
            if (phase != null) SetActivity(null);
            throw;
        }
        try {
            var img = await cam.CaptureAsync(expMs / 1000.0, opts, capCts.Token);
            // Checked before calibration, which could otherwise turn a real
            // frame into zeros or hide an empty one.
            if (IsEmptyFrame(img?.Data)) {
                _logger.LogWarning("Guide camera returned an empty frame (every pixel 0)");
                NoteBadFrame("the guide camera returns empty frames (every pixel 0), so its data "
                    + "is not crossing the USB link. Try another cable or another USB port.");
                return null;
            }
            if (img != null) NoteGoodFrame();
            // Apply the dark library / bad-pixel map (per NativeGuideCalibrationMode)
            // before any consumer sees the frame, so star detection, the multi-star
            // tracker, calibration and the live view all run on a calibrated frame.
            if (img?.Data != null) {
                ApplyCalibrationInPlace(img.Data, img.Properties.Width, img.Properties.Height);
                WarnIfEightBitOnce(img);
            }
            return img;
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            // Our budget elapsed, not a user Stop: a dropped/stalled frame.
            // Abort the exposure so the driver resets before the next attempt.
            _logger.LogWarning("Guide capture exceeded {Ms} ms budget (dropped BLOB?); aborting to recover", budgetMs);
            NoteBadFrame($"each capture runs past its {budgetMs} ms budget without a frame.");
            // Bound the abort: if the INDI link itself wedged (dropped BLOB at
            // RA reversal / cloud-out on a USB guide cam), an unbounded abort
            // hangs the loop forever -- Stop then times out and abandons a
            // zombie that still holds the guide camera, so reconnecting can't
            // recover and the user is forced over to external PHD2. Cap it so
            // the loop always stays responsive to Stop/Disconnect.
            try {
                using var abortCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await cam.AbortExposureAsync(abortCts.Token);
            } catch { }
            return null;
        } catch (OperationCanceledException) {
            throw;
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Guide capture failed");
            NoteBadFrame(ex.Message);
            return null;
        } finally {
            _captureGate.Release();
            // The capture wait is over; the caller sets the next phase
            // ("Selecting", etc.) if there is one.
            if (phase != null) SetActivity(null);
        }
    }

    /// <summary>
    /// Detect a German-equatorial pier-side change (meridian flip) mid-session
    /// and react per the rig setting: "mirror" adjusts the existing calibration
    /// in place (PHD2-style: RA angle + 180 deg, optional Dec flip), avoiding a
    /// recalibration; "recalibrate" runs a fresh calibration; "off" ignores it.
    /// No-op when either the calibration side or the current side is unknown, so
    /// a driver that doesn't report SideOfPier never triggers a bogus flip.
    /// </summary>
    private async Task HandlePierSideChangeAsync(ICamera cam, ITelescope? mount, CancellationToken ct) {
        if (mount == null || !_calibration.IsValid) return;
        var mode = (Rig.NativePierSideHandling ?? "mirror").Trim().ToLowerInvariant();
        if (mode == "off") return;

        var nowSide = mount.SideOfPier;
        if (nowSide == PierSide.pierUnknown) return; // driver doesn't report it
        // Compare against the running baseline seeded at guiding start, NOT the
        // side stamped into the calibration. A freshly measured (or reconciled)
        // calibration is ground truth for the current side, so we must never
        // mirror it on the strength of a stale stamped side — we react only to a
        // pier side that CHANGES while guiding. (Lazily adopt the baseline here
        // if it was unknown at start, e.g. the driver only reported it later.)
        if (_loopPierBaseline == PierSide.pierUnknown) {
            _loopPierBaseline = nowSide;
            return;
        }
        if (nowSide == _loopPierBaseline) return; // no flip observed

        if (mode == "recalibrate") {
            RaiseAlert($"Pier side changed to {nowSide}; recalibrating.");
            // Force a fresh star pick + calibration on the new side.
            _haveLock = false;
            _multiStar.Clear();
            await CalibrateAsync(ct);
            if (_calibration.IsValid) {
                await BuildMultiStarAsync(ct);
                _raAlgo.Reset();
                _decAlgo.Reset();
                _backlashComp.Reset();
                _loopPierBaseline = nowSide;
                SetAppState("Guiding");
            } else {
                RaiseAlert("Recalibration after pier flip failed; guiding paused.");
            }
            return;
        }

        // Default: mirror the calibration in place.
        _calibration = MountCoordTransform
            .FlipForPierChange(_calibration, Rig.NativeReverseDecAfterFlip)
            with { CalibrationPierSide = nowSide };
        _loopPierBaseline = nowSide;
        _raAlgo.Reset();
        _decAlgo.Reset();
        _backlashComp.Reset();
        // The field also rotated 180 deg, so re-seed the multi-star set and the
        // lock star on the new side.
        _haveLock = false;
        await AutoSelectStarAsync(ct);
        if (_haveLock) {
            await BuildMultiStarAsync(ct);
            // AutoSelectStarAsync set the state to "Selected"; we're still
            // actively guiding on the new side, so restore "Guiding" —
            // otherwise the badge stays stuck on "Selected" after the flip
            // even though the loop keeps correcting (as the recalibrate branch
            // above already does on success).
            SetAppState("Guiding");
        }
        RaiseAlert($"Pier side changed to {nowSide}; calibration mirrored.");
    }

    /// <summary>Measure the guide-star field offset this frame. The primary is
    /// always measured by the single-star path; when multi-star is engaged the
    /// secondaries then refine that measurement on the same frame, the way PHD2
    /// does it. The result is returned as an effective primary position
    /// (lock + offset), so the caller's <c>cur - lock</c> math is unchanged.</summary>
    private async Task<(double x, double y, bool found, double snr, double hfd)>
            MeasureGuideStarAsync(ICamera cam, CancellationToken ct) {
        // Widen the window while the star is missing so a star that merely
        // drifted during a cloud is found again instead of being lost forever.
        var (x, y, found, snr, hfd) = await FindStarDetailedAsync(cam, ct,
            RecoverySearchRegionFor(_starLostCount, SearchRegion, MaxRecoverySearchRegion));

        if (!found || !Rig.NativeMultiStar || _multiStar.Count <= 1) return (x, y, found, snr, hfd);

        var img = _lastFrame;
        if (img == null) return (x, y, found, snr, hfd);

        // PHD2 refines only while actually guiding and not settling: during a
        // dither the secondaries are measuring the move, not the seeing.
        bool allowRefine = AppState == "Guiding" && !IsSettling;
        var res = _multiStar.Refine(img.Data, img.Properties.Width, img.Properties.Height,
                                    x, y, snr, hfd, x - _lockX, y - _lockY, allowRefine);
        return (_lockX + res.OffsetX, _lockY + res.OffsetY, true, res.Snr, res.Hfd);
    }

    /// <summary>Detect a primary + secondary guide stars on a fresh full frame
    /// and seed the multi-star tracker. The primary reference is the current
    /// lock; secondaries are the next-brightest interior, non-saturated stars
    /// kept a minimum distance apart. No-op (single-star) when disabled, the
    /// max is 1, or fewer than two suitable stars exist.</summary>
    private async Task BuildMultiStarAsync(CancellationToken ct) {
        _multiStar.Clear();
        if (!Rig.NativeMultiStar) return;
        int maxStars = Math.Clamp(Rig.NativeMaxGuideStars, 1, 12);
        if (maxStars <= 1 || !_haveLock) return;

        var cam = _equipment.GuideCamera!;
        try { await cam.SetSubframeAsync(0, 0, 0, 0, ct); } catch { }
        var img = await CaptureFullAsync(cam, ct, "Exposing");
        if (img == null) return;

        SetActivity("Selecting");
        int w = img.Properties.Width, h = img.Properties.Height;
        var stars = GuideStarDetector().Detect(img.Data, w, h);

        int margin = StarEdgeMargin();
        double satGuard = SaturationLevelFor(img);
        double minSep = SearchRegion * 3.0;

        var refs = new List<(double x, double y)> { (_lockX, _lockY) };
        foreach (var s in stars
                     .Where(s => s.X >= margin && s.Y >= margin &&
                                 s.X <= w - margin && s.Y <= h - margin)
                     .Where(s => !IsSaturated(s, satGuard))
                     .OrderByDescending(s => s.Flux)) {
            if (refs.Count >= maxStars) break;
            bool near = refs.Any(r => (r.x - s.X) * (r.x - s.X) +
                                      (r.y - s.Y) * (r.y - s.Y) < minSep * minSep);
            if (near) continue;
            refs.Add((s.X, s.Y));
        }

        if (refs.Count > 1) {
            _multiStar.Reset(refs);
            _logger.LogInformation("Native multi-star: tracking {N} stars", refs.Count);
        } else {
            _logger.LogInformation("Native multi-star: only the primary star found; single-star guiding");
        }
        SetActivity(null);
    }

    private async Task<(double x, double y, bool found)> FindStarAsync(ICamera cam, CancellationToken ct,
            int? searchRegion = null) {
        var (x, y, found, _, _) = await FindStarDetailedAsync(cam, ct, searchRegion);
        return (x, y, found);
    }

    /// <summary>Capture + locate the guide star with a few retries. A single
    /// dropped INDI BLOB (common at RA direction reversal on USB guide cams
    /// such as the ASI120MM Mini, where motor inrush glitches the camera)
    /// must never abort the whole calibration, so re-capture (no extra pulse)
    /// a few times before giving up. Returns found=false only if every
    /// attempt fails.</summary>
    private async Task<(double x, double y, bool found)> FindStarWithRetryAsync(
            ICamera cam, CancellationToken ct, int? searchRegion = null, int attempts = 3) {
        for (int a = 1; a <= attempts; a++) {
            ct.ThrowIfCancellationRequested();
            var (x, y, found) = await FindStarAsync(cam, ct, searchRegion);
            if (found) {
                if (a > 1) _logger.LogInformation("Calibration capture recovered on attempt {A}/{N}", a, attempts);
                return (x, y, true);
            }
            if (a < attempts) {
                int region = searchRegion ?? SearchRegion;
                var reason = CalibrationRetryReason(_lastFindStatus, _lastFindSnr, _lastFindHfd, region);
                _logger.LogWarning("Calibration capture attempt {A}/{N}: {Reason} (search +/-{Region} px around {X:F0},{Y:F0}); retrying",
                    a, attempts, reason, region, _lockX, _lockY);
                _calProgress = $"{reason}, retrying ({a}/{attempts})...";
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { }
            }
        }
        return (_lockX, _lockY, false);
    }

    /// <summary>Why a calibration capture did not yield a usable star. A null
    /// status means no frame arrived (capture budget elapsed, dropped BLOB or a
    /// capture error); any other status is the detector's verdict on a frame
    /// that DID arrive, which is a star/window problem, not a camera one.</summary>
    internal static string CalibrationRetryReason(GuideStarStatus? status, double snr, double hfd, int searchRegion) {
        return status switch {
            null => "No frame from the guide camera",
            GuideStarStatus.LowMass or GuideStarStatus.LowSnr =>
                $"Star too faint in the search window (SNR {snr:F1})",
            GuideStarStatus.HighHfd => $"Star too bloated (HFD {hfd:F1} px), out of focus or trailing",
            GuideStarStatus.LowHfd => $"Only a hot pixel found (HFD {hfd:F1} px)",
            GuideStarStatus.Error => $"Search window of {searchRegion} px left the frame",
            _ => $"Star not usable ({status})",
        };
    }

    /// <summary>How wide to search for the guide star, given how many consecutive
    /// frames have already lost it.
    ///
    /// While the star is missing the mount keeps tracking with NO corrections, so
    /// the star drifts — periodic error plus polar-alignment drift. On a typical
    /// guide scale (2-5"/px) a few minutes of cloud is easily 20-40 px. The fixed
    /// 15 px window meant that once the star drifted out of it, it was never found
    /// again even after the sky cleared and it sat there blazing 30 px away: the
    /// loop stayed in LostLock all night and only a manual stop/loop/start (which
    /// re-detects on the full frame) brought guiding back.
    ///
    /// Widen one base-width every 2 lost frames, capped. The cap is deliberate and
    /// NOT generous: GuideStar.Find returns the BRIGHTEST peak in the window, so an
    /// over-wide search will happily lock a neighbouring star, and the resulting
    /// jump in dx/dy would be applied as a correction — walking the target out of
    /// frame. Beyond the cap, re-acquisition (TryReacquireAsync) takes over, which
    /// picks by PROXIMITY instead and can afford to look further.</summary>
    internal static int RecoverySearchRegionFor(int starLostCount, int baseRegion, int maxRegion) {
        if (starLostCount <= 1) return baseRegion;
        var widened = baseRegion * (1 + starLostCount / 2);
        return Math.Min(widened, maxRegion);
    }

    /// <summary>Pick the star to re-lock onto after the star was lost: the one
    /// NEAREST the old lock, within <paramref name="maxRadius"/>, ignoring
    /// saturated stars and those too close to the frame edge.
    ///
    /// Nearest, deliberately — not brightest, which is what AutoSelectStarAsync
    /// uses when starting fresh. After a cloud-out the original star is the one
    /// that drifted a little; the brightest star in a 150 px radius may be a
    /// different star entirely, and re-locking onto it would silently re-frame the
    /// target mid-session. Nearest keeps the lock as close to the original as the
    /// sky allows, so the pointing the user set up survives.</summary>
    internal static (double X, double Y)? PickReacquireStar(
            IReadOnlyList<NINA.Image.ImageAnalysis.DetectedStar> stars,
            double lockX, double lockY, double maxRadius,
            int width, int height, int margin, double satGuard) {
        (double X, double Y)? best = null;
        double bestDist = double.MaxValue;
        foreach (var s in stars) {
            if (s.X < margin || s.Y < margin || s.X > width - margin || s.Y > height - margin) continue;
            if (IsSaturated(s, satGuard)) continue;
            var dx = s.X - lockX;
            var dy = s.Y - lockY;
            var dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist > maxRadius) continue;
            if (dist < bestDist) { bestDist = dist; best = (s.X, s.Y); }
        }
        return best;
    }

    /// <summary>Last-resort recovery: detect on the full frame and re-lock onto the
    /// star nearest the old lock. This is the automatic version of the stop → loop
    /// → start dance the user had to do by hand after every cloud.
    ///
    /// Re-locking MOVES the lock point, so the correction that follows won't drag
    /// the star back to where it was — the small residual drift is kept instead of
    /// fought. That's the right trade: a few px of pointing shift costs one frame's
    /// worth of alignment (the stacker handles it), whereas the alternative on the
    /// table was guiding staying dead for the rest of the night.</summary>
    /// <summary>Time for a full-frame re-acquisition? After enough lost
    /// frames, and again every <see cref="ReacquireRetryMs"/> while the star
    /// stays lost.</summary>
    internal static bool ShouldReacquire(int lostFrames, long msSinceLastAttempt)
        => lostFrames >= ReacquireAfterLostFrames && msSinceLastAttempt >= ReacquireRetryMs;

    private async Task MaybeReacquireAsync(ICamera cam, CancellationToken ct) {
        long now = NowMs();
        if (!ShouldReacquire(_starLostCount, now - _lastReacquireMs)) return;
        _lastReacquireMs = now;
        await TryReacquireAsync(cam, ct);
    }

    /// <summary>A frame found something but a gate dropped it. While the star
    /// is lost that is still a lost frame.</summary>
    private async Task NoteRejectedWhileLostAsync(ICamera cam, CancellationToken ct) {
        if (_starLostCount == 0) return;
        _starLostCount++;
        await MaybeReacquireAsync(cam, ct);
    }

    private async Task TryReacquireAsync(ICamera cam, CancellationToken ct) {
        try {
            _logger.LogInformation(
                "Native guide: star lost for {N} frames; re-acquiring on the full frame", _starLostCount);
            RaiseAlert("Guide star lost — re-acquiring…");
            try { await cam.SetSubframeAsync(0, 0, 0, 0, ct); } catch { }
            var img = await CaptureFullAsync(cam, ct);
            if (img == null) return;
            int w = img.Properties.Width, h = img.Properties.Height;
            var stars = GuideStarDetector().Detect(img.Data, w, h);
            double satGuard = SaturationLevelFor(img);
            var pick = PickReacquireStar(stars, _lockX, _lockY, ReacquireRadiusPx,
                                         w, h, StarEdgeMargin(), satGuard);
            if (pick == null) {
                _logger.LogInformation(
                    "Native guide: re-acquire found no star within {R}px of the lock; still clouded?",
                    ReacquireRadiusPx);
                return;
            }
            var moved = Math.Sqrt(Math.Pow(pick.Value.X - _lockX, 2) + Math.Pow(pick.Value.Y - _lockY, 2));
            _lockX = pick.Value.X;
            _lockY = pick.Value.Y;
            _haveLock = true;
            _starLostCount = 0;
            ResetFrameChecks();
            if (AppState == "LostLock") SetAppState("Guiding");
            // The multi-star tracker's secondaries are relative to the old lock;
            // reseed them or it would keep voting for a field that moved.
            await BuildMultiStarAsync(ct);
            _logger.LogInformation(
                "Native guide: re-acquired at ({X:F1},{Y:F1}), {D:F1}px from the old lock",
                _lockX, _lockY, moved);
            RaiseAlert($"Guide star re-acquired ({moved:F0}px away); guiding resumed.", "info");
        } catch (OperationCanceledException) {
            throw;
        } catch (Exception ex) {
            // Recovery is best-effort: a failure here must leave the loop running
            // so the widened search keeps trying on later frames.
            _logger.LogWarning(ex, "Native guide: re-acquire attempt failed");
        }
    }

    /// <summary>A slew under a running guiding session is not a lost star, it is
    /// a new field. Corrections stop while the mount moves (pulsing at a moving
    /// mount is worse than doing nothing), and when it stops we settle, pick a
    /// star on the fresh field and start a NEW guiding session: chart cleared,
    /// RMS and peaks zeroed, the algorithms' history dropped.
    ///
    /// Before this the loop just started losing the star, sat in LostLock, and
    /// eventually re-locked on whatever happened to be near the old lock
    /// position, carrying the previous target's RMS into the new one, while the
    /// badge kept reading as if nothing had happened (field report 2026-09-05).
    ///
    /// Dithering does not trip this: a dither is a pulse guide, and IsSlewing
    /// reports slews only. Returns true when the caller must skip this frame.</summary>
    private async Task<bool> HandleMountSlewAsync(ICamera cam, ITelescope? mount, CancellationToken ct) {
        if (mount == null || !mount.IsConnected) return false;

        if (mount.IsSlewing) {
            if (!_slewSeen) {
                _slewSeen = true;
                SetAppState("Slewing");
                RaiseAlert("Mount is slewing; guiding paused until it stops.", "info");
                _logger.LogInformation("Native guide: mount slew detected, corrections paused");
            }
            // Keep the view alive so the operator still sees the guide camera.
            var moving = await CaptureFullAsync(cam, ct, "Exposing");
            if (moving != null) {
                _lastFrame = moving; _lastFrameOriginX = 0; _lastFrameOriginY = 0;
                BuildView(double.NaN, double.NaN, 0, false);
            }
            return true;
        }

        if (!_slewSeen) return false;
        _slewSeen = false;

        _logger.LogInformation("Native guide: slew finished, settling {Ms} ms before re-acquiring", SlewSettleMs);
        try { await Task.Delay(SlewSettleMs, ct); } catch (OperationCanceledException) { return true; }

        // A new session: nothing measured on the old field may leak into it.
        ClearStepHistory();
        _raAlgo.Reset();
        _decAlgo.Reset();
        _backlashComp.Reset();
        _starLostCount = 0;
        _haveLock = false;
        _multiStar.Clear();

        await AutoSelectStarAsync(ct);
        if (!_haveLock) {
            SetAppState("LostLock");
            RaiseAlert("Slew finished but no guide star was found; still searching.");
            return true;
        }
        await BuildMultiStarAsync(ct);
        SetAppState("Guiding");
        RaiseAlert("Slew finished; guiding restarted on a new star.", "info");
        _logger.LogInformation("Native guide: guiding restarted at ({X:F1},{Y:F1}) after the slew", _lockX, _lockY);
        return true;
    }

    private async Task<(double x, double y, bool found, double snr, double hfd)>
            FindStarDetailedAsync(ICamera cam, CancellationToken ct, int? searchRegion = null) {
        // Always capture the full frame: GuideStar.Find already searches only a
        // small window around the lock, so a hardware ROI buys little and has two
        // downsides we hit in practice -- the GUIDE view then showed a tiny
        // cropped, dark thumbnail, and SetSubframe mutates the (possibly shared)
        // INDI device's frame state, which leaked into the imaging camera.
        try { await cam.SetSubframeAsync(0, 0, 0, 0, ct); } catch { }
        var img = await CaptureFullAsync(cam, ct);
        if (img == null) { _lastFindStatus = null; _lastFindSnr = 0; _lastFindHfd = 0; _lastFindMass = 0; return (_lockX, _lockY, false, 0, 0); }
        _lastFrame = img; _lastFrameOriginX = 0; _lastFrameOriginY = 0;

        int w = img.Properties.Width, h = img.Properties.Height;
        int sr = searchRegion ?? SearchRegion;
        var result = GuideStar.Find(img.Data, w, h, _lockX, _lockY, sr);
        _lastFindStatus = result.Status; _lastFindSnr = result.Snr; _lastFindHfd = result.Hfd;
        _lastFindMass = result.Mass;
        if (!result.Found) {
            return (_lockX, _lockY, false, result.Snr, result.Hfd);
        }
        return (result.X, result.Y, true, result.Snr, result.Hfd);
    }

    /// <summary>Ask the performance monitor whether this session has gone bad
    /// (stalled, frozen offset, big star reporting noise) and, if so, move to
    /// another star. Never while paused, settling or dithering: those are not
    /// failures, and the clocks restart when they end.</summary>
    private async Task CheckPerformanceAsync(ICamera cam, CancellationToken ct) {
        if (Rig?.NativeGuideAutoReselect == false) return;
        long now = NowMs();
        if (_paused || IsSettling || IsDithering || _stopping) { _perf.Rearm(now); return; }
        if (AppState != "Guiding" && AppState != "LostLock") return;

        var d = _perf.Evaluate(now, Math.Max(50, Rig?.NativeGuideExposureMs ?? 1000));
        if (d.Verdict == GuidePerformanceMonitor.Verdict.None) return;

        if (!_perf.TryConsumeReselect(now)) {
            if (_perf.ShouldAlertLimit(now)) {
                _logger.LogWarning("Native guide monitor: {Msg} Automatic re-selection is rate limited.", d.Message);
                RaiseAlert(d.Message + " Automatic star re-selection is paused after several attempts; "
                           + "pick a star by hand if this continues.");
            }
            _perf.Rearm(now);
            return;
        }
        _logger.LogWarning("Native guide monitor: {Msg} Selecting another star.", d.Message);
        RaiseAlert(d.Message + " Selecting another star.");
        await ReselectStarAsync(cam, ct);
    }

    /// <summary>Move the session to another star: full-frame detection, the
    /// same choice rule as auto-select (no saturated, no oversized stars), and
    /// the current star's neighbourhood excluded so it is a different one.
    /// The lock moves to the new star where it sits now, so nothing is
    /// corrected for the change itself.</summary>
    private async Task ReselectStarAsync(ICamera cam, CancellationToken ct) {
        try {
            try { await cam.SetSubframeAsync(0, 0, 0, 0, ct); } catch { }
            var img = await CaptureFullAsync(cam, ct, "Exposing");
            if (img == null) { _perf.Rearm(NowMs()); return; }
            int w = img.Properties.Width, h = img.Properties.Height;
            var stars = GuideStarDetector().Detect(img.Data, w, h);
            bool classic = IsClassicDetection(Rig);
            (double X, double Y, double R)? avoid = _haveLock ? (_lockX, _lockY, SearchRegion * 2.0) : null;
            var pick = PickGuideStar(stars, w, h, StarEdgeMargin(), SaturationLevelFor(img),
                                     allowSat: !classic && AllowSaturatedStars(), classic,
                                     FrameMax(img.Data), avoid);
            if (pick.Star == null) {
                _logger.LogInformation("Native guide monitor: no other usable star in the frame ({N} detected)", stars.Count);
                RaiseAlert("No other usable guide star in the frame; keeping the current one.", "info");
                _perf.Rearm(NowMs());
                return;
            }
            double moved = _haveLock
                ? Math.Sqrt(Math.Pow(pick.Star.X - _lockX, 2) + Math.Pow(pick.Star.Y - _lockY, 2)) : 0;
            _lastFrame = img; _lastFrameOriginX = 0; _lastFrameOriginY = 0;
            _lockX = pick.Star.X;
            _lockY = pick.Star.Y;
            _haveLock = true;
            _starLostCount = 0;
            ResetFrameChecks(pick.StarIsBig);
            if (AppState == "LostLock") SetAppState("Guiding");
            // Secondaries are relative to the old primary.
            await BuildMultiStarAsync(ct);
            BuildView(_lockX, _lockY, 0, true);
            _logger.LogInformation(
                "Native guide monitor: guiding moved to ({X:F1},{Y:F1}), {D:F0}px from the previous star, HFR {Hfr:F1} (field median {Med:F1})",
                _lockX, _lockY, moved, pick.Star.HFR, pick.MedianHfr);
            RaiseAlert($"Guiding moved to another star ({moved:F0} px away).", "info");
        } catch (OperationCanceledException) {
            throw;
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Native guide monitor: re-selection failed");
            _perf.Rearm(NowMs());
        }
    }

    // ----- Internals -----

}
