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

using System.Collections.Concurrent;
using NINA.Image.FileFormat.FITS;
using NINA.Image.Interfaces;
using NINA.Polaris.Services.PlateSolving;

namespace NINA.Polaris.Services;

/// <summary>
/// "Slew &amp; Center" orchestrator. Given a target (RA, Dec), commands
/// the mount to slew, then iteratively plate-solves test exposures
/// and nudges the mount until the actual centre is within the
/// requested tolerance (default 30 arcsec).
///
/// Long-running by nature, slews take seconds, each plate solve
/// takes 3-30s depending on solver. Exposed through a job pattern:
/// <see cref="StartJob"/> returns immediately with a job id; the
/// job's state lives in <c>_jobs</c> and is broadcast to the UI by
/// <c>StatusStreamHandler</c>. <c>AbortJob(id)</c> cancels via the
/// job's CTS.
///
/// Consumed by the SKY tab "Go to" button, the meridian-flip post-flip
/// recentre step, and the LiveStack auto-recenter trigger.
/// </summary>
public class SlewCenterService {
    private readonly EquipmentManager _equip;
    private readonly PlateSolveService _solver;
    private readonly ProfileService _profiles;
    private readonly CameraStreamService _stream;
    private readonly ActiveGuiderProvider? _guiders;
    private readonly ILogger<SlewCenterService> _logger;
    private readonly NINA.Polaris.Services.PlateSolving.PlateSolveProgressService? _progress;
    // Resolved lazily (not a constructor dependency): the guard sits high in the
    // DI graph (SequenceEngine/LiveStacking) and a hard ctor edge from this
    // low-level service would close a cycle. IServiceProvider is not a graph edge.
    private readonly IServiceProvider? _services;
    private MountSafetyGuardService? Guard =>
        _services?.GetService(typeof(MountSafetyGuardService)) as MountSafetyGuardService;

    private readonly ConcurrentDictionary<string, SlewCenterJob> _jobs = new();

    public SlewCenterService(EquipmentManager equip, PlateSolveService solver,
        ProfileService profiles, CameraStreamService stream,
        ILogger<SlewCenterService> logger,
        NINA.Polaris.Services.PlateSolving.PlateSolveProgressService? progress = null,
        ActiveGuiderProvider? guiders = null,
        IServiceProvider? services = null) {
        _equip = equip;
        _solver = solver;
        _profiles = profiles;
        _stream = stream;
        _guiders = guiders;
        _logger = logger;
        _progress = progress;
        _services = services;
    }

    public SlewCenterJob StartJob(double ra, double dec, double toleranceArcsec = 30,
            bool skipInitialSlew = false, bool force = false,
            double? targetRotation = null, double rotationToleranceDeg = 0.5,
            bool solveAndSyncOnly = false) {
        var job = new SlewCenterJob {
            Id = Guid.NewGuid().ToString("N"),
            TargetRa = ra,
            TargetDec = dec,
            ToleranceArcsec = toleranceArcsec,
            SolveAndSyncOnly = solveAndSyncOnly,
            SkipInitialSlew = skipInitialSlew || solveAndSyncOnly,
            Force = force,
            TargetRotation = targetRotation,
            RotationToleranceDeg = rotationToleranceDeg > 0 ? rotationToleranceDeg : 0.5,
            State = SlewCenterState.Pending,
            CreatedAt = DateTime.UtcNow,
            // Recorded before anything moves, so a cancel can put the mount
            // back the way this job found it.
            TrackingWasOn = MountAbort.WasTracking(_equip.Telescope)
        };

        _jobs[job.Id] = job;
        JobRetention.TrimFinished(_jobs, j => j.CreatedAt,
            j => j.State is SlewCenterState.Centered or SlewCenterState.Failed
                         or SlewCenterState.Cancelled);

        job.Cts = new CancellationTokenSource();
        job.Task = Task.Run(() => RunJobAsync(job, job.Cts.Token));

        return job;
    }

    public SlewCenterJob? GetJob(string jobId) {
        return _jobs.TryGetValue(jobId, out var job) ? job : null;
    }

    public async Task CancelJobAsync(string jobId) {
        if (!_jobs.TryGetValue(jobId, out var job)) return;
        job.Cts?.Cancel();
        job.State = SlewCenterState.Cancelled;
        // Also yank the mount itself. Just cancelling the CTS unwinds the C#
        // pipeline but leaves a SlewAsync that is already in flight on the wire
        // running to completion, and the user clicking Cancel almost always
        // means STOP THE SCOPE NOW, not "finish what you started, then stop
        // bothering with the plate solve".
        //
        // The abort is also what takes tracking down on most drivers, so the
        // mount has to be handed back tracking if that is how it was found.
        await MountAbort.AbortAndRestoreTrackingAsync(
            _equip.Telescope, job.TrackingWasOn, _logger);
    }

    private async Task RunJobAsync(SlewCenterJob job, CancellationToken ct) {
        // A rotator adds its own convergence steps (and possibly one to learn
        // its direction), so the budget grows when a sky angle was requested
        // AND something can turn the camera. A hand-turned rotator gets the
        // plain budget: the extra iterations would solve the same framing
        // over and over while the operator has not touched anything yet.
        int maxIterations = job.TargetRotation != null
            && _equip.Rotator is { IsConnected: true } ? 7 : 5;
        // Per-rig knobs so long-FL setups don't saturate Sirius on a
        // hardcoded 5s frame and short-FL setups don't time out
        // waiting for stars at gain 0. Defaults match the previous
        // hardcoded values (5.0s / 100) so existing rigs behave
        // identically until the operator tweaks them in Manage Rigs.
        var rig = _profiles.ActiveEquipmentProfile;
        double solveExposure = rig.SlewCenterExposureSec > 0 ? rig.SlewCenterExposureSec : 5.0;
        int solveGain = rig.SlewCenterGain > 0 ? rig.SlewCenterGain : 100;

        // Live solver console for the SKY tab, same stream the STUDIO/
        // PREVIEW solves use (one solve at a time). Link the run to this job's
        // token: without it the snapshot advertised Cancellable=true and
        // POST /api/platesolve/cancel tripped a CTS nobody observed, so the API
        // answered {cancelled:true} while the solve ran on — the exact dishonesty
        // PlateSolveProgressService.Cancel's own doc-comment warns against. All
        // five endpoint sites already pass their token here; this caller didn't.
        _progress?.Begin("SKY (slew & center)", ct);
        try {
            if (_equip.Telescope == null) {
                job.Error = "No telescope connected";
                job.State = SlewCenterState.Failed;
                return;
            }

            if (_equip.Camera == null) {
                job.Error = "No camera connected for plate solving";
                job.State = SlewCenterState.Failed;
                return;
            }

            // Safety gate #4: after a mount-safety trip, don't slew on a
            // possibly-confused pointing model until the mount is re-homed.
            // A confirmed override (Force) still gets through.
            if (!job.Force && Guard is { RequireHomeAfterTrip: true }) {
                job.Error = "Mount safety stop is active — Find Home before slewing "
                    + "(or re-run with confirmation to override).";
                job.State = SlewCenterState.Failed;
                _logger.LogWarning("Slew-and-center blocked: {Reason}", job.Error);
                return;
            }

            // Safety #1: if the mount is already sitting on the target, DON'T
            // re-command a full GoTo — go straight to center-only. A fresh GoTo
            // to a target you're already on is what let the AM3 pick the
            // un-flipped side and swing the long way toward the tripod. Only when
            // the driver reports a usable position and we weren't already told to
            // skip the slew.
            if (!job.SkipInitialSlew) {
                var m = _equip.Telescope;
                double mra = m.RightAscension, mdec = m.Declination;
                if (!double.IsNaN(mra) && !double.IsNaN(mdec) &&
                        mra >= 0 && mra <= 24 && mdec >= -90 && mdec <= 90) {
                    double sepDeg = MountSlewSafety.AngularSeparationDeg(mra, mdec, job.TargetRa, job.TargetDec);
                    if (sepDeg <= MountSlewSafety.AlreadyOnTargetDeg) {
                        job.SkipInitialSlew = true;
                        _logger.LogInformation(
                            "Already on target ({Sep:F2}° away) — center-only, not re-slewing "
                            + "(avoids an un-flip / wrong-way GoTo).", sepDeg);
                    }
                }
            }

            // Adaptive centering goal. A flat 30" tolerance is fine on a
            // wide field but leaves the target visibly off-centre at long
            // focal length / small FOV (the LDN 43 "lands low" report). So
            // when we can derive the image scale (focal length + pixel
            // size), aim for ~12 px of residual pointing error instead --
            // tighter on long FL, naturally looser on short FL where 12 px
            // is already coarse. Never tighter than an 8" floor (below the
            // mount's repeatable pointing + seeing, chasing it just burns
            // iterations) and never looser than the requested tolerance.
            // The requested tolerance still acts as the "good enough"
            // accept threshold on the final iteration (see after the loop),
            // so a mount that can't hit the tight goal converges instead of
            // failing.
            double requestedTol = job.ToleranceArcsec;
            double goalTol = requestedTol;
            {
                double flMm = rig?.FocalLengthMm ?? 0;
                double pixUm = _equip.Camera?.PixelSizeX ?? 0;
                if (flMm > 0 && pixUm > 0) {
                    double scaleArcsecPerPx = pixUm * 206.265 / flMm;
                    double adaptive = scaleArcsecPerPx * 12.0;
                    goalTol = Math.Clamp(Math.Min(requestedTol, adaptive), 8.0, requestedTol);
                    _logger.LogInformation(
                        "Adaptive centering goal {Goal:F1}\" (scale {Scale:F2}\"/px, requested {Req:F0}\")",
                        goalTol, scaleArcsecPerPx, requestedTol);
                }
            }
            // Surface the active goal so the SKY tab status + logs reflect
            // what we're actually converging to.
            job.ToleranceArcsec = goalTol;

            // Don't bail upfront if no plate solver is available, the
            // user explicitly asked to slew, and they value the mount
            // physically moving to the target far more than they value
            // the centering pass. So perform a single Slew step first,
            // then fail with the same diagnostic IF (and only if) we
            // were about to attempt a solve.
            //
            // Surface the same multi-solver diagnostic in the failure
            // path so the user still gets actionable install / API-key
            // guidance, just AFTER the mount has moved.
            string? solverUnavailableError = null;
            if (!_solver.IsAvailable) {
                var lines = _solver.AllSolvers.Select(s =>
                    "  • " + s.DisplayName + ", "
                    + (s.IsAvailable ? "ready"
                       : s is AstrometryNetOnlineSolver
                           ? "needs PlateSolve:AstrometryApiKey in appsettings"
                           : "binary not found"));
                solverUnavailableError =
                    "Slew completed. Centering skipped, no plate solver available:\n"
                    + string.Join("\n", lines)
                    + "\nTip: install a solver or use Slew Only to skip this message.";
            }

            if (solverUnavailableError != null) {
                // Slew once, then short-circuit to Failed with the
                // diagnostic, bypasses the iteration loop entirely
                // because every iteration relies on a working solver.
                job.State = SlewCenterState.Slewing;
                _logger.LogInformation("Slew-only fallback: slewing to RA={Ra:F4} Dec={Dec:F4} (no plate solver)",
                    job.TargetRa, job.TargetDec);
                try {
                    await _equip.Telescope.SlewAsync(job.TargetRa, job.TargetDec, ct);
                    await WaitForSlewComplete(ct);
                } catch (Exception slewEx) {
                    job.Error = "Slew failed: " + slewEx.Message;
                    job.State = SlewCenterState.Failed;
                    return;
                }
                job.Error = solverUnavailableError;
                job.State = SlewCenterState.Failed;
                return;
            }

            // FIELD-1: snapshot + stop the video stream around the
            // solve loop. While CCD_VIDEO_STREAM is on, IndiCamera
            // fans BLOBs to the stream subscribers and bypasses the
            // exposure TCS -- so the awaited CaptureAsync below would
            // never resolve and the solve would hit the 60 s timeout.
            // The SVBONY OSC driver hits this hardest because its
            // streamed sub-frames don't parse as full-sensor FITS
            // either way. Save the operator's settings so we can
            // restart with the same exposure / gain / binning after.
            var streamWasRunning = _stream.IsRunning;
            StreamConfig? savedStream = null;
            if (streamWasRunning) {
                savedStream = new StreamConfig(
                    ExposureSeconds: _stream.ExposureSeconds,
                    Gain: _stream.Gain,
                    BinX: _stream.BinX,
                    BinY: _stream.BinY);
                _logger.LogInformation(
                    "Pausing camera stream (exp={Exp}s gain={Gain}) for plate solve",
                    savedStream.ExposureSeconds, savedStream.Gain);
                try { await _stream.StopAsync(); }
                catch (Exception ex) {
                    _logger.LogWarning(ex, "Failed to stop video stream before solve (continuing)");
                }
            }

            // Pause guiding across the slew: the mount is about to move, so
            // the locked guide star will leave the frame. Stop now; we
            // re-acquire a NEW star and restart guiding only after a
            // successful centre (see the finally block).
            var guider = _guiders?.Active;
            bool guiderWasGuiding = false;
            try {
                if (guider != null && guider.IsConnected && guider.IsGuiding) {
                    guiderWasGuiding = true;
                    _logger.LogInformation("Pausing guiding for slew & center");
                    await guider.StopAsync(ct);
                }
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Failed to stop guiding before slew (continuing)");
            }

            try {

            // Rotator convergence bookkeeping: the sky-angle error after the
            // previous solve, and whether the rotator moved since. When a move
            // made the error worse the rotator turns the other way for this
            // camera, so the sign flips for the rest of the job.
            double? lastRotErr = null;
            bool rotatorMovedLastIter = false;
            bool skipNextSlew = false;

            for (int i = 0; i < maxIterations; i++) {
                ct.ThrowIfCancellationRequested();
                job.Iteration = i + 1;

                // Step 1: Slew. "Center only" skips the initial slew
                // on the first iteration: the scope is assumed to be
                // already pointing at (roughly) the field, so we go
                // straight to capture + solve + sync and let the
                // convergence loop nudge it in. Later iterations still
                // slew to apply the corrected coordinates, except when the
                // only thing left to fix was the rotation.
                if (i == 0 && job.SkipInitialSlew) {
                    _logger.LogInformation(
                        "Center-only: skipping initial slew, refining current pointing");
                } else if (skipNextSlew) {
                    skipNextSlew = false;
                    _logger.LogInformation("Pointing already within tolerance; re-solving after the rotator move");
                } else {
                    job.State = SlewCenterState.Slewing;
                    _logger.LogInformation("Slew-and-center iteration {I}: slewing to RA={Ra:F4} Dec={Dec:F4}",
                        i + 1, job.TargetRa, job.TargetDec);

                    await _equip.Telescope.SlewAsync(job.TargetRa, job.TargetDec, ct);
                    await WaitForSlewComplete(ct);
                }

                ct.ThrowIfCancellationRequested();

                // Step 2: Capture short exposure for plate solving.
                // Pass gain via CaptureOptions so vendor cameras (Canon,
                // Nikon, ASCOM) that don't honour a bare CaptureAsync
                // gain still get the right ISO/gain for the solve.
                job.State = SlewCenterState.Capturing;
                _logger.LogInformation(
                    "Capturing {Exp}s solve frame at gain {Gain}", solveExposure, solveGain);

                // Force full resolution (bin 1x1) for the solve frame regardless
                // of the current preview/live binning. A binned solve (e.g. the
                // camera left at bin3 by a preview => 1280x720 on a 4K sensor)
                // loses stars and the scale ASTAP/astrometry rely on, which made
                // SKY slew-and-solve fail intermittently. All camera backends
                // honour CaptureOptions.BinX/Y per-capture, so the next preview/
                // live capture restores the user's binning on its own.
                // Re-read the camera here rather than trusting the check at the
                // top of the job: a disconnect between the slew and the solve
                // frame is exactly the case this has to survive.
                var camera = _equip.Camera
                    ?? throw new InvalidOperationException("Camera disconnected before the solve frame");
                var imageData = await CameraCaptureGate.RunAsync(() => camera.CaptureAsync(
                    solveExposure,
                    new NINA.Image.Interfaces.CaptureOptions(Gain: solveGain, Offset: RigCaptureDefaults.Offset(_profiles),
                        BinX: 1, BinY: 1, ImageType: "SOLVE"),
                    ct), ct);

                var tempFits = Path.Combine(Path.GetTempPath(),
                    $"nina_solve_{job.Id}_{i}.fits");

                FITSWriter.Write(imageData, tempFits);

                ct.ThrowIfCancellationRequested();

                // Step 3: Plate solve
                job.State = SlewCenterState.Solving;
                _logger.LogInformation("Plate solving...");
                _progress?.Append($"-- iteration {i + 1}/{maxIterations}: plate solving --");

                // Position hint: prefer the mount's ACTUAL current pointing over
                // the slew target. They coincide right after a normal first slew,
                // but in center-only / post-flip / KeepCentered cases the mount can
                // be pointing well off the desired target coordinates, so hinting
                // ASTAP with the target would steer it to the wrong field. Fall back
                // to the target when the mount doesn't report a usable RA/Dec.
                double hintRa = job.TargetRa, hintDec = job.TargetDec;
                var scope = _equip.Telescope;
                if (scope != null && scope.IsConnected) {
                    var mra = scope.RightAscension;
                    var mdec = scope.Declination;
                    if (!double.IsNaN(mra) && !double.IsNaN(mdec) &&
                            mra >= 0 && mra <= 24 && mdec >= -90 && mdec <= 90) {
                        hintRa = mra;
                        hintDec = mdec;
                    }
                }

                // FOV hint: ASTAP without a scale hint has to search its whole
                // range, which is the main cause of slow/failed solves. ASTAP's
                // -fov is the field *height* (vertical), so derive it from the
                // image HEIGHT + Y pixel size — using the width here over-states
                // the FOV on any non-square sensor and makes the hinted solve
                // fail at the wrong image scale (N.I.N.A. desktop passes FoVH too).
                double fovDeg = 0;
                double scaleArcsec = 0;
                double fl = _profiles.ActiveEquipmentProfile?.FocalLengthMm ?? 0;
                double pixSize = _equip.Camera?.PixelSizeY ?? 0;
                if (pixSize <= 0) pixSize = _equip.Camera?.PixelSizeX ?? 0;
                int imgHeight = imageData.Properties.Height;

                // Same trap as the FILES solve: a reduced frame keeps the
                // sensor's native pixel pitch in its metadata, so pairing that
                // pitch with the reduced height puts both hints out by the
                // reduction factor. This path captures at bin 1 so it should
                // see a full frame, but "should" is what the 1:2 live-stack
                // failure was made of - scale it here too and the hint is right
                // whatever the frame turns out to be.
                long sensorHeight = _equip.Camera?.MaxY ?? 0;
                if (sensorHeight > imgHeight && imgHeight > 0) {
                    double factor = (double)sensorHeight / imgHeight;
                    double nearest = Math.Round(factor);
                    if (nearest >= 2 && Math.Abs(factor - nearest) < 0.02) {
                        pixSize *= nearest;
                        _logger.LogInformation(
                            "Solve hints: {H}px frame from a {S}px sensor, effective pixel {Pix:F2}um (native x{N})",
                            imgHeight, sensorHeight, pixSize, nearest);
                    }
                }

                if (fl > 0 && pixSize > 0) {
                    // Pixel scale is dimension-independent and the tightest,
                    // most reliable hint: ASTAP uses -fov (height) below, but
                    // Astrometry.net / PlateSolve3 prefer arcsec/pixel, which
                    // avoids the width-vs-height ambiguity and stops solve-field
                    // from loading index files across every scale.
                    scaleArcsec = 206.2648 * pixSize / fl;
                    if (imgHeight > 0) {
                        double sensorMm = pixSize * imgHeight / 1000.0;
                        fovDeg = 2.0 * Math.Atan(sensorMm / (2.0 * fl)) * (180.0 / Math.PI);
                    }
                }

                _logger.LogInformation(
                    "Solve hints: RA={Ra:F4}h Dec={Dec:F4}° fov={Fov:F2}° scale={Scale:F2}\"/px radius=10°",
                    hintRa, hintDec, fovDeg, scaleArcsec);

                // Observe the progress run's token, not the raw job token: it is
                // linked to `ct` (see Begin above), so a CancelJob still aborts the
                // solve, AND the shared solver-console Cancel now works too. Either
                // way SolveAsync throws OperationCanceled, which the catch at the
                // bottom already turns into SlewCenterState.Cancelled. Falls back
                // to ct when there is no progress service (tests / null-object).
                var solveResult = await _solver.SolveAsync(tempFits, new PlateSolveOptions {
                    CaptureContext = CaptureWcsContext.Create(_equip, _profiles, imageData),
                    HintRa = hintRa,
                    HintDec = hintDec,
                    FovDeg = fovDeg,
                    ScaleArcsecPerPixel = scaleArcsec,
                    SearchRadiusDeg = 10
                }, _progress?.Token ?? ct, _progress != null ? _progress.Append : null);

                try { File.Delete(tempFits); } catch { }

                if (!solveResult.Success) {
                    _logger.LogWarning("Plate solve failed on iteration {I}: {Error}",
                        i + 1, solveResult.Error);
                    job.Error = "Solve failed: " + solveResult.Error;

                    // SOLVEXP: a solve that found too few stars is not a solver
                    // problem, it is an exposure problem, and the operator has
                    // no way to know that from here. The field case (2026-07-31,
                    // SV503 + ASI585MC, a 0.50 degree field): Slew and Center
                    // captured at the rig's 5 s while the PREVIEW tab solved a
                    // 60 s LIVE sub of the SAME sky and succeeded. Same solver,
                    // same field, twelve times the signal.
                    //
                    // So: before spending another iteration on an identical
                    // frame, double the exposure. Doubling is the right step
                    // because star COUNT grows roughly with the limiting
                    // magnitude, not linearly with time, so 5 -> 10 -> 20 s
                    // walks a long way in three tries.
                    if (LooksStarStarved(solveResult.Error) && solveExposure < MaxSolveExposureSec) {
                        double next = Math.Min(MaxSolveExposureSec, solveExposure * 2);
                        _logger.LogInformation(
                            "Solve found too few stars at {Old}s; retrying at {New}s",
                            solveExposure, next);
                        _progress?.Append(
                            $"-- too few stars at {solveExposure:0.#}s, retrying at {next:0.#}s --");
                        solveExposure = next;
                        job.Error = null;   // not a failure yet, an adjustment
                    }

                    if (i == maxIterations - 1) {
                        job.State = SlewCenterState.Failed;
                        return;
                    }
                    continue;
                }

                // Step 4: Calculate error
                var errorArcsec = AngularSeparationArcsec(
                    job.TargetRa, job.TargetDec,
                    solveResult.RaHours, solveResult.DecDeg);

                job.LastSolve = solveResult;
                job.LastSolveWidth = imageData.Properties.Width;
                job.LastSolveHeight = imageData.Properties.Height;
                job.ActualRa = solveResult.RaHours;
                job.ActualDec = solveResult.DecDeg;
                job.ErrorArcsec = errorArcsec;
                job.Rotation = solveResult.RotationDeg;
                job.Scale = solveResult.ScaleArcsecPerPixel;

                _logger.LogInformation(
                    "Solve result: RA={Ra:F4}h Dec={Dec:F4}°, error={Err:F1}\" (tolerance={Tol:F0}\")",
                    solveResult.RaHours, solveResult.DecDeg, errorArcsec, job.ToleranceArcsec);

                // Auto-update the active rig's focal length from the solve.
                // Only runs once per job (on the first successful solve we have
                // a reliable scale) and skipped if the camera doesn't report a
                // pixel size or the derived value is wildly different (>50%
                // off, likely a misidentification of the field).
                if (job.DerivedFocalLengthMm == null) {
                    TryUpdateFocalLengthFromSolve(solveResult.ScaleArcsecPerPixel, job);
                }

                // Rotation. The error is taken modulo 180 because a
                // rectangular sensor frames the same field either way up.
                //
                // Measured whenever a framing angle was asked for, whether or
                // not a rotator can act on it: with a manual rotator the
                // operator is the loop, so the number and the direction to
                // turn are the only useful output we can give them.
                double? rotErr = null;
                var rotator = _equip.Rotator;
                bool hasRotator = rotator is { IsConnected: true };
                if (job.TargetRotation is double wantPa) {
                    rotErr = RotationErrorDeg(wantPa, solveResult.RotationDeg);
                    job.RotationErrorDeg = rotErr;
                    if (hasRotator) {
                        if (rotatorMovedLastIter && lastRotErr is double prev
                                && Math.Abs(rotErr.Value) > Math.Abs(prev) * 0.9) {
                            _rotatorSkySign = -_rotatorSkySign;
                            _logger.LogInformation(
                                "Rotator move did not reduce the sky-angle error ({Prev:F1} -> {Now:F1}); "
                                + "reversing the direction for this camera", prev, rotErr.Value);
                        }
                        lastRotErr = rotErr;
                        rotatorMovedLastIter = false;
                    } else {
                        // Hand-turn instruction, carried on the job so the
                        // status the UI polls can say which way to turn
                        // without a second solve.
                        var advice = ManualRotatorAdvice.Compute(
                            wantPa, solveResult.RotationDeg,
                            solveResult.CD11, solveResult.CD12,
                            solveResult.CD21, solveResult.CD22,
                            reverse: ManualRotatorReverseForActiveRig(),
                            toleranceDeg: job.RotationToleranceDeg);
                        job.ManualRotationTurnDeg = advice.TurnDeg;
                        job.ManualRotationDirection = advice.Direction;
                        job.ManualRotationMirrored = advice.Mirrored;
                        _logger.LogInformation(
                            "No rotator connected: framing is {Err:F1}° off, turn the camera {Turn:F1}° {Dir}",
                            rotErr.Value, advice.TurnDeg, advice.Direction);
                    }
                    _logger.LogInformation("Sky angle {Pa:F1}°, wanted {Want:F1}°, error {Err:F1}° (tolerance {Tol:F1}°)",
                        solveResult.RotationDeg, wantPa, rotErr.Value, job.RotationToleranceDeg);
                }

                // Solve-and-sync only (the meridian flip, before it slews):
                // make the mount agree with the sky where it points, and stop
                // there. Centering on the hint would move the telescope to
                // wherever the mount's own coordinates said it was.
                if (job.SolveAndSyncOnly) {
                    job.State = SlewCenterState.Syncing;
                    _logger.LogInformation("Syncing mount at RA={Ra:F4} Dec={Dec:F4}",
                        solveResult.RaHours, solveResult.DecDeg);
                    await _equip.Telescope.SyncAsync(solveResult.RaHours, solveResult.DecDeg, ct);
                    await Task.Delay(800, ct);
                    job.Synced = true;
                    job.State = SlewCenterState.Centered;
                    return;
                }

                // Step 5: Check convergence. Rotation only gates the loop when
                // something here can act on it: a hand-turned rotator would
                // otherwise fail every job whose framing angle the operator
                // has not caught up with yet.
                bool posOk = errorArcsec <= job.ToleranceArcsec;
                bool rotOk = !hasRotator || rotErr == null
                    || Math.Abs(rotErr.Value) <= job.RotationToleranceDeg;
                if (posOk && rotOk) {
                    job.State = SlewCenterState.Centered;
                    _logger.LogInformation("Centered! Error {Err:F1}\" within tolerance {Tol:F0}\"",
                        errorArcsec, job.ToleranceArcsec);
                    return;
                }

                if (!rotOk && hasRotator) {
                    job.State = SlewCenterState.Rotating;
                    await MoveRotatorBySkyDeltaAsync(rotator, rotErr!.Value, job, ct);
                    rotatorMovedLastIter = true;
                }

                if (posOk) { skipNextSlew = true; continue; }

                // Step 6: Sync mount and prepare for next iteration
                job.State = SlewCenterState.Syncing;
                _logger.LogInformation("Syncing mount at RA={Ra:F4} Dec={Dec:F4}",
                    solveResult.RaHours, solveResult.DecDeg);

                await _equip.Telescope.SyncAsync(solveResult.RaHours, solveResult.DecDeg, ct);
                job.Synced = true;

                // FIELD4-1: post-sync settle. The driver-level SyncAsync
                // returns when the EQUATORIAL_EOD write is ack'd, but
                // the mount's internal coordinate system needs a beat
                // (typically 200-500 ms) to adopt the new zero. Without
                // this delay the next iteration's slew computes its
                // motion vector from STALE mount RA/Dec, producing
                // backwards / perpendicular nudges close to convergence
                // (the "erratic near target" symptom) and stretching
                // the loop into a final iteration that bumps into the
                // camera CaptureAsync timeout. 800 ms covers every
                // mainstream mount we've tested with margin.
                await Task.Delay(800, ct);
            }

            // Didn't reach the (possibly tightened) goal within the
            // iteration budget. Accept anyway if we're inside the
            // originally requested tolerance -- the adaptive goal is an
            // aspiration, the requested tolerance is the contract, and a
            // mount that lands at e.g. 18" against an 11" goal but a 30"
            // request is centred for the user's purposes. Only fail when
            // we're outside even the requested tolerance.
            // As in the loop: a framing angle nobody here can act on is a
            // measurement to report, not a reason to call the job failed.
            bool rotWithin = _equip.Rotator is not { IsConnected: true }
                || job.RotationErrorDeg == null
                || Math.Abs(job.RotationErrorDeg.Value) <= job.RotationToleranceDeg;
            if (job.ErrorArcsec > 0 && job.ErrorArcsec <= requestedTol && rotWithin) {
                job.State = SlewCenterState.Centered;
                _logger.LogInformation(
                    "Accepted at {Err:F1}\" (within requested {Req:F0}\", goal was {Goal:F1}\")",
                    job.ErrorArcsec, requestedTol, goalTol);
                return;
            }

            job.State = SlewCenterState.Failed;
            job.Error = rotWithin
                ? $"Did not converge after {maxIterations} iterations (last error: {job.ErrorArcsec:F1}\")"
                : $"Rotation did not converge after {maxIterations} iterations (last error: {job.RotationErrorDeg:F1}°)";

            } finally {
                // FIELD-1: restart the stream with the operator's saved
                // settings so the PREVIEW / VIDEO canvas resumes after
                // the solve (success, fail, or convergence). Wrapped in
                // try/catch so a stream-restart failure doesn't mask a
                // legitimate solve result the caller is waiting on.
                if (savedStream != null) {
                    try {
                        _stream.Start(savedStream);
                        _logger.LogInformation("Resumed camera stream after plate solve");
                    } catch (Exception ex) {
                        _logger.LogWarning(ex,
                            "Failed to resume video stream after solve (operator can restart manually)");
                    }
                }

                // Resume guiding only on a successful centre. The old guide
                // star is out of frame after the slew, so re-acquire a new
                // one (AutoSelectStar) before restarting. On failure/cancel
                // we leave guiding off rather than guide on the wrong field.
                if (guider != null && guiderWasGuiding && job.State == SlewCenterState.Centered) {
                    try {
                        _logger.LogInformation("Resuming guiding: re-selecting guide star");
                        await guider.AutoSelectStarAsync(ct);
                        await guider.StartGuidingAsync(ct: ct);
                    } catch (Exception ex) {
                        _logger.LogWarning(ex,
                            "Failed to resume guiding after slew & center (re-select + start guiding manually)");
                    }
                }
            }

        } catch (OperationCanceledException) {
            job.State = SlewCenterState.Cancelled;
            _logger.LogInformation("Slew-and-center cancelled");
        } catch (Exception ex) {
            job.State = SlewCenterState.Failed;
            job.Error = ex.Message;
            _logger.LogError(ex, "Slew-and-center failed");
        } finally {
            _progress?.End();
        }
    }

    private async Task WaitForSlewComplete(CancellationToken ct) {
        if (_equip.Telescope == null) return;
        for (int i = 0; i < 300; i++) {
            ct.ThrowIfCancellationRequested();
            if (!_equip.Telescope.IsSlewing) return;
            await Task.Delay(1000, ct);
        }
        _logger.LogWarning("Slew did not complete within 5 minutes");
    }

    /// <summary>
    /// Compute focal length from the plate-solve scale + camera pixel size and
    /// push it into the active rig. Skipped silently when:
    /// - no camera connected / camera doesn't report pixel size
    /// - scale is non-positive
    /// - derived value is &gt;50% off from the current rig value (likely a
    ///   misidentification, don't clobber the user's setting on bad data)
    ///
    /// Formula (standard plate-scale relation):
    ///   scale (arcsec/px) = pixel_size (um) / focal_length (mm) × 206.265
    ///   →  focal_length (mm) = pixel_size (um) × 206.265 / scale (arcsec/px)
    /// </summary>
    private void TryUpdateFocalLengthFromSolve(double scaleArcsecPerPx, SlewCenterJob job) {
        if (scaleArcsecPerPx <= 0) return;
        if (_equip.Camera == null) return;

        var pixelSizeUm = _equip.Camera.PixelSizeX;
        if (pixelSizeUm <= 0 || double.IsNaN(pixelSizeUm)) {
            _logger.LogDebug("Camera does not report PixelSizeX, skipping focal-length auto-update");
            return;
        }

        var derived = pixelSizeUm * 206.265 / scaleArcsecPerPx;
        job.DerivedFocalLengthMm = derived;

        var rig = _profiles.ActiveEquipmentProfile;
        var previous = rig.FocalLengthMm;

        // Sanity check: refuse if more than 50% different
        if (previous > 0) {
            var ratio = derived / previous;
            if (ratio < 0.5 || ratio > 1.5) {
                _logger.LogWarning(
                    "Plate solve suggests focal length {New:F0}mm but rig has {Old:F0}mm " +
                    "(ratio {Ratio:F2}), refusing to auto-update; please verify manually",
                    derived, previous, ratio);
                return;
            }
        }

        if (Math.Abs(derived - previous) < 1.0) {
            _logger.LogDebug("Focal length already accurate ({FL:F0}mm), no update", derived);
            return;
        }

        _profiles.UpdateEquipmentProfile(rig.Id, r => r.FocalLengthMm = derived);
        _logger.LogInformation(
            "Auto-updated active rig '{Rig}' focal length: {Old:F0}mm → {New:F0}mm " +
            "(from solve: {Px:F2}um/px × 206.265 / {Scale:F2}\"/px)",
            rig.Name, previous, derived, pixelSizeUm, scaleArcsecPerPx);
    }


    /// <summary>SOLVEXP: ceiling for the auto-grown solve exposure. Past half a
    /// minute an unguided mount's drift starts trailing the stars, which costs
    /// more detections than the extra photons buy, and the operator is
    /// waiting.</summary>
    private const double MaxSolveExposureSec = 30.0;

    /// <summary>Did the solver fail for want of STARS rather than for want of a
    /// solution? ASTAP says so in words ("Only 0 stars found in image", "not
    /// enough stars"). Matching on the text is unlovely, but it is the only
    /// channel the solvers give us, and being wrong here costs one retry at a
    /// longer exposure, never a wrong answer.</summary>
    private static bool LooksStarStarved(string? error) {
        if (string.IsNullOrWhiteSpace(error)) return false;
        var e = error.ToLowerInvariant();
        return e.Contains("stars found")
            || e.Contains("not enough stars")
            || e.Contains("too few stars")
            || e.Contains("no stars")
            || e.Contains("insufficient stars");
    }

    // Which way the rotator's mechanical angle moves the sky angle: +1 when
    // they increase together, -1 when opposed. Learned from the first move
    // that makes the error worse, kept for the life of the process.
    private static int _rotatorSkySign = 1;
    internal static int RotatorSkySign { get => _rotatorSkySign; set => _rotatorSkySign = value; }

    /// <summary>The active rig's "my manual rotator turns the other way"
    /// override. Per rig because it is a fact about the optical train (how
    /// many reflections, which way the operator faces the camera), not about
    /// the browser asking.</summary>
    private bool ManualRotatorReverseForActiveRig() {
        try { return _profiles.ActiveEquipmentProfile?.ManualRotatorReverse == true; }
        catch { return false; }
    }

    /// <summary>
    /// Signed sky-angle error, target minus solved, folded into (-90, 90]:
    /// a rectangular sensor rotated by 180 degrees frames the same field,
    /// so the shorter of the two ways round is always taken.
    /// </summary>
    internal static double RotationErrorDeg(double targetPa, double solvedPa) {
        double d = (targetPa - solvedPa) % 180.0;
        if (d > 90.0) d -= 180.0;
        else if (d <= -90.0) d += 180.0;
        return d;
    }

    /// <summary>Mechanical angle to command so the sky angle changes by
    /// <paramref name="skyDeltaDeg"/>, wrapped into [0, 360).</summary>
    internal static double NextMechanicalAngle(double currentMech, double skyDeltaDeg, int sign) {
        double m = (currentMech + sign * skyDeltaDeg) % 360.0;
        return m < 0 ? m + 360.0 : m;
    }

    private async Task MoveRotatorBySkyDeltaAsync(IRotator rotator,
            double skyDeltaDeg, SlewCenterJob job, CancellationToken ct) {
        double current = rotator.Position;
        if (double.IsNaN(current))
            throw new InvalidOperationException("The rotator does not report its angle");
        double next = NextMechanicalAngle(current, skyDeltaDeg, _rotatorSkySign);
        _logger.LogInformation("Rotator: {Cur:F1}° -> {Next:F1}° (sky delta {Delta:F1}°, sign {Sign})",
            current, next, skyDeltaDeg, _rotatorSkySign);
        _progress?.Append($"-- rotator {current:0.0}° -> {next:0.0}° --");
        await rotator.MoveToAsync(next, ct);
        job.RotatorMoves++;
        // The driver flips the property to Busy on its own time; give it a
        // beat before trusting a non-Busy state to mean "done".
        await Task.Delay(700, ct);
        for (int i = 0; i < 240; i++) {
            ct.ThrowIfCancellationRequested();
            if (!rotator.IsMoving) break;
            await Task.Delay(500, ct);
        }
        // Settle so the solve frame is not smeared by the last few steps.
        await Task.Delay(500, ct);
    }

    private static double AngularSeparationArcsec(double ra1Hours, double dec1Deg,
        double ra2Hours, double dec2Deg) {
        var ra1Rad = ra1Hours * 15.0 * Math.PI / 180.0;
        var dec1Rad = dec1Deg * Math.PI / 180.0;
        var ra2Rad = ra2Hours * 15.0 * Math.PI / 180.0;
        var dec2Rad = dec2Deg * Math.PI / 180.0;

        var cosSep = Math.Sin(dec1Rad) * Math.Sin(dec2Rad) +
                     Math.Cos(dec1Rad) * Math.Cos(dec2Rad) * Math.Cos(ra1Rad - ra2Rad);

        cosSep = Math.Clamp(cosSep, -1.0, 1.0);
        var sepRad = Math.Acos(cosSep);

        return sepRad * 180.0 / Math.PI * 3600.0;
    }
}

public class SlewCenterJob {
    public string Id { get; set; } = "";
    public double TargetRa { get; set; }
    public double TargetDec { get; set; }
    public double ToleranceArcsec { get; set; }
    /// <summary>Center-only mode: skip the initial slew on the first
    /// iteration (the scope is already on the field; just refine).</summary>
    public bool SkipInitialSlew { get; set; }
    /// <summary>Operator confirmed a flagged slew (large / near-meridian / below
    /// the altitude floor) or overrode the post-safety-stop home requirement.</summary>
    public bool Force { get; set; }
    /// <summary>Whether the mount was tracking when this job started. A cancel
    /// aborts the mount, which stops tracking on most drivers, so the state has
    /// to be remembered before the job touches anything.</summary>
    public bool TrackingWasOn { get; set; }
    /// <summary>Solve where the telescope points, sync the mount there and
    /// finish, without moving it. The target is only a hint for the solver.
    /// <see cref="ActualRa"/> / <see cref="ActualDec"/> hold the solved field.</summary>
    public bool SolveAndSyncOnly { get; set; }
    /// <summary>Set once this job has synced the mount.</summary>
    public bool Synced { get; set; }
    public SlewCenterState State { get; set; }
    public int Iteration { get; set; }
    public double? ActualRa { get; set; }
    public double? ActualDec { get; set; }
    public double? ErrorArcsec { get; set; }
    public double? Rotation { get; set; }
    /// <summary>Sky position angle the camera should end up at. Drives a
    /// connected rotator; with none, it is measured and reported so the
    /// operator can turn a manual one by hand.</summary>
    public double? TargetRotation { get; set; }
    public double RotationToleranceDeg { get; set; } = 0.5;
    /// <summary>Signed sky-angle error after the last solve, folded into (-90, 90].</summary>
    public double? RotationErrorDeg { get; set; }
    /// <summary>Hand-turn instruction, set only when no rotator is connected:
    /// how far to turn the camera, which way (<c>cw</c> / <c>ccw</c> /
    /// <c>none</c>), and whether the field came back mirrored.</summary>
    public double? ManualRotationTurnDeg { get; set; }
    public string? ManualRotationDirection { get; set; }
    public bool ManualRotationMirrored { get; set; }
    public int RotatorMoves { get; set; }
    public double? Scale { get; set; }
    /// <summary>Focal length (mm) derived from the first successful solve in this job, if any.</summary>
    public double? DerivedFocalLengthMm { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>The last successful solve and the size of the frame it came
    /// from. MOSAIC reads the camera orientation (CD matrix) off it.</summary>
    internal PlateSolveResult? LastSolve { get; set; }
    internal int LastSolveWidth { get; set; }
    internal int LastSolveHeight { get; set; }

    internal CancellationTokenSource? Cts { get; set; }
    internal Task? Task { get; set; }
}

public enum SlewCenterState {
    Pending,
    Slewing,
    Capturing,
    Solving,
    Syncing,
    Rotating,
    Centered,
    Failed,
    Cancelled
}
