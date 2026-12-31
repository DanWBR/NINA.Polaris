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

using NINA.Polaris.Services;
using NINA.Polaris.Services.Studio;

namespace NINA.Polaris.Endpoints;

public static class StudioEndpoints {
    public static void MapStudioEndpoints(this WebApplication app) {
        var g = app.MapGroup("/api/studio");

        // Force re-walk of the active profile's image output dir. Runs
        // in the background, progress is exposed via /rescan/status and
        // (later) broadcast on the status WebSocket.
        g.MapPost("/rescan", (FrameLibraryService svc) => {
            _ = Task.Run(() => svc.RescanAsync());
            return Results.Accepted(value: new { status = "started" });
        });

        g.MapGet("/rescan/status", (FrameLibraryService svc) => Results.Ok(svc.Rescan));

        // Paginated frame list. All query params optional. Empty strings
        // are treated as "no filter" by the service.
        g.MapGet("/frames", (FrameLibraryService svc,
            string? type, string? filter, string? target,
            string? dateFrom, string? dateTo,
            int? limit, int? offset) => {
            var q = new FrameQuery(
                Type:     type,
                Filter:   filter,
                Target:   target,
                DateFrom: dateFrom,
                DateTo:   dateTo,
                Limit:    limit  ?? 100,
                Offset:   offset ?? 0);
            return Results.Ok(svc.Query(q));
        });

        g.MapGet("/frames/{id:int}", (FrameLibraryService svc, int id) => {
            var row = svc.GetById(id);
            return row == null ? Results.NotFound() : Results.Ok(row);
        });

        // Returns a JPEG thumbnail (256 px max side). Generated on first
        // request, cached to disk thereafter.
        g.MapGet("/frames/{id:int}/thumb", async (FrameLibraryService svc, int id, CancellationToken ct) => {
            var path = await svc.GetThumbnailAsync(id, ct);
            return path == null ? Results.NotFound() : Results.File(path, "image/jpeg");
        });

        // Aggregate stats, total light frames, total exposure (h),
        // distinct targets / filters. Used by the toolbar header.
        g.MapGet("/stats", (FrameLibraryService svc) => Results.Ok(svc.GetStats()));

        // ---- Night log ----
        // Nights are built from the indexed frames; the first call after the
        // library gained its night-log columns rescans so they are filled.
        g.MapGet("/sessions", async (FrameLibraryService lib, SessionLogService sessions, bool? rescan, CancellationToken ct) => {
            if (rescan == true || lib.NeedsNightLogRescan) {
                await lib.RescanAsync(ct);
                lib.MarkNightLogRescanDone();
            }
            return Results.Ok(sessions.ListNights());
        });

        g.MapGet("/sessions/{night}", (string night, SessionLogService sessions) => {
            var d = sessions.GetNight(night);
            return d == null ? Results.NotFound() : Results.Ok(d);
        });

        g.MapPut("/sessions/{night}/notes", (string night, SessionNote note, SessionLogService sessions) =>
            Results.Ok(sessions.SaveNote(night, note)));

        // --- ST-2: viewer / stretch / stats / export ----------------

        // Stretched JPEG preview. Slider drags hit this many times per
        // second; FrameProcessingService keeps a small decoded-frame LRU
        // so the LUT pass is the only work per request. All stretch
        // params are optional, omit them to get the auto-stretch view.
        g.MapGet("/frames/{id:int}/preview", async (HttpContext ctx,
            FrameProcessingService svc, FrameLibraryService lib,
            int id, double? black, double? mid, double? white,
            int? max, int? quality, string? format, CancellationToken ct) => {
            // Resolve the source row first: gives us the file path (for the
            // mtime-aware cache key) and a clean 404 for a stale id.
            var row = lib.GetById(id);
            if (row == null) return Results.NotFound();

            var opts = new FrameProcessingService.StretchOptions(black, mid, white);
            var fmt = (format ?? "jpg").Trim().ToLowerInvariant();
            var maxDim = max ?? 1600;
            var q = quality ?? 85;
            var (ext, mime) = fmt == "png" ? ("png", "image/png") : ("jpg", "image/jpeg");

            // CACHE: the stretch params (black/mid/white) are part of the key,
            // so each distinct slider position renders once then serves from
            // disk with ETag/304. A source overwrite changes mtime -> new key.
            var key = RenderCache.KeyForFile(row.Path, "studio", id, fmt,
                maxDim, q, black, mid, white);
            try {
                return await Task.Run(() => RenderCache.ServeCached(ctx, key, ext, mime, () => {
                    var bytes = fmt == "png"
                        ? svc.RenderPngAsync(id, opts, maxDim, ct).GetAwaiter().GetResult()
                        : svc.RenderJpegAsync(id, opts, maxDim, q, ct).GetAwaiter().GetResult();
                    return bytes ?? throw new StudioRenderFailedException();
                }), ct);
            } catch (StudioRenderFailedException) {
                return Results.NotFound();
            }
        });

        // Black/mid/white the UI should preload sliders with for this
        // frame. Cheap to call (uses the LRU decoded buffer).
        g.MapGet("/frames/{id:int}/autostretch", (FrameProcessingService svc, int id) => {
            var p = svc.AutoStretchDefaults(id);
            return p == null ? Results.NotFound() : Results.Ok(new {
                black = p.Black, mid = p.Mid, white = p.White
            });
        });

        // Full statistics + star list. `stars=false` skips StarDetector
        // when the caller only wants histogram + numeric stats, useful
        // for the toolbar that wants a count badge but not the overlay.
        g.MapGet("/frames/{id:int}/stats", (FrameProcessingService svc, int id, bool? stars) => {
            var s = svc.ComputeStats(id, includeStars: stars ?? true);
            return s == null ? Results.NotFound() : Results.Ok(s);
        });

        // Export to {rig}/processed/{target}/. format = tif | png | jpg.
        // stretched=false on TIFF writes the original 16-bit linear data
        // so the user can re-process in PixInsight / Siril without our
        // stretch baked in. PNG/JPG always stretched (8-bit only).
        g.MapPost("/frames/{id:int}/export", async (FrameProcessingService svc,
            int id, string? format, double? black, double? mid, double? white,
            bool? stretched, CancellationToken ct) => {
            var opts = new FrameProcessingService.StretchOptions(black, mid, white);
            var path = await svc.ExportAsync(id, format ?? "tif", opts, stretched ?? true, ct);
            return path == null
                ? Results.NotFound()
                : Results.Ok(new { path });
        });

        // --- ST-3: master calibration frames -------------------------

        // Start a master-frame integration. UNIF-3a: payload is now
        // path-based (no FrameLibrary id required, fresh captures
        // can be stacked without waiting for a rescan). Body:
        //   { framePaths: ["...", ...],
        //     type: "Dark"|"Bias"|"Flat"|"DarkFlat",
        //     method: "Mean"|"Median"|"SigmaClippedMean" }
        // Returns { jobId } the UI polls.
        g.MapPost("/masters", (MasterFrameService svc, MasterRequest req) => {
            if (req.FramePaths == null || req.FramePaths.Count < 2)
                return Results.BadRequest(new { error = "Need at least 2 frames to integrate." });
            if (!Enum.TryParse<MasterType>(req.Type, true, out var type))
                return Results.BadRequest(new { error = $"Unknown master type '{req.Type}'." });
            if (!Enum.TryParse<IntegrationMethod>(req.Method, true, out var method))
                return Results.BadRequest(new { error = $"Unknown method '{req.Method}'." });
            var jobId = svc.StartJob(req.FramePaths, type, method);
            return Results.Accepted(value: new { jobId });
        });

        g.MapGet("/masters/{jobId}/status", (MasterFrameService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // --- ST-4: light frame calibration ---------------------------

        // Calibrate a batch of lights using auto-matched (or
        // explicitly-overridden) masters. The service applies
        // (light − dark) / normalised_flat and writes a CALSTAT
        // header listing which corrections were applied.
        g.MapPost("/calibrate", (CalibrationService svc, CalibrationService.CalibrationRequest req) => {
            if (req?.LightPaths == null || req.LightPaths.Count == 0)
                return Results.BadRequest(new { error = "Provide at least one light frame path." });
            var jobId = svc.StartJob(req);
            return Results.Accepted(value: new { jobId });
        });

        g.MapGet("/calibrate/{jobId}/status", (CalibrationService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // --- ST-5: batch stacking (offline integration) --------------

        // Align + integrate N calibrated lights into a single master_light
        // under {rig}/integrated/{target}/{filter}/. Body:
        //   { frameIds: [1,2,...], method: "Mean"|"Median"|"SigmaClippedMean" }
        g.MapPost("/integrate", (BatchStackingService svc,
                                 BatchStackingService.IntegrationRequest req) => {
            if (req?.FramePaths == null || req.FramePaths.Count < 2)
                return Results.BadRequest(new { error = "Need at least 2 frames to integrate." });
            var jobId = svc.StartJob(req);
            return Results.Accepted(value: new { jobId });
        });

        g.MapGet("/integrate/{jobId}/status", (BatchStackingService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // The comets that were in front of the telescope when a light was taken,
        // to choose one to follow.
        g.MapPost("/comets-in-field", (CometsInFieldRequest req, CometEphemerisService comets, ProfileService profiles) => {
            if (string.IsNullOrWhiteSpace(req?.Path) || !File.Exists(req.Path))
                return Results.NotFound(new { error = "Light not found" });
            try {
                using var fs = File.OpenRead(req.Path);
                var headers = NINA.Image.FileFormat.FITS.FITSReader.ReadHeadersOnly(fs);
                var site = CometLights.Site(headers) ?? (profiles.Active is { } p && (p.Latitude != 0 || p.Longitude != 0)
                    ? new CometSite(p.Latitude, p.Longitude, p.Altitude) : null);
                return Results.Ok(CometLights.InField(headers, comets, site));
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // --- WBPP-style one-click preprocess (orchestrated) ------------
        // Body: PreprocessRequest { lights[], biases[], darks[], flats[],
        //   method, drizzleScale, drizzlePixfrac, grade, gradeKeepPercent, outputDir, comet }.
        // Builds the master calibration frames -> calibrates the lights ->
        // grades + drops weak subs (optional) -> registers + integrates, as one
        // server-owned job. Status mirrors the current sub-stage; abort cancels
        // between stages.
        g.MapPost("/preprocess", (PreprocessOrchestrator svc, PreprocessRequest req) => {
            if (req?.Lights == null || req.Lights.Count < 2)
                return Results.BadRequest(new { error = "Add at least 2 light frames." });
            var jobId = svc.StartJob(req);
            return Results.Accepted(value: new { jobId });
        });

        g.MapGet("/preprocess/{jobId}/status", (PreprocessOrchestrator svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        g.MapPost("/preprocess/{jobId}/abort", (PreprocessOrchestrator svc, string jobId) => {
            svc.Abort(jobId);
            return Results.Ok(new { aborted = true });
        });

        // --- nightscape stack (sky-aligned + fixed foreground + horizon mask) ---
        // A fixed-tripod Milky Way landscape: one pass stacks the sky on the
        // stars and the foreground without alignment, then blends them through
        // the drawn horizon line. Same start/status/abort shape as preprocess.
        g.MapPost("/nightscape/preview", (NightscapeStackService svc, NightscapePreviewRequest req) => {
            if (string.IsNullOrWhiteSpace(req?.Frame))
                return Results.BadRequest(new { error = "frame path required" });
            var jpg = svc.RenderPreview(req.Frame);
            return jpg == null
                ? Results.NotFound(new { error = "could not read that frame" })
                : Results.File(jpg, "image/jpeg");
        });

        g.MapPost("/nightscape", (NightscapeStackService svc, NightscapeRequest req) => {
            if (req?.Frames == null || req.Frames.Count < 2)
                return Results.BadRequest(new { error = "Add at least 2 frames." });
            var jobId = svc.StartJob(req);
            return Results.Accepted(value: new { jobId });
        });

        g.MapGet("/nightscape/{jobId}/status", (NightscapeStackService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        g.MapPost("/nightscape/{jobId}/abort", (NightscapeStackService svc, string jobId) => {
            svc.Abort(jobId);
            return Results.Ok(new { aborted = true });
        });

        // --- subframe grading (rank subs by quality, pick keepers) -----
        // Measure each light's star count + median HFR and rank them, then
        // select the best for stacking. Runs in the background (star-detecting
        // a whole night is O(N) FITS reads). Frames come from explicit
        // framePaths, or a library query (type/filter/target/date window).
        // Body:
        //   { framePaths?: [..],
        //     type?, filter?, target?, dateFrom?, dateTo?, limit?,
        //     keepBest?: 20,            (keep the N best)
        //     hfrTolerancePct?: 15 }    (else keep within N% of the best HFR)
        // The status result's `selected` array holds the keeper paths to hand
        // straight to POST /integrate.
        g.MapPost("/grade", (FrameGradingService svc, FrameGradingService.GradeRequest req) => {
            if (req == null) return Results.BadRequest(new { error = "Missing body." });
            var jobId = svc.StartJob(req);
            return Results.Accepted(value: new { jobId });
        });

        g.MapGet("/grade/{jobId}/status", (FrameGradingService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // Move the keep threshold on a job that already ran. Body:
        //   { keepBest?: 20, hfrTolerancePct?: 15 }
        // Both null falls back to the default rule. Cheap: it re-ranks the
        // numbers the job already measured, so the UI can drive it from a
        // slider without re-reading any FITS.
        g.MapPost("/grade/{jobId}/reselect", (
                FrameGradingService svc, string jobId, GradeReselectRequest? req) => {
            var p = svc.Reselect(jobId, req?.KeepBest, req?.HfrTolerancePct);
            return p == null
                ? Results.NotFound(new { error = "No finished grading job with that id." })
                : Results.Ok(p);
        });

        // Recommend a drizzle scale for the selected frames from their star
        // FWHM (undersampled -> 2x, well-sampled -> 1x) + sub count. The UI
        // calls this when the drizzle control is opened. Body: { framePaths }.
        g.MapPost("/drizzle-advice", (BatchStackingService svc, DrizzleAdviceRequest req) => {
            if (req?.FramePaths == null || req.FramePaths.Count == 0)
                return Results.BadRequest(new { error = "No frames." });
            var a = svc.AdviseDrizzle(req.FramePaths);
            return Results.Ok(new {
                fwhmPx = a.FwhmPx,
                subCount = a.SubCount,
                recommendedScale = a.RecommendedScale,
                reason = a.Reason
            });
        });

        // --- CC-1: channel combine (RGB / LRGB / PixelMath) -----------
        // Combine N per-filter mono masters into one RGB or LRGB FITS.
        // The mono workflow's last missing step before AI cleanup and
        // editor; replaces a PixInsight round-trip for ChannelCombination
        // + LRGBCombination + PixelMath. See
        // docs/user-guide/lrgb-mono-workflow.md for the user-facing flow.
        //
        // Body:
        //   { mode: "rgb"|"lrgb"|"pixelmath",
        //     channelMap: [{ variable: "R", frameId: 42 }, ...],
        //     register: true,    (cross-channel star alignment, default ON)
        //     normalize: true,   (per-channel scale to common median)
        //     lrgbAlgo: "lab"|"ratio",   (LRGB only)
        //     expressions: ["..."],      (PixelMath only)
        //     monoOutput: false,         (PixelMath only)
        //     targetName: "..." }        (optional, defaults to first input's target)
        g.MapPost("/combine", (ChannelCombineService svc,
                               ChannelCombineService.ChannelCombineRequest req) => {
            if (req?.ChannelMap == null || req.ChannelMap.Count < 2) {
                return Results.BadRequest(new {
                    error = "channelMap must contain at least 2 entries."
                });
            }
            try {
                var jobId = svc.StartJob(req);
                return Results.Accepted(value: new { jobId });
            } catch (ArgumentException ex) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        g.MapGet("/combine/{jobId}", (ChannelCombineService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // --- Star colour/fringe repair (SVBony debayer artifact) ------
        // Fix the one-sided blue/magenta + dark fringe on bright stars
        // that OSC debayering leaves (channel align + radial colour/
        // luminance symmetry). Meant to run first on SVBony stacks.
        // Body: { framePath, aggressiveness (0..1), align?, fringe? }
        g.MapPost("/starcolor", (StarColorRepairService svc,
                                 StarColorRepairService.StarColorRepairRequest req) => {
            try {
                var jobId = svc.StartJob(req);
                return Results.Accepted(value: new { jobId });
            } catch (ArgumentException ex) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        g.MapGet("/starcolor/{jobId}", (StarColorRepairService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // --- Violet halo (ED doublet out-of-focus pedestal) -----------
        // A telescope defect, not a camera one, so it is its own tool:
        // running it after the star colour repair let that stage rebuild
        // the star colours this one then measured, and every bright star
        // came out yellow. Run either on the original frame.
        // Body: { framePath, amount (0..1), radius (px) }
        g.MapPost("/violethalo", (VioletHaloService svc,
                                  VioletHaloService.VioletHaloRequest req) => {
            try {
                var jobId = svc.StartJob(req);
                return Results.Accepted(value: new { jobId });
            } catch (ArgumentException ex) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        g.MapGet("/violethalo/{jobId}", (VioletHaloService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // --- CCALB-1/2/3: Siril-style color calibration ---------------
        // Calibrate an RGB FITS so the background is neutral grey
        // (BgNeutral) and / or the chosen reference is neutral white
        // (Manual), or fit per-channel gains against catalog star
        // photometry (Photometric / PCC, ships in CCALB-3). Output
        // is always a sibling FITS so the original stays intact.
        //
        // Body:
        //   { frameId: 42, mode: "bg"|"manual"|"pcc",
        //     bgSample: "auto"|"patch",
        //     bgPatch:    { x, y, w, h } | null,
        //     whitePatch: { x, y, w, h } | null }
        g.MapPost("/colorcal", (ColorCalibrationService svc,
                                ColorCalibrationService.ColorCalibrationRequest req) => {
            if (req == null || string.IsNullOrWhiteSpace(req.FramePath)) {
                return Results.BadRequest(new { error = "framePath required." });
            }
            try {
                var jobId = svc.StartJob(req);
                return Results.Accepted(value: new { jobId });
            } catch (ArgumentException ex) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        g.MapGet("/colorcal/{jobId}", (ColorCalibrationService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // --- Processing wizard export --------------------------------
        // The wizard processes in the browser and sends back the finished
        // image (16-bit TIFF or JPEG). It lands in the stack's edited/
        // folder, next to the editor's exports, and never overwrites.
        // multipart/form-data: source (the stack's path), ext (tif|jpg),
        // file. Returns { path }.
        g.MapPost("/process/save", async (HttpRequest http, FileBrowserService files,
                                          FrameLibraryService library, CancellationToken ct) => {
            if (!http.HasFormContentType)
                return Results.BadRequest(new { error = "Multipart form expected." });
            var form = await http.ReadFormAsync(ct);
            string source = form["source"].ToString();
            string ext = form["ext"].ToString().Trim().ToLowerInvariant();
            if (ext != "tif" && ext != "jpg")
                return Results.BadRequest(new { error = "ext must be tif or jpg." });
            if (form.Files.Count == 0 || form.Files[0].Length == 0)
                return Results.BadRequest(new { error = "Missing file part." });
            string full;
            try {
                full = files.ResolveSafe(source, mustExist: true);
            } catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or UnauthorizedAccessException) {
                return Results.BadRequest(new { error = ex.Message });
            }
            if (!File.Exists(full)) return Results.BadRequest(new { error = "Source file not found." });

            var outPath = ProcessedExportPath(full, ext);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            await using (var fs = File.Create(outPath)) {
                await form.Files[0].CopyToAsync(fs, ct);
            }
            try { _ = Task.Run(() => library.RescanAsync()); } catch { /* non-fatal */ }
            return Results.Ok(new { path = outPath });
        }).DisableAntiforgery();

        // PCC pre-flight: tells the UI whether the bundled APASS
        // catalog is present so the modal can render an "OK" badge
        // (or a "run the download script" hint) before the user
        // commits to running PCC.
        g.MapGet("/colorcal/catalog-status", (NINA.Polaris.Services.Sky.ApassCatalog cat) => {
            return Results.Ok(new {
                available = cat.IsAvailable,
                dbPath = cat.DbPath,
                starCount = cat.IsAvailable ? cat.StarCount : 0,
                source = "APASS DR9",
            });
        });

        // Download the APASS catalog in-app (no shell / no script) straight
        // into the writable data dir. Start returns immediately; the UI polls
        // /colorcal/download-apass/status for progress.
        g.MapPost("/colorcal/download-apass", (NINA.Polaris.Services.Sky.ApassDownloadService dl) => {
            bool started = dl.Start();
            return Results.Ok(new { started, status = dl.Status() });
        });
        g.MapGet("/colorcal/download-apass/status",
            (NINA.Polaris.Services.Sky.ApassDownloadService dl) => Results.Ok(dl.Status()));
        g.MapPost("/colorcal/download-apass/cancel", (NINA.Polaris.Services.Sky.ApassDownloadService dl) => {
            dl.Cancel();
            return Results.Ok(dl.Status());
        });

        // --- SPCC: SpectroPhotometric Color Calibration --------------
        // Spectral sibling of PCC: integrates each matched star's spectrum
        // through the selected sensor+filter response instead of a fixed
        // B-V slope. Body:
        //   { framePath, sensorId, filterSetId, whiteRefId,
        //     source: "auto"|"blackbody"|"pickles"|"gaia" }
        g.MapPost("/spcc", (SpccService svc, SpccService.SpccRequest req) => {
            if (req == null || string.IsNullOrWhiteSpace(req.FramePath))
                return Results.BadRequest(new { error = "framePath required." });
            try {
                return Results.Accepted(value: new { jobId = svc.StartJob(req) });
            } catch (ArgumentException ex) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        g.MapGet("/spcc/{jobId}/status", (SpccService svc, string jobId) => {
            var p = svc.GetStatus(jobId);
            return p == null ? Results.NotFound() : Results.Ok(p);
        });

        // Auto-select from the frame's FITS header: reads INSTRUME + BAYERPAT
        // and suggests the OSC/mono type, sensor id and a default filter set so
        // the SPCC modal opens pre-filled. The user can still override.
        g.MapGet("/spcc/suggest", (SpccService svc, string framePath) => {
            if (string.IsNullOrWhiteSpace(framePath))
                return Results.BadRequest(new { error = "framePath required." });
            try {
                return Results.Ok(svc.Suggest(framePath));
            } catch (ArgumentException ex) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // SPCC pre-flight for the modal: available sensors / filter sets /
        // white references / spectral sources, plus the catalog status
        // (SPCC needs a plate-solved frame + APASS like PCC).
        g.MapGet("/spcc/options",
            (SpccDatabase db, NINA.Polaris.Services.Sky.ApassCatalog cat) => {
            return Results.Ok(new {
                spcc = db.Options(),
                curvesPath = db.CurvesPath,
                catalog = new {
                    available = cat.IsAvailable,
                    starCount = cat.IsAvailable ? cat.StarCount : 0,
                },
            });
        });

        // --- ST-6: debayer + background extraction -------------------

        // Debayer an OSC frame to a single-channel luminance plane.
        // Writes a new FITS under {rig}/processed/{target}/. Fails if
        // the source isn't a Bayered raw.
        g.MapPost("/frames/{id:int}/debayer",
            async (FrameOperationsService svc, int id, CancellationToken ct) => {
            var path = await svc.DebayerAsync(id, ct);
            return path == null
                ? Results.BadRequest(new { error = "Frame is not Bayered, or source missing." })
                : Results.Ok(new { path });
        });

        // Subtract a 2D-polynomial background gradient from the frame.
        // samplesX/samplesY/polyDegree are optional knobs.
        g.MapPost("/frames/{id:int}/bgextract",
            async (FrameOperationsService svc, int id,
                   int? samplesX, int? samplesY, int? polyDegree, CancellationToken ct) => {
            var path = await svc.RemoveGradientAsync(id, samplesX, samplesY, polyDegree, ct);
            return path == null
                ? Results.NotFound()
                : Results.Ok(new { path });
        });

        // --- ST-7: post-processing (noise reduction / sharpen) ------

        // Gaussian blur as light noise-reduction. radius in pixels;
        // default 2 (subtle smoothing), max 8.
        g.MapPost("/frames/{id:int}/nr",
            async (FrameOperationsService svc, int id, int? radius, CancellationToken ct) => {
            var path = await svc.NoiseReductionAsync(id, radius, ct);
            return path == null ? Results.NotFound() : Results.Ok(new { path });
        });

        // Unsharp-mask sharpening. amount = boost factor (typical 1.0
        // moderate, 2-3 aggressive). radius = blur kernel pixels.
        // threshold = min ADU difference to apply boost (keeps noise
        // floor calm).
        g.MapPost("/frames/{id:int}/sharpen",
            async (FrameOperationsService svc, int id,
                   double? amount, int? radius, int? threshold, CancellationToken ct) => {
            var path = await svc.SharpenAsync(id, amount, radius, threshold, ct);
            return path == null ? Results.NotFound() : Results.Ok(new { path });
        });
    }

    // POST body for /masters. Kept in the endpoints file (not the
    // service) because it's purely an API contract, and Enum names go
    // over the wire as strings to keep the JS side legible.
    // UNIF-3a: path-based contract. The Stack sub-tab posts absolute
    // paths straight from the user's slot assignments.
    public record MasterRequest(List<string> FramePaths, string Type, string Method);

    /// <summary>Body of POST /api/studio/drizzle-advice: the frames the user is
    /// about to integrate. The service samples a few for star FWHM.</summary>
    /// <summary>Body of POST /grade/{jobId}/reselect. Both null = the default
    /// keep rule; KeepBest wins over HfrTolerancePct, same precedence the
    /// grading job itself uses.</summary>
    public record GradeReselectRequest(int? KeepBest, double? HfrTolerancePct);

    public record DrizzleAdviceRequest(List<string> FramePaths);
    public record CometsInFieldRequest(string Path);

    /// <summary>Body of POST /api/studio/nightscape/preview: one frame to
    /// render (auto-stretched) so the operator can draw the horizon on it.</summary>
    public record NightscapePreviewRequest(string Frame);

    /// <summary>
    /// Where the processing wizard's export of <paramref name="source"/>
    /// goes: <c>{dir}/edited/{stem}_processed.{ext}</c>, numbered
    /// <c>_2</c>, <c>_3</c>... when the name is taken.
    /// </summary>
    public static string ProcessedExportPath(string source, string ext) {
        var dir = Path.Combine(Path.GetDirectoryName(source) ?? ".", "edited");
        var stem = Path.GetFileNameWithoutExtension(source) + "_processed";
        var path = Path.Combine(dir, stem + "." + ext);
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, $"{stem}_{n}.{ext}");
        return path;
    }

    /// <summary>Thrown from the preview RenderCache lambda when the
    /// frame renderer returns null (corrupt / unreadable source), so the
    /// caller maps it to 404 instead of a generic 500.</summary>
    private sealed class StudioRenderFailedException : Exception { }
}