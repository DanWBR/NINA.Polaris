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

using NINA.Image.ImageData;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Bge;

namespace NINA.Polaris.Endpoints;

public static class LiveStackEndpoints {
    public static void MapLiveStackEndpoints(this WebApplication app) {
        var group = app.MapGroup("/api/livestack");

        // Server-owned LIVE capture loop — the only LIVE loop. The LIVE shutter
        // starts/stops this instead of the browser driving repeated
        // /api/camera/capture calls, so the session keeps capturing even if the
        // client drops or the tab is backgrounded, and client-side WASM stacking
        // is pure compute offload.
        var capGroup = app.MapGroup("/api/livecapture");
        capGroup.MapPost("/start", (LiveCaptureService loop, LiveStartRequest req) => {
            var ok = loop.Start(req?.Exposure ?? 1.0, req?.Gain ?? 0, req?.Binning ?? 1, req?.Iso);
            return ok
                ? Results.Ok(new { status = "started", exposure = loop.ExposureSeconds })
                : Results.BadRequest(new { error = loop.LastError ?? "Could not start (already running?)" });
        });
        capGroup.MapPost("/stop", (LiveCaptureService loop) => {
            loop.Stop();
            return Results.Ok(new { status = "stopped", frames = loop.FrameCount });
        });

        group.MapPost("/start", (LiveStackingService stack) => {
            // Always begins a fresh stack (resets buffer). Use /resume
            // when the operator paused mid-session and wants to keep
            // building on the existing accumulator.
            stack.Start();
            return Results.Ok(new { status = "started" });
        });

        // Re-arm WITHOUT clearing the accumulator. Pair with /stop for
        // a true pause/resume workflow: user clicks Pause (frames keep
        // saving to disk but the running mean freezes), then clicks
        // Resume here to pick up where they left off. Falls through to
        // Start when there's nothing to resume from (frameCount == 0).
        group.MapPost("/resume", (LiveStackingService stack) => {
            stack.Resume();
            return Results.Ok(new { status = "resumed", frameCount = stack.FrameCount });
        });

        group.MapPost("/stop", (LiveStackingService stack) => {
            stack.Stop();
            return Results.Ok(new { status = "stopped", frameCount = stack.FrameCount });
        });

        // Start-with-prep: kicks off the optional one-shot autofocus
        // and/or recenter (gated by LiveStackTriggers.RefocusOnStart /
        // RecenterOnStart) BEFORE arming the stacker. Returns once both
        // prep ops settle. UI calls this when the operator clicks
        // Stack ON and at least one OnStart flag is true; for the
        // common case (no prep) /start is still the cheap path.
        group.MapPost("/start-with-prep", async (
            LiveStackingService stack,
            LiveStackTriggersService triggers,
            ProfileService profiles,
            ILogger<Program> logger) => {

            var cfg = profiles.ActiveEquipmentProfile?.LiveStackTriggers
                      ?? new LiveStackTriggers();
            var didRefocus = false;
            var didRecenter = false;
            string? prepError = null;
            try {
                if (cfg.RefocusOnStart) {
                    logger.LogInformation("Live stack OnStart: triggering autofocus");
                    await triggers.FireRefocusNowAsync();
                    didRefocus = true;
                }
                if (cfg.RecenterOnStart) {
                    logger.LogInformation("Live stack OnStart: triggering recenter");
                    await triggers.FireRecenterNowAsync();
                    didRecenter = true;
                }
            } catch (Exception ex) {
                // Don't block the stack on prep failures — the operator
                // wanted to stack regardless. Report what tripped so
                // the toast can warn but the stack still starts.
                prepError = ex.Message;
                logger.LogWarning(ex, "Live stack OnStart prep raised; stacking will start anyway");
            }
            stack.Start();
            return Results.Ok(new {
                status = "started",
                refocusFired = didRefocus,
                recenterFired = didRecenter,
                prepError
            });
        });

        group.MapPost("/reset", (LiveStackingService stack,
                                 LiveStackTriggersService triggers,
                                 RefocusSuggestionService refocusSuggest) => {
            stack.Reset();
            // Trigger state (last-refocus snapshot, reference RA/Dec, etc.)
            // is meaningless after a stack reset, clear it too so the
            // next first frame re-establishes the reference.
            triggers.ResetTriggerState();
            // REFSUG-1: same applies to the trend-based suggestion.
            // Without this the rolling window would carry samples
            // from a different target / focus state across the reset.
            refocusSuggest.Reset();
            return Results.Ok(new { status = "reset" });
        });

        // Select which imaging camera feeds the live stack (0 = main, 2+ = an
        // extra imager). All enabled cameras keep capturing; this only picks which
        // one the single stack integrates + displays. Switching cameras discards
        // the current stack (different framing / registration reference).
        group.MapPost("/source", (LiveStackingService stack, LiveStackTriggersService triggers,
                                  RefocusSuggestionService refocusSuggest, EquipmentManager equip,
                                  LiveSourceRequest req) => {
            var idx = Math.Max(0, req.Index);
            if (idx != 0) {
                var cam = equip.GetImager(idx);
                if (cam == null || !cam.IsConnected)
                    return Results.BadRequest(new { error = $"No imaging camera connected at slot {idx}" });
            }
            bool changed = idx != stack.SourceIndex;
            stack.SetSource(idx);   // resets the stack when the source changes
            if (changed) {
                triggers.ResetTriggerState();
                refocusSuggest.Reset();
            }
            return Results.Ok(new { sourceIndex = stack.SourceIndex });
        });

        group.MapGet("/status", (LiveStackingService stack) => {
            return Results.Ok(stack.GetStatus());
        });

        // Working-resolution options costed for the CAMERA THAT IS ATTACHED, so
        // the UI can show the number and disable what does not fit instead of
        // offering a setting that takes the host down mid-session.
        group.MapGet("/binning-options", (LiveStackingService stack, ProfileService profiles) => {
            return Results.Ok(new {
                selected = profiles.ActiveEquipmentProfile?.LiveStackBinning ?? 0,  // 0 = auto
                budgetMB = stack.StackBudgetMB,
                options = stack.GetBinningOptions()
            });
        });

        // The STACK, not the last frame of any kind. Serving the latter meant a
        // client pulling this right after a target change repainted the canvas
        // with the previous target's stack.
        group.MapGet("/preview", (ImageRelayService relay, int? quality) => {
            var jpeg = relay.GetStackJpeg(quality ?? 85);
            if (jpeg == null)
                return Results.NotFound(new { error = "No stacked image available" });
            return Results.File(jpeg, "image/jpeg");
        });

        // ----- LSTR-4: triggers settings + manual fires + status -----

        group.MapGet("/triggers/status", (LiveStackTriggersService triggers,
                                          ProfileService profiles) => Results.Ok(new {
            settings = profiles.ActiveEquipmentProfile.LiveStackTriggers,
            state = triggers.CurrentStatus
        }));

        group.MapPut("/triggers/settings", (LiveStackTriggers req,
                                            ProfileService profiles) => {
            var rig = profiles.ActiveEquipmentProfile;
            profiles.UpdateEquipmentProfile(rig.Id, r => r.LiveStackTriggers = req);
            return Results.Ok(new { saved = true });
        });

        group.MapPost("/triggers/refocus-now", async (LiveStackTriggersService triggers) => {
            await triggers.FireRefocusNowAsync();
            return Results.Ok(new { fired = true });
        });

        group.MapPost("/triggers/recenter-now", async (LiveStackTriggersService triggers) => {
            await triggers.FireRecenterNowAsync();
            return Results.Ok(new { fired = true });
        });

        // Partial-stack checkpoints saved this session (frame, elapsed,
        // cumulative SNR, HFR, path) — the persisted quality-timeline dataset.
        // Cadence knobs live on LiveStackTriggers and round-trip through
        // /triggers/settings.
        group.MapGet("/checkpoints", (LiveStackCheckpointService checkpoints) =>
            Results.Ok(checkpoints.Manifest));

        // Sub-exposure advice: the optimal sub length for the current sky using
        // the "swamp the read noise" criterion, from the measured sky background
        // and the sensor's read noise + e-/ADU (Sensor Analysis PTC, else a
        // curated published-curve fallback, else the raw sky measurement only).
        group.MapGet("/exposure-advice", (LiveStackingService stack, EquipmentManager equip,
                                          ProfileService profiles, SensorAnalysisStore sensorStore) => {
            var cam = equip.Camera;
            var rig = profiles.ActiveEquipmentProfile;
            string camName = cam?.DeviceName ?? "";
            int gain = cam?.Gain ?? rig?.DefaultGain ?? 0;
            double offset = rig?.DefaultOffset ?? 0;
            double exposure = stack.AverageExposureSec;
            double bgAdu = stack.LastFrameBackgroundAdu;
            double peakAdu = stack.LastFramePeakAdu;
            double skyRateAdu = exposure > 0 ? Math.Max(0, bgAdu - offset) / exposure : 0;

            // Resolve electron constants: measured PTC first, then fallback table.
            string basis;
            double ePerAdu, readE; double? fullWellE = null;
            var sa = string.IsNullOrEmpty(camName) ? null : sensorStore.LatestForCamera(camName);
            var row = sa != null ? SensorConstants.NearestRow(sa, gain) : null;
            if (row != null && row.ElectronsPerAdu > 0 && row.ReadNoiseE > 0) {
                ePerAdu = row.ElectronsPerAdu; readE = row.ReadNoiseE;
                fullWellE = row.FullWellE > 0 ? row.FullWellE : null;
                basis = "measured";
            } else if (SensorConstants.TryFallback(camName, gain, out var f)) {
                ePerAdu = f.ElectronsPerAdu; readE = f.ReadNoiseE; fullWellE = f.FullWellE;
                basis = "estimated";
            } else {
                // No sensor constants: return the assumption-free sky measurement.
                return Results.Ok(new {
                    basis = "unavailable", available = false, camera = camName, gain,
                    offsetAdu = offset, currentExposureSeconds = exposure,
                    backgroundAdu = bgAdu, peakAdu, skyRateAduPerSec = skyRateAdu,
                    note = "Run Sensor Analysis (SETTINGS) for a sub-exposure recommendation."
                });
            }

            double skyRateE = SubExposureCalculator.SkyRateEPerSec(bgAdu, offset, ePerAdu, exposure);
            double? peakRateE = (exposure > 0 && peakAdu > offset)
                ? Math.Max(0, peakAdu - offset) * ePerAdu / exposure : (double?)null;
            var advice = SubExposureCalculator.Recommend(readE, skyRateE, 0.05, fullWellE, peakRateE);

            return Results.Ok(new {
                basis, available = advice != null, camera = camName, gain,
                offsetAdu = offset, currentExposureSeconds = exposure,
                backgroundAdu = bgAdu, peakAdu, skyRateAduPerSec = skyRateAdu,
                electronsPerAdu = ePerAdu, readNoiseE = readE, fullWellE,
                skyRateEPerSec = skyRateE,
                recommendedSeconds = advice?.RecommendedSeconds,
                optimalSeconds = advice?.OptimalSeconds,
                saturationCapSeconds = advice?.SaturationCapSeconds,
                saturationLimited = advice?.SaturationLimited ?? false
            });
        });

        // Quality report: the SNR/HFR timeline as CSV, one row per integrated
        // frame, plus a checkpoint flag. Downloadable straight from the URL.
        group.MapGet("/quality-report", (LiveStackingService stack, LiveStackCheckpointService checkpoints) => {
            var series = stack.QualityHistory;
            var ckFrames = new HashSet<int>();
            foreach (var c in checkpoints.Manifest) ckFrames.Add(c.Frame);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("frame,elapsed_sec,cumulative_snr,frame_snr,median_hfr,star_count,frame_mean,checkpoint");
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var s in series) {
                sb.Append(s.Frame).Append(',')
                  .Append(s.ElapsedSec.ToString("0.###", ci)).Append(',')
                  .Append(s.CumulativeSnr.ToString("0.###", ci)).Append(',')
                  .Append(s.FrameSnr.ToString("0.###", ci)).Append(',')
                  .Append(s.MedianHfr.ToString("0.###", ci)).Append(',')
                  .Append(s.StarCount).Append(',')
                  .Append(s.FrameMean.ToString("0.###", ci)).Append(',')
                  .Append(ckFrames.Contains(s.Frame) ? "1" : "0").Append('\n');
            }
            return Results.Text(sb.ToString(), "text/csv");
        });

        // ----- LSPP-3: per-frame pre-processing settings + status -----
        //
        // GET returns both the persisted settings (so the UI can
        // hydrate the form on tab open) AND the runtime status
        // (counters of calibrated/fallback frames, names of the
        // masters that were resolved on first frame). The status
        // half is what the WS payload also broadcasts -- exposing it
        // via REST lets a fresh tab catch up without waiting for
        // the next 1Hz tick.
        group.MapGet("/preprocessing/settings", (ProfileService profiles) => {
            var rig = profiles.ActiveEquipmentProfile;
            return Results.Ok(rig?.LiveStackPreProcessing ?? new LiveStackPreProcSettings());
        });

        group.MapPut("/preprocessing/settings",
            (LiveStackPreProcSettings req, ProfileService profiles,
             LiveStackPreProcessor preProc) => {
                var rig = profiles.ActiveEquipmentProfile;
                if (rig == null) return Results.BadRequest(new { error = "no active rig" });
                profiles.UpdateEquipmentProfile(rig.Id, r => r.LiveStackPreProcessing = req);
                // Settings changed -> drop the master cache so the next
                // frame resolves with the new overrides (or the new
                // CalibrationEnabled flag).
                preProc.Reset();
                return Results.Ok(new { saved = true });
            });

        // ----- Background extraction: one 256x256 job for the browser -----
        //
        // The host downsamples the frame to the model window and parks the
        // tensor here; the browser runs the forward pass on its GPU through ORT
        // Web and posts the answer back. Everything frame-sized, the upsample
        // and the correction included, stays on the host, so what crosses the
        // network is 256x256x3 floats each way: about 768 KB, the same for a
        // guide camera and a 61 MP sensor.
        //
        // Raw float32 rather than JSON, which would be three times the size and
        // would have to be parsed per element. All supported hosts and clients
        // are little-endian (x64 and arm64), which is what lets both sides use
        // a plain Float32Array view over the buffer.
        //
        // This is deliberately much smaller than the client-driven stacking
        // that was removed in August: no capability handshake, no watchdog, no
        // mode evaluator. The host owns the stack throughout and never waits
        // for an answer, so a tab that closes mid-job costs one uncorrected
        // sub, counted.
        group.MapGet("/bge/job", (ClientBgeModelProducer client, HttpResponse res) => {
            if (!client.TryTakeJob(out var id, out var tensor, out var tile)) {
                // 204 is also the heartbeat's answer. Asking is what tells the
                // host a browser is there to ask, so an empty poll is useful.
                return Results.NoContent();
            }
            res.Headers["X-Bge-Job-Id"] = id;
            res.Headers["X-Bge-Tile"] = tile.ToString();
            var bytes = new byte[tensor.Length * sizeof(float)];
            Buffer.BlockCopy(tensor, 0, bytes, 0, bytes.Length);
            return Results.Bytes(bytes, "application/octet-stream");
        });

        group.MapPost("/bge/job/{id}", async (string id, ClientBgeModelProducer client,
                                              HttpRequest req) => {
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms);
            var bytes = ms.ToArray();
            if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0) {
                return Results.BadRequest(new { error = "expected raw float32 model output" });
            }
            var output = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, output, 0, bytes.Length);
            // A refusal is not an error worth escalating: it means the job
            // expired while the browser was working, and the host has already
            // moved on. The browser just stops and waits for the next one.
            return client.TryCompleteJob(id, output)
                ? Results.Ok(new { accepted = true })
                : Results.Ok(new { accepted = false, reason = "job is no longer outstanding" });
        });

        // ----- REFSUG-1: dismiss the refocus suggestion -----
        //
        // resetBaseline=true is the "I refocused" path, replaces the
        // baseline with the rolling mean so the next evaluation uses
        // the post-refocus HFR as the new good. false just clears the
        // chip without touching the baseline (rare; user wants to
        // acknowledge but trust the old reference).
        group.MapPost("/refocus-suggestion/dismiss",
            (RefocusSuggestionService suggest, DismissRefocusSuggestionRequest? req) => {
                suggest.Dismiss(resetBaseline: req?.ResetBaseline ?? true);
                return Results.NoContent();
            });

        group.MapGet("/refocus-suggestion/status",
            (RefocusSuggestionService suggest) => Results.Ok(suggest.CurrentStatus));

        // Toggle per-frame disk persistence. Updates both the runtime
        // flag on the service (takes effect on the very next frame)
        // and the active rig's LiveStackSaveFramesToDisk field (so
        // the choice survives Polaris restarts). Per-rig because
        // EAA-only rigs typically stay off, observatory rigs stay on.
        group.MapPut("/save-frames", (SaveFramesRequest req,
                                       LiveStackingService stack,
                                       ProfileService profiles) => {
            stack.SaveFramesToDisk = req.Enabled;
            var rig = profiles.ActiveEquipmentProfile;
            if (rig != null) {
                profiles.UpdateEquipmentProfile(rig.Id,
                    r => r.LiveStackSaveFramesToDisk = req.Enabled);
            }
            return Results.Ok(new { saved = true, enabled = req.Enabled });
        });

        // Toggle colour (OSC debayer → RGB) live stacking. Same dual
        // write as /save-frames: runtime flag (applies on the next
        // reference frame, i.e. after a Reset) + persisted per-rig
        // LiveStackColor field.
        group.MapPut("/color", (ColorStackRequest req,
                                 LiveStackingService stack,
                                 ProfileService profiles) => {
            stack.ColorStacking = req.Enabled;
            var rig = profiles.ActiveEquipmentProfile;
            if (rig != null) {
                profiles.UpdateEquipmentProfile(rig.Id,
                    r => r.LiveStackColor = req.Enabled);
            }
            return Results.Ok(new { saved = true, enabled = req.Enabled });
        });

        // Toggle per-pixel kappa-sigma outlier rejection on the live stack.
        // Same dual write as /color: runtime flag (applies on the next
        // reference frame, i.e. after a Reset) + persisted per-rig fields.
        // Kappa clamps to a sane [1.5, 6] range; default 3.
        group.MapPut("/sigma-rejection", (SigmaRejectionRequest req,
                                          LiveStackingService stack,
                                          ProfileService profiles) => {
            stack.SigmaRejection = req.Enabled;
            double k = req.Kappa is > 0 ? Math.Clamp(req.Kappa.Value, 1.5, 6.0) : 3.0;
            stack.SigmaKappa = k;
            var rig = profiles.ActiveEquipmentProfile;
            if (rig != null) {
                profiles.UpdateEquipmentProfile(rig.Id, r => {
                    r.LiveStackSigmaRejection = req.Enabled;
                    r.LiveStackSigmaKappa = k;
                });
            }
            return Results.Ok(new { saved = true, enabled = req.Enabled, kappa = k });
        });

        // Background matching + frame weighting (see LiveStackFrameNorm).
        // Same dual write as /sigma-rejection: runtime flags for the next
        // reference frame (after a Reset) + persisted per-rig fields.
        group.MapPut("/normalization", (NormalizationRequest req,
                                        LiveStackingService stack,
                                        ProfileService profiles) => {
            if (req.Background is bool bg) stack.BackgroundNormalization = bg;
            if (req.Weighting is bool wt) stack.FrameWeighting = wt;
            var rig = profiles.ActiveEquipmentProfile;
            if (rig != null) {
                profiles.UpdateEquipmentProfile(rig.Id, r => {
                    if (req.Background is bool b2) r.LiveStackNormalizeBackground = b2;
                    if (req.Weighting is bool w2) r.LiveStackWeightFrames = w2;
                });
            }
            return Results.Ok(new {
                saved = true,
                background = stack.BackgroundNormalization,
                weighting = stack.FrameWeighting
            });
        });

        // Per-sub cosmetic correction (fixed hot/cold pixel removal). Per-rig,
        // read live by the stacker each frame, so it takes effect immediately
        // (no Reset needed) and complements sigma rejection.
        group.MapPut("/cosmetic", (CosmeticRequest req, ProfileService profiles) => {
            var rig = profiles.ActiveEquipmentProfile;
            if (rig != null)
                profiles.UpdateEquipmentProfile(rig.Id, r => r.LiveStackCosmetic = req.Enabled);
            return Results.Ok(new { saved = true, enabled = req.Enabled });
        });

        // SNR-3: session-only target SNR override. The active rig's
        // TargetSnr is the persisted default; the LIVE tab can push
        // a different number here for one session without touching
        // the profile. POST { targetSnr: null } clears the override
        // so the rig's value takes over again.
        group.MapPut("/target-snr", (TargetSnrRequest req, LiveStackingService stack,
                                      ProfileService profiles) => {
            // Same range guard as the per-rig PUT in EquipmentEndpoints:
            // accept 0 < x ≤ 500, anything else → clear.
            double? clamped = null;
            if (req.TargetSnr.HasValue) {
                var t = req.TargetSnr.Value;
                if (t > 0 && t <= 500) clamped = t;
            }
            // Effective target: explicit override wins, otherwise fall
            // back to active rig.TargetSnr.
            stack.SetTargetSnrOverride(clamped ?? profiles.ActiveEquipmentProfile?.TargetSnr);
            return Results.Ok(new {
                saved = true,
                override_ = clamped,
                effective = stack.TargetSnr
            });
        });

        // Auto-pause duration cap, seconds. 0 = unlimited (default).
        // Negative values are clamped to 0. Same persistence pattern
        // as /save-frames — runtime + profile in one call.
        group.MapPut("/max-duration", (MaxDurationRequest req,
                                        LiveStackingService stack,
                                        ProfileService profiles) => {
            var secs = Math.Max(0, req.Seconds);
            stack.MaxDurationSeconds = secs;
            var rig = profiles.ActiveEquipmentProfile;
            if (rig != null) {
                profiles.UpdateEquipmentProfile(rig.Id,
                    r => r.LiveStackMaxDurationSeconds = secs);
            }
            return Results.Ok(new { saved = true, seconds = secs });
        });

        // Stack on a comet instead of the stars. Takes effect on a new stack.
        // The choice is among the comets inside the frame.
        group.MapGet("/comet", (LiveStackingService stack, CometFieldService field) => {
            var s = stack.Comet?.Status;
            return Results.Ok(new { s?.Selected, s?.Following, s?.State, s?.ShiftPx, inFrame = field.InFrame(DateTime.UtcNow) ?? [] });
        });
        group.MapPut("/comet", (CometStackRequest req, LiveStackingService stack) =>
            stack.Comet?.Select(req.Name) == true
                ? Results.Ok(stack.Comet.Status)
                : Results.NotFound(new { error = "Comet not found" }));

        // End actions for a LIVE session (duration limit or target SNR reached).
        // Saved on the active rig; LiveStackEndService reads them when it fires.
        group.MapGet("/end-actions", (ProfileService profiles) =>
            Results.Ok(profiles.ActiveEquipmentProfile?.LiveStackEndActions ?? new LiveStackEndActions()));
        group.MapPut("/end-actions", (LiveStackEndActions actions, ProfileService profiles) => {
            var rig = profiles.ActiveEquipmentProfile;
            if (rig == null) return Results.BadRequest(new { error = "The active rig is not set" });
            actions ??= new LiveStackEndActions();
            profiles.UpdateEquipmentProfile(rig.Id, r => r.LiveStackEndActions = actions);
            return Results.Ok(actions);
        });

        // Client pushes its Appearance "Preview quality" (previewMaxDim) so the
        // COLOUR live-stack JPEG is rendered at that resolution (the colour
        // preview has no client-side raw render path). Not persisted server-side
        // — it's a client localStorage setting the client re-sends on load.
        group.MapPost("/preview-dim", (PreviewDimRequest? req, LiveStackingService stack) => {
            var dim = req?.Dim ?? 0;          // tolerate an empty body (best-effort call)
            stack.PreviewMaxDim = dim;        // 0 = native; clamped when applied
            return Results.Ok(new { ok = true, dim });
        });

        // Save the accumulated stack as a FITS master. Colour mode writes a
        // 3-channel RGB FITS; mono writes a single-plane FITS. Lands in
        // integrated/{target}/ as a MASTER, same place STUDIO batch stacks
        // go, so FrameLibraryService surfaces it on the next rescan.
        group.MapPost("/save-current", (LiveStackingService stack,
                                         ImageWriterService writer,
                                         [Microsoft.AspNetCore.Mvc.FromQuery] string? target,
                                         ILoggerFactory loggerFactory) => {
            var log = loggerFactory.CreateLogger("LiveStack.SaveCurrent");
            var image = stack.GetCurrentStackImage();
            if (image == null) {
                return Results.BadRequest(new {
                    error = "No live stack to save — start stacking and integrate at least one frame first."
                });
            }
            var name = string.IsNullOrWhiteSpace(target)
                ? (image.MetaData?.Target?.Name)
                : target;
            if (string.IsNullOrWhiteSpace(name)) name = "live-stack";
            try {
                var saved = writer.SaveImage(image, targetName: name,
                                              imageType: "MASTER", gain: 0, stacked: true);
                if (saved == null) {
                    return Results.Problem(
                        detail: "ImageOutputDir not configured on the active profile. " +
                                "Set the output directory in Settings → Files → Image Output before saving stacks.",
                        statusCode: 500);
                }
                var st = stack.GetStatus();
                return Results.Ok(new {
                    savedPath = saved,
                    frameCount = st.FrameCount,
                    color = stack.ColorActive
                });
            } catch (Exception ex) {
                log.LogError(ex, "Failed to save server-side live stack");
                return Results.Problem(
                    detail: $"{ex.GetType().Name}: {ex.Message}",
                    statusCode: 500);
            }
        });
    }

    /// <summary>Body of POST /api/livestack/refocus-suggestion/dismiss.
    /// resetBaseline defaults to true (the common case: user just
    /// refocused, take the new HFR as the reference).</summary>
    public record DismissRefocusSuggestionRequest(bool ResetBaseline = true);

    /// <summary>Body of PUT /api/livestack/save-frames. Mirrors the
    /// LIVE tab checkbox.</summary>
    public record SaveFramesRequest(bool Enabled);
    public record CometStackRequest(string? Name);

    /// <summary>Body of PUT /api/livestack/color. Mirrors the LIVE tab
    /// colour-stacking checkbox.</summary>
    public record ColorStackRequest(bool Enabled);

    /// <summary>Body of PUT /api/livestack/sigma-rejection. Mirrors the LIVE
    /// tab kappa-sigma toggle + threshold. Kappa null keeps the default (3).</summary>
    public record SigmaRejectionRequest(bool Enabled, double? Kappa = null);
    public record NormalizationRequest(bool? Background = null, bool? Weighting = null);

    /// <summary>Body of PUT /api/livestack/cosmetic: per-sub hot/cold pixel removal.</summary>
    public record CosmeticRequest(bool Enabled);

    /// <summary>Body of PUT /api/livestack/max-duration. 0 =
    /// unlimited. The LIVE tab posts the user's "stack for N
    /// minutes" input here, converted to seconds.</summary>
    public record MaxDurationRequest(int Seconds);

    public record PreviewDimRequest(int Dim);

    /// <summary>Body of PUT /api/livestack/target-snr. null clears
    /// the session-level override so the active rig's TargetSnr
    /// takes effect again.</summary>
    public record TargetSnrRequest(double? TargetSnr);

    /// <summary>Body of POST /api/livecapture/start: the LIVE shutter's
    /// exposure/gain/binning for the server-owned loop.</summary>
    public record LiveStartRequest(double Exposure = 1.0, int Gain = 0, int Binning = 1, int? Iso = null);

    /// <summary>Body for POST /api/livestack/source: imaging-camera slot to feed
    /// the live stack (0 = main, 2+ = an extra imager).</summary>
    public record LiveSourceRequest(int Index = 0);
}