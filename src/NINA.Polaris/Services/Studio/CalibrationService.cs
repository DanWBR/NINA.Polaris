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
using NINA.Image.ImageData;

namespace NINA.Polaris.Services.Studio;

/// <summary>
/// Apply previously-built master frames (bias / dark / flat) to a batch
/// of raw light frames. The classical pipeline is:
///
///   calibrated = (light − dark) / normalized_flat
///
/// where <c>normalized_flat = flat_corrected / mean(flat_corrected)</c> and
/// <c>flat_corrected = master_flat − (master_dark_flat ?? master_bias)</c>.
///
/// In words: subtract the dark (removes thermal signal + bias offset),
/// then divide by the flat (corrects vignetting + dust shadows).
/// Bias is only applied directly when no dark is provided, darks already
/// contain the bias signal, so subtracting both double-counts.
///
/// Auto-matching: for each light, the service picks the master whose
/// (gain, exposure) is closest for darks and (gain, filter) matches for
/// flats. Override IDs in the request let the user pin a specific master
/// regardless of what auto-match would have picked.
///
/// Output goes to {rig}/calibrated/{target}/{filter}/cal_{originalName}.fits
/// with a CALSTAT header recording which corrections were applied (B / D / F).
/// </summary>
public class CalibrationService {
    private readonly FrameLibraryService _library;
    private readonly ProfileService _profile;
    private readonly ILogger<CalibrationService> _logger;
    private readonly ConcurrentDictionary<string, CalibrationProgress> _jobs = new();

    public CalibrationService(FrameLibraryService library, ProfileService profile,
                              ILogger<CalibrationService> logger) {
        _library = library;
        _profile = profile;
        _logger = logger;
    }

    public record CalibrationRequest(
        List<string> LightPaths,
        // Override hooks, null = auto-match each light to nearest
        // master via the FrameLibrary index. Setting any of these
        // pins a specific master path for the whole batch (Stack
        // sub-tab populates these from its masterDarks/Flats/Biases
        // slots).
        // UNIF-3a: switched from int? id to string? path so the
        // caller doesn't need a library lookup before posting.
        string? MasterDarkPath,
        string? MasterFlatPath,
        string? MasterBiasPath,
        // Working-folder override (WBPP orchestrator). null = per-rig
        // {rig}/calibrated/ tree; set = {OutputDir}/calibrated/.
        string? OutputDir = null);

    public string StartJob(CalibrationRequest req) {
        var jobId = Guid.NewGuid().ToString("N")[..8];
        _jobs[jobId] = new CalibrationProgress {
            JobId = jobId,
            InProgress = true,
            Total = req.LightPaths.Count,
            Stage = "queued"
        };
        _ = Task.Run(() => RunJob(jobId, req));
        return jobId;
    }

    public CalibrationProgress? GetStatus(string jobId)
        => _jobs.TryGetValue(jobId, out var p) ? p : null;

    private void RunJob(string jobId, CalibrationRequest req) {
        try {
            // Available masters in the library, by category. Used
            // only by the auto-match fallback when the caller didn't
            // pin a specific master path.
            var masters = LoadMasterIndex();
            _logger.LogInformation("Calibration job {Job}: {Lights} lights, masters available: " +
                "darks={D} flats={F} biases={B}",
                jobId, req.LightPaths.Count,
                masters.Darks.Count, masters.Flats.Count, masters.Biases.Count);

            // Cache decoded masters across lights. Keyed by absolute
            // path now that we're not id-driven.
            var loadedMasters = new Dictionary<string, BaseImageData>(StringComparer.OrdinalIgnoreCase);
            BaseImageData LoadMaster(string path) {
                if (loadedMasters.TryGetValue(path, out var cached)) return cached;
                if (!File.Exists(path))
                    throw new InvalidOperationException($"Master missing on disk: {path}");
                using var fs = File.OpenRead(path);
                var img = FITSReader.Read(fs);
                loadedMasters[path] = img;
                return img;
            }

            var flatCache = new Dictionary<(string flat, string? cal), (float[] norm, double mean)>();
            (float[] norm, double mean) GetNormalizedFlat(string flatPath, string? calibratorPath) {
                var key = (flatPath, calibratorPath);
                if (flatCache.TryGetValue(key, out var cached)) return cached;
                var flat = LoadMaster(flatPath);
                BaseImageData? cal = calibratorPath != null ? LoadMaster(calibratorPath) : null;
                // LSPP-1: delegated to CalibrationMath.NormalizeFlat
                // (identical implementation, just hoisted to a pure
                // static for per-frame reuse by LiveStackPreProcessor).
                var (norm, mean) = CalibrationMath.NormalizeFlat(flat, cal);
                flatCache[key] = (norm, mean);
                return (norm, mean);
            }

            var rigName = _profile.ActiveEquipmentProfile?.Name ?? "Default";
            // ImageOutputDir is only required when there's no working-folder override.
            var outRoot = _profile.Active.ImageOutputDir ?? "";
            if (string.IsNullOrWhiteSpace(outRoot) && string.IsNullOrWhiteSpace(req.OutputDir))
                throw new InvalidOperationException("ImageOutputDir not set.");

            int done = 0;
            int succeeded = 0;
            int failed = 0;
            string? firstError = null;
            var outputs = new List<string>();

            for (int i = 0; i < req.LightPaths.Count; i++) {
                var lightPath = req.LightPaths[i];
                _jobs[jobId] = _jobs[jobId] with {
                    Stage = $"calibrating {i + 1}/{req.LightPaths.Count}",
                    Done = done
                };
                try {
                    var outPath = CalibrateOne(lightPath, req, masters, LoadMaster, GetNormalizedFlat,
                                 outRoot, rigName);
                    outputs.Add(outPath);
                    succeeded++;
                } catch (Exception ex) {
                    failed++;
                    if (firstError == null) firstError = $"{Path.GetFileName(lightPath)}: {ex.Message}";
                    _logger.LogWarning(ex, "Calibration of frame {Path} failed", lightPath);
                }
                done++;
            }

            // Re-index so the new calibrated frames appear in the browser.
            _ = Task.Run(() => _library.RescanAsync());

            _jobs[jobId] = _jobs[jobId] with {
                InProgress = false,
                Stage = "done",
                Done = done,
                Succeeded = succeeded,
                Failed = failed,
                Error = firstError,
                CalibratedPaths = outputs
            };
        } catch (Exception ex) {
            _logger.LogError(ex, "Calibration job {JobId} failed", jobId);
            _jobs[jobId] = _jobs[jobId] with {
                InProgress = false,
                Stage = "error",
                Error = ex.Message
            };
        }
    }

    private string CalibrateOne(
            string lightPath, CalibrationRequest req, MasterIndex masters,
            Func<string, BaseImageData> loadMaster,
            Func<string, string?, (float[] norm, double mean)> getNormFlat,
            string outRoot, string rigName) {
        if (!File.Exists(lightPath))
            throw new InvalidOperationException($"Light missing on disk: {lightPath}");
        using var fs = File.OpenRead(lightPath);
        var light = FITSReader.Read(fs);
        int W = light.Properties.Width;
        int H = light.Properties.Height;
        int gain = light.MetaData.Camera.Gain;
        double exposure = light.MetaData.Exposure.ExposureTime;
        string filter = light.MetaData.Exposure.Filter ?? "";
        // Target name comes from the FITS OBJECT header; previously
        // we pulled it from the FrameLibrary row which was just a
        // cache of the same header value. Direct read avoids the
        // library lookup entirely.
        string target = light.MetaData.Target.Name ?? "";
        if (string.IsNullOrEmpty(target)) target = "Unknown";
        // The sensor a master was built from has to be the sensor the light
        // came off: the dark current pattern and the flat's dust are
        // properties of that chip, not of the rig. An empty name on either
        // side still matches, so an old library keeps working.
        string camera = light.MetaData.Camera.Name ?? "";

        // ---- Pick which masters to apply --------------------------
        // FrameLibrary helpers return FrameRow (with .Path); we
        // discard the row beyond .Path here so the downstream
        // pipeline stays path-only.
        // LSPP-1: auto-match helpers moved to CalibrationMath; behavior
        // unchanged. Per-frame consumers reuse the same picker logic.
        string? darkPath = req.MasterDarkPath ?? CalibrationMath.FindNearestDark(masters.Darks, exposure, gain, camera)?.Path;
        string? flatPath = req.MasterFlatPath ?? CalibrationMath.FindMatchingFlat(masters.Flats, filter, gain, camera)?.Path;
        // Bias only matters if we don't have a dark, darks already
        // include the bias signal. If user explicitly passes a bias
        // path we honour it as a flat-calibrator override.
        string? biasPath = req.MasterBiasPath
            ?? (darkPath == null ? CalibrationMath.FindMatchingBias(masters.Biases, gain, camera)?.Path : null);
        // Flat needs a calibration frame to subtract before normalising:
        // prefer master_dark_flat (matched on flat's exposure+gain),
        // fall back to master_bias.
        string? flatCalibrator = null;
        if (flatPath != null) {
            var flatMeta = loadMaster(flatPath).MetaData;
            string? darkFlatPath = CalibrationMath.FindNearestDark(masters.DarkFlats,
                flatMeta.Exposure.ExposureTime, flatMeta.Camera.Gain,
                flatMeta.Camera.Name ?? camera)?.Path;
            flatCalibrator = darkFlatPath ?? biasPath ?? req.MasterBiasPath;
        }

        if (darkPath == null && flatPath == null && biasPath == null) {
            throw new InvalidOperationException(
                $"No matching masters found for this light (camera='{camera}', gain={gain}, " +
                $"exposure={exposure}s, filter='{filter}'). A dark has to be within " +
                $"{CalibrationMath.DarkExposureTolerance(exposure):0.##}s of the light and from " +
                $"the same camera.");
        }

        // ---- Pixel math ------------------------------------------
        // LSPP-1: pixel loop hoisted to CalibrationMath.CalibratePixels
        // so per-frame consumers (LiveStackPreProcessor) reuse the
        // exact same math without going through the batch job path.
        // Dimension validation also lives there (throws on mismatch).
        ushort[]? darkPx = darkPath != null ? loadMaster(darkPath).Data : null;
        ushort[]? biasPx = (darkPath == null && biasPath != null) ? loadMaster(biasPath).Data : null;
        (float[] norm, double mean)? flat = flatPath != null
            ? getNormFlat(flatPath, flatCalibrator)
            : null;
        var pixels = CalibrationMath.CalibratePixels(light.Data, darkPx, biasPx, flat);

        // ---- Write output ----------------------------------------
        var filterFolder = string.IsNullOrEmpty(filter) ? "L" : filter;
        var dir = !string.IsNullOrWhiteSpace(req.OutputDir)
            ? Path.Combine(req.OutputDir!, "calibrated", Sanitize(target), Sanitize(filterFolder))
            : Path.Combine(outRoot, Sanitize(rigName), "calibrated", Sanitize(target), Sanitize(filterFolder));
        Directory.CreateDirectory(dir);
        var fileName = "cal_" + Path.GetFileName(lightPath);
        var outPath = Path.Combine(dir, fileName);
        int copy = 1;
        while (File.Exists(outPath)) {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            outPath = Path.Combine(dir, $"{stem}_{copy++}.fits");
        }

        // Carry every header from the light so OBJCTRA/DEC + camera +
        // observer metadata survives calibration, Siril and PixInsight
        // expect those untouched on the calibrated frame.
        var props = new ImageProperties {
            Width = W, Height = H, BitDepth = light.Properties.BitDepth,
            BayerPattern = light.Properties.BayerPattern,
            IsBayered = light.Properties.IsBayered
        };
        var calibrated = new BaseImageData(pixels, props, light.MetaData);
        // CALSTAT = letters describing what got applied; matches the
        // SBIG convention echoed by Siril and PixInsight.
        var calstat = (biasPx != null ? "B" : "") + (darkPx != null ? "D" : "") + (flat.HasValue ? "F" : "");
        var kw = new List<KeyValuePair<string, string>> {
            new("CALSTAT", calstat)
        };
        if (darkPath != null) kw.Add(new("MDARK", Path.GetFileName(darkPath)));
        if (flatPath != null) kw.Add(new("MFLAT", Path.GetFileName(flatPath)));
        if (light.Properties.Wcs is { } pointing) kw.AddRange(CometLights.PointingCards(pointing, W, H));
        if (biasPath != null && darkPath == null) kw.Add(new("MBIAS", Path.GetFileName(biasPath)));
        FITSWriter.Write(calibrated, outPath, customKeywords: kw);
        return outPath;
    }

    // --- Helpers -------------------------------------------------

    private MasterIndex LoadMasterIndex() {
        // Pull from the SQLite cache. Filter by type, anything tagged
        // MASTER{X} via the ImageWriterService or the ST-3 master writer
        // qualifies. Frames captured before STUDIO indexed them as
        // IMAGETYP=LIGHT, those won't show up here, which is correct.
        // One query per type. A single sweep with a row cap (which the
        // library clamps to 500 whatever you ask for) is fine on a fresh
        // install and useless on a real one: the rows come back newest first
        // across EVERY type, so a few hundred lights push the masters off the
        // end and auto-match reports "no masters" with a library full of them.
        var index = new MasterIndex();
        index.Biases.AddRange(MastersOfType("MASTERBIAS"));
        index.Darks.AddRange(MastersOfType("MASTERDARK"));
        index.Flats.AddRange(MastersOfType("MASTERFLAT"));
        index.DarkFlats.AddRange(MastersOfType("MASTERDARKFLAT"));
        return index;
    }

    private List<FrameRow> MastersOfType(string imageType) =>
        _library.Query(new FrameQuery(imageType, null, null, null, null, 500, 0))
                .Where(f => string.Equals(f.ImageType, imageType, StringComparison.OrdinalIgnoreCase))
                .ToList();

    // LSPP-1: FindNearestDark / FindMatchingFlat / FindMatchingBias /
    // NormalizeFlat moved to CalibrationMath (pure static helpers).
    // CalibrationService now delegates so per-frame consumers
    // (LiveStackPreProcessor) and this batch path share one impl.

    private static string Sanitize(string s) {
        if (string.IsNullOrWhiteSpace(s)) return "Unknown";
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Replace(' ', '_');
    }

    private record MasterIndex {
        public List<FrameRow> Biases    { get; } = new();
        public List<FrameRow> Darks     { get; } = new();
        public List<FrameRow> Flats     { get; } = new();
        public List<FrameRow> DarkFlats { get; } = new();
    }
}

public record CalibrationProgress {
    public string JobId { get; init; } = "";
    public bool InProgress { get; init; }
    public int Done { get; init; }
    public int Total { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public string Stage { get; init; } = "";
    public string? Error { get; init; }
    // Absolute paths of the calibrated lights (WBPP orchestrator feeds these
    // straight into integration). Populated on completion.
    public List<string>? CalibratedPaths { get; init; }
}