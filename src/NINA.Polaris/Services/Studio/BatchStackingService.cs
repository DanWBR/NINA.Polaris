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
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;

namespace NINA.Polaris.Services.Studio;

/// <summary>
/// Stack N already-calibrated (or raw) light frames into a single
/// integrated master light. The offline counterpart of
/// LiveStackingService, same star-matching alignment primitives
/// (<see cref="StarDetector"/>, <see cref="StarMatcher"/>,
/// <see cref="ImageResampler"/>) but no streaming relay; everything
/// runs to completion in a background job and produces one FITS.
///
/// Pipeline per job:
///   1. <b>Detect</b>: read each input once, detect its stars, then drop
///      the pixels. Only the star lists (small) are retained, so this
///      phase holds ~one frame in RAM at a time.
///   2. Pick the reference frame (most detected stars — the most robust
///      target for affine fitting).
///   3. <b>Align + spill</b>: re-read each frame, match it to the
///      reference, resample onto the reference grid, and write the
///      aligned plane(s) to a temp file on disk. Frames whose transform
///      fits below the star-match threshold are dropped (still counted).
///   4. <b>Integrate (tiled)</b>: stream the spilled aligned planes back
///      in horizontal strips and reduce per-pixel across frames via the
///      chosen IntegrationMethod (Mean / Median / SigmaClippedMean).
///   5. Write {rig}/integrated/{target}/{filter}/master_light_*.fits
///      with NCOMBINE / EXPTOTAL / INTMETH / REJECT custom keywords.
///   6. Trigger a library rescan so the master shows up in the browser.
///
/// Memory model: the old implementation kept every aligned frame in RAM
/// for the per-pixel integration — O(N · W · H), tripled for OSC (debayer
/// to 3 planes), which pushed a 4 GB Pi past its limit on a 20-30 × 24 MP
/// OSC stack (~4 GB). Now the aligned frames are spilled to disk and the
/// integration streams them one strip at a time, so peak RAM is ~one
/// frame during alignment plus one tile (≈ N · tileRows · W) during
/// integration — flat regardless of frame count or sensor size. The cost
/// is N× a frame of temp disk and a second read of each input.
///
/// With a comet chosen, step 4 is <see cref="CometSeparation"/>: the stars and
/// the comet are stacked each in its own motion, and three masters come out,
/// both together and each alone.
/// </summary>
public class BatchStackingService {
    private readonly FrameLibraryService _library;
    private readonly ProfileService _profile;
    private readonly ILogger<BatchStackingService> _logger;
    // Optional: drives the pre-flight RAM guard. Null in unit tests that
    // construct the service directly — the guard then fails open.
    private readonly HostMetricsService? _metrics;
    private readonly CometEphemerisService? _comets;
    /// <summary>Solves the reference light, to know where the comet falls on it.
    /// Null without a solver; then the header has to say.</summary>
    internal Func<BaseImageData, Task<NINA.Polaris.Services.PlateSolveResult>>? SolveReference { get; set; }
    private readonly ConcurrentDictionary<string, IntegrationProgress> _jobs = new();

    // Tiled-integration RAM budget for the spilled aligned planes (same
    // reasoning as MasterFrameService). One plane is integrated at a time,
    // holding ~this many bytes of strip data across all N frames.
    private const long StripBudgetBytes = 96L * 1024 * 1024;

    public BatchStackingService(FrameLibraryService library, ProfileService profile,
                                ILogger<BatchStackingService> logger,
                                HostMetricsService? metrics = null,
                                CometEphemerisService? comets = null,
                                PlateSolveService? solver = null) {
        _library = library;
        _profile = profile;
        _logger = logger;
        _metrics = metrics;
        _comets = comets;
        if (solver != null) SolveReference = image => Solve(solver, image);
    }

    /// <summary>Currently-available system memory in bytes, or 0 when the
    /// metrics sampler hasn't produced a snapshot yet (guard fails open).</summary>
    private long AvailableBytes() {
        var s = _metrics?.Latest;
        if (s == null || s.MemoryTotalMB <= 0) return 0;
        return Math.Max(0, s.MemoryTotalMB - s.MemoryUsedMB) * 1024L * 1024L;
    }

    // UNIF-3a: switched FrameIds -> FramePaths; service opens FITS by
    // path and reads target/filter from headers directly. Decouples
    // from FrameLibrary SQLite cache.
    public record IntegrationRequest(
        List<string> FramePaths,
        string Method,
        // Drizzle: 1 = off (native-resolution resample + combine), 2/3 = drizzle
        // integrate onto a scale× finer grid. Pixfrac is the drop shrink (0,1].
        int DrizzleScale = 1,
        double DrizzlePixfrac = 1.0,
        // Working-folder override (WBPP orchestrator). null = per-rig
        // {rig}/integrated/ tree; set = the master light lands in {OutputDir}.
        string? OutputDir = null,
        // Follow this comet: one stack of the stars, one of the comet, and both
        // together. Always sigma-clipped and without drizzle.
        string? Comet = null);

    public string StartJob(IntegrationRequest req) {
        if (!Enum.TryParse<IntegrationMethod>(req.Method, true, out var method)) {
            method = IntegrationMethod.SigmaClippedMean;
        }
        int scale = Math.Clamp(req.DrizzleScale, 1, 3);
        if (!string.IsNullOrWhiteSpace(req.Comet)) {
            method = IntegrationMethod.SigmaClippedMean;
            scale = 1;
        }
        double pixfrac = Math.Clamp(req.DrizzlePixfrac, 0.1, 1.0);
        var jobId = Guid.NewGuid().ToString("N")[..8];
        _jobs[jobId] = new IntegrationProgress {
            JobId = jobId,
            InProgress = true,
            Total = req.FramePaths.Count,
            Stage = "queued"
        };
        _ = Task.Run(() => RunJob(jobId, req.FramePaths, method, scale, pixfrac, req.OutputDir, req.Comet));
        return jobId;
    }

    public IntegrationProgress? GetStatus(string jobId)
        => _jobs.TryGetValue(jobId, out var p) ? p : null;

    /// <summary>
    /// Recommend a drizzle scale for a set of frames by measuring the median
    /// star FWHM (px) on a small sample and combining it with the sub count.
    /// FWHM in pixels is the sampling measure drizzle cares about; the rig's
    /// pixel size / focal length aren't needed. Reads at most 5 frames.
    /// </summary>
    public DrizzleAdvisor.Advice AdviseDrizzle(IReadOnlyList<string> framePaths) {
        var hfrs = new List<double>();
        var detector = new StarDetector();
        int sampled = 0;
        foreach (var path in framePaths) {
            if (sampled >= 5) break;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            try {
                BaseImageData img;
                using (var fs = File.OpenRead(path)) img = FITSReader.Read(fs);
                ushort[] src = img.Data;
                var pat = img.Properties.BayerPattern;
                if (pat != NINA.Core.Enum.BayerPatternEnum.None) {
                    var ch = BayerDebayer.Bilinear(img.Data, img.Properties.Width, img.Properties.Height, pat);
                    src = BayerDebayer.ToLuminance(ch);
                }
                var stars = detector.Detect(src, img.Properties.Width, img.Properties.Height);
                foreach (var s in stars) if (s.HFR > 0) hfrs.Add(s.HFR);
                sampled++;
            } catch (Exception ex) {
                _logger.LogDebug(ex, "Drizzle advice: skipped {Path}", path);
            }
        }
        double medianFwhm = 0;
        if (hfrs.Count > 0) {
            hfrs.Sort();
            medianFwhm = DrizzleAdvisor.FwhmFromHfr(hfrs[hfrs.Count / 2]);
        }
        return DrizzleAdvisor.Recommend(medianFwhm, framePaths.Count);
    }

    private void RunJob(string jobId, IReadOnlyList<string> framePaths, IntegrationMethod method,
                        int drizzleScale = 1, double drizzlePixfrac = 1.0, string? outputDir = null,
                        string? cometName = null) {
        string? tempDir = null;
        try {
            // ---- Phase 1: detect stars (no pixels retained) ----------
            _jobs[jobId] = _jobs[jobId] with { Stage = "loading", Done = 0 };
            // Before anything slow: whether the comet can be followed at all.
            var follow = string.IsNullOrWhiteSpace(cometName) ? null : PrepareComet(cometName, framePaths);
            var detector = new StarDetector();
            var frames = new List<(string Path, List<DetectedStar> Stars, double Exposure, string Name)>(framePaths.Count);
            int? width = null, height = null;
            int bitDepth = 16;
            string target = "", filter = "";
            // OSC handling: when the frames are Bayered we debayer each one
            // to RGB and stack in colour. Registering/resampling the raw CFA
            // mosaic as mono blends adjacent R/G/B sites (bilinear) and the
            // master collapses to grey with a checkerboard. `pattern` is read
            // from the first frame's BAYERPAT; None => plain mono stacking.
            var pattern = NINA.Core.Enum.BayerPatternEnum.None;

            for (int i = 0; i < framePaths.Count; i++) {
                var path = framePaths[i];
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
                    _logger.LogWarning("Frame missing on disk, skipping: {Path}", path);
                    continue;
                }
                var frameName = Path.GetFileName(path);
                BaseImageData img;
                using (var fs = File.OpenRead(path)) img = FITSReader.Read(fs);
                if (width == null) {
                    width = img.Properties.Width;
                    height = img.Properties.Height;
                    bitDepth = img.Properties.BitDepth;
                    pattern = img.Properties.BayerPattern;
                    var t = img.MetaData.Target.Name;
                    target = string.IsNullOrEmpty(t) ? "Unknown" : t;
                    var f = img.MetaData.Exposure.Filter;
                    filter = string.IsNullOrEmpty(f) ? "L" : f;
                } else if (img.Properties.Width != width || img.Properties.Height != height) {
                    _logger.LogWarning("Frame {Name} size mismatch, skipping", frameName);
                    continue;
                }
                // Detect stars on luminance for OSC (so the matcher sees real
                // stars, not the CFA), on the raw buffer for mono.
                ushort[] starSrc = img.Data;
                if (pattern != NINA.Core.Enum.BayerPatternEnum.None) {
                    var ch = BayerDebayer.Bilinear(img.Data, img.Properties.Width, img.Properties.Height, pattern);
                    starSrc = BayerDebayer.ToLuminance(ch);
                }
                var stars = detector.Detect(starSrc, img.Properties.Width, img.Properties.Height);
                frames.Add((path, stars, img.MetaData.Exposure.ExposureTime, frameName));
                // img + starSrc fall out of scope here; nothing pins the pixel
                // buffers, so peak stays ~one frame through this phase.
                _jobs[jobId] = _jobs[jobId] with { Done = i + 1 };
            }

            if (frames.Count < 2)
                throw new InvalidOperationException("Need at least 2 valid frames to integrate.");

            // Pre-flight RAM guard now that dimensions + colour are known.
            {
                int guardPlanes = pattern == NINA.Core.Enum.BayerPatternEnum.None ? 1 : 3;
                long needBytes = StackMemoryGuard.EstimateLightBytes(
                    width!.Value, height!.Value, guardPlanes, StripBudgetBytes)
                    + (follow != null ? CometSeparation.WorkingBytes : 0);
                var (memOk, memMsg) = StackMemoryGuard.Check(
                    needBytes, AvailableBytes(), "integrate these lights");
                if (!memOk) {
                    _logger.LogWarning("Integration job {JobId} refused: {Msg}", jobId, memMsg);
                    _jobs[jobId] = _jobs[jobId] with {
                        InProgress = false, Stage = "error", Error = memMsg
                    };
                    return;
                }
            }

            // ---- Phase 2: pick reference, align + spill to disk -------
            // Reference = frame with the most detected stars (largest
            // catalogue for StarMatcher, most robust transforms). Reset Done
            // for this phase but leave Total on the input frame count so the
            // headline "done / total" stays anchored across the whole run.
            _jobs[jobId] = _jobs[jobId] with { Stage = "aligning", Done = 0 };
            var refIdx = 0;
            for (int i = 1; i < frames.Count; i++)
                if (frames[i].Stars.Count > frames[refIdx].Stars.Count) refIdx = i;
            var refStars = frames[refIdx].Stars;
            _logger.LogInformation("Integration job {Job}: reference frame {File} ({N} stars)",
                jobId, frames[refIdx].Name, refStars.Count);

            int W = width!.Value;
            int H = height!.Value;
            int planeSize = W * H;
            int nPlanes = pattern == NINA.Core.Enum.BayerPatternEnum.None ? 1 : 3;
            if (follow != null) {
                _jobs[jobId] = _jobs[jobId] with { Stage = "solving" };
                PlaceComet(follow, frames[refIdx].Path);
                _jobs[jobId] = _jobs[jobId] with { Stage = "aligning" };
            }

            // Debayer a raw buffer into colour planes (R,G,B) for OSC, or wrap
            // the mono buffer as a single plane. (Local function, hoisted so
            // both the drizzle branch and the default path below can call it.)
            ushort[][] PlanesOf(ushort[] data) {
                if (pattern == NINA.Core.Enum.BayerPatternEnum.None) return new[] { data };
                var ch = BayerDebayer.Bilinear(data, W, H, pattern);
                return new[] { ch.R, ch.G, ch.B };
            }

            // ---- Drizzle path (scale > 1) ---------------------------------
            // Forward-project each frame's pixels ("drops") onto a scale× finer
            // grid instead of resample + combine. Accumulators live in RAM
            // (drizzle's inherent cost); frames stream one at a time. No
            // per-pixel sigma rejection here (classic drizzle is a weighted
            // mean); use scale=1 for the sigma-clipped path.
            if (drizzleScale > 1) {
                int outWd = W * drizzleScale, outHd = H * drizzleScale;
                long accBytes = (long)nPlanes * outWd * outHd * 2 * sizeof(float);
                var (dOk, dMsg) = StackMemoryGuard.Check(accBytes, AvailableBytes(),
                    $"drizzle-integrate at {drizzleScale}x");
                if (!dOk) {
                    _logger.LogWarning("Drizzle job {JobId} refused: {Msg}", jobId, dMsg);
                    _jobs[jobId] = _jobs[jobId] with { InProgress = false, Stage = "error", Error = dMsg };
                    return;
                }
                _jobs[jobId] = _jobs[jobId] with { Stage = "drizzling", Done = 0, IntegrationPercent = 0 };

                var integ = new DrizzleIntegrator[nPlanes];
                for (int p = 0; p < nPlanes; p++)
                    integ[p] = new DrizzleIntegrator(W, H, drizzleScale, drizzlePixfrac);

                var dzKept = new List<string>(frames.Count);
                double dzExposure = 0; int dzDropped = 0; WcsInfo? dzWcs = null;
                for (int i = 0; i < frames.Count; i++) {
                    AffineTransform? t;
                    if (i == refIdx) { t = AffineTransform.Identity; }
                    else {
                        t = FrameRegistration.Register(refStars, frames[i].Stars, W, H);
                        if (t == null) {
                            _logger.LogWarning("Drop frame {File}: alignment failed", frames[i].Name);
                            dzDropped++;
                            _jobs[jobId] = _jobs[jobId] with { Done = i + 1, Dropped = dzDropped };
                            continue;
                        }
                    }
                    BaseImageData dimg;
                    using (var fs = File.OpenRead(frames[i].Path)) dimg = FITSReader.Read(fs);
                    if (i == refIdx) dzWcs = dimg.Properties.Wcs;
                    var dplanes = PlanesOf(dimg.Data);
                    for (int p = 0; p < nPlanes; p++) integ[p].AddFrame(dplanes[p], t);
                    dzKept.Add(frames[i].Name);
                    dzExposure += frames[i].Exposure;
                    _jobs[jobId] = _jobs[jobId] with {
                        Done = i + 1, Dropped = dzDropped,
                        IntegrationPercent = (int)((i + 1) * 100L / frames.Count)
                    };
                }
                int dzN = dzKept.Count;
                if (dzN < 2)
                    throw new InvalidOperationException($"Only {dzN} frame(s) survived alignment. Need ≥2.");

                long outPlaneSize = (long)outWd * outHd;
                var dzOut = new ushort[outPlaneSize * nPlanes];
                for (int p = 0; p < nPlanes; p++) {
                    var r = integ[p].Result();
                    Array.Copy(r, 0, dzOut, p * outPlaneSize, r.Length);
                }
                double emptyPct = integ[0].EmptyFraction() * 100;

                _jobs[jobId] = _jobs[jobId] with { Stage = "writing", IntegrationPercent = 100 };
                string dirD;
                if (!string.IsNullOrWhiteSpace(outputDir)) {
                    dirD = outputDir!;
                } else {
                    var rigNameD = _profile.ActiveEquipmentProfile?.Name ?? "Default";
                    var outRootD = _profile.Active.ImageOutputDir
                        ?? throw new InvalidOperationException("ImageOutputDir not set.");
                    dirD = Path.Combine(outRootD, Sanitize(rigNameD), "integrated",
                        Sanitize(target), Sanitize(filter));
                }
                Directory.CreateDirectory(dirD);
                var fileNameD =
                    $"master_light_{Sanitize(target)}_{Sanitize(filter)}_drz{drizzleScale}x_x{dzN}_{dzExposure:0}s.fits";
                var outPathD = Path.Combine(dirD, fileNameD);
                int copyD = 1;
                while (File.Exists(outPathD))
                    outPathD = Path.Combine(dirD,
                        Path.GetFileNameWithoutExtension(fileNameD) + $"_{copyD++}.fits");

                var propsD = new ImageProperties {
                    Width = outWd, Height = outHd, BitDepth = bitDepth,
                    Channels = nPlanes,
                    BayerPattern = NINA.Core.Enum.BayerPatternEnum.None,
                    IsBayered = false,
                    Wcs = dzWcs,
                };
                var metaD = new ImageMetaData {
                    CreationTime = DateTime.UtcNow,
                    Camera = new ImageMetaData.CameraInfo(),
                    Telescope = new ImageMetaData.TelescopeInfo(),
                    Observer = new ImageMetaData.ObserverInfo(),
                    Target = new ImageMetaData.TargetInfo { Name = target },
                    Exposure = new ImageMetaData.ExposureInfo {
                        ExposureTime = dzExposure, Filter = filter, ImageType = "MASTERLIGHT"
                    }
                };
                var masterD = new BaseImageData(dzOut, propsD, metaD);
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                var kwD = new List<KeyValuePair<string, string>> {
                    new("NCOMBINE", dzN.ToString()),
                    new("EXPTOTAL", dzExposure.ToString("0.##", ci)),
                    new("INTMETH",  "Drizzle"),
                    new("REJECT",   dzDropped.ToString()),
                    new("DRIZZLE",  "T"),
                    new("DRZSCALE", drizzleScale.ToString()),
                    new("DRZFRAC",  drizzlePixfrac.ToString("0.##", ci)),
                    new("DRZEMPTY", emptyPct.ToString("0.##", ci)),
                    new("STACKREF", dzKept.Count > 0 ? Path.GetFileName(dzKept[0]) : "")
                };
                FITSWriter.Write(masterD, outPathD, customKeywords: kwD);
                _logger.LogInformation(
                    "Drizzle job {Job}: {N}/{Total} frames at {S}x -> {Path} (empty {E:0.0}%)",
                    jobId, dzN, framePaths.Count, drizzleScale, outPathD, emptyPct);
                _ = Task.Run(() => _library.RescanAsync());
                _jobs[jobId] = _jobs[jobId] with {
                    InProgress = false, Stage = "done", OutputPath = outPathD,
                    Combined = dzN, Dropped = dzDropped, TotalExposureSec = dzExposure
                };
                return;
            }

            tempDir = Path.Combine(Path.GetTempPath(), $"polaris_stack_{jobId}");
            Directory.CreateDirectory(tempDir);
            // Reused full-plane byte buffer for the spill writes.
            var spillBytes = new byte[(long)planeSize * 2];

            var spilledPaths = new List<string[]>(frames.Count);   // [keptFrame][plane] -> temp path
            var keptNames = new List<string>(frames.Count);
            var keptPaths = new List<string>(frames.Count);
            double totalExposure = 0;
            int dropped = 0;
            // CCALB-0a: the reference frame's WCS (if plate-solved upstream).
            // Non-reference frames are resampled onto the reference's grid, so
            // the reference's WCS is correct for the integrated master.
            WcsInfo? refWcs = null;

            // Lights with different exposures go on the scale and the background
            // of the reference, and count by their noise. Otherwise the outlier
            // clipping takes the stars of the longer ones for outliers. A set with
            // one exposure is integrated as it is.
            bool mixed = frames.Any(f => LiveStackFrameNorm.ExposureScale(frames[refIdx].Exposure, f.Exposure) != 1);
            LiveStackFrameNorm.Stats? refStats = null;
            double refNoise = 0;
            int sameColour = nPlanes == 3 ? 2 : 1;
            if (mixed) {
                BaseImageData refImage;
                using (var fs = File.OpenRead(frames[refIdx].Path)) refImage = FITSReader.Read(fs);
                refStats = LiveStackFrameNorm.ForPlanes(PlanesOf(refImage.Data), W, H, nPlanes == 3 ? 1 : 0);
                refNoise = LiveStackFrameNorm.LocalNoise(refImage.Data, W, H, sameColour);
                _logger.LogInformation("Integration job {Job}: the lights have different exposures, so they are scaled to {Exp:0.##} s",
                    jobId, frames[refIdx].Exposure);
            }
            var weights = new List<double>(frames.Count);
            // The weight comes from the light as it is on disk, because aligning it
            // smooths the noise.
            double MatchExposure(ushort[][] planes, ushort[] light, double seconds) {
                if (refStats == null) return 1;
                var st = LiveStackFrameNorm.ForPlanes(planes, W, H, nPlanes == 3 ? 1 : 0);
                double scale = LiveStackFrameNorm.ExposureScale(frames[refIdx].Exposure, seconds);
                double saturated = scale < 1 ? LiveStackFrameNorm.SaturationLevel(bitDepth) : 0;
                for (int p = 0; p < planes.Length; p++) {
                    var plane = planes[p];
                    double offset = st.Background[p] * scale - refStats.Background[p];
                    Parallel.For(0, H, y => LiveStackFrameNorm.ScaleRow(plane.AsSpan(y * W, W), scale, offset, saturated));
                }
                return LiveStackFrameNorm.Weight(refNoise, LiveStackFrameNorm.LocalNoise(light, W, H, sameColour) * scale, 0, 0, scale);
            }

            // (PlanesOf is declared once above so both the drizzle branch and
            // this default path share it.)

            // Spill one frame's aligned plane(s) to temp raw files (host-order
            // ushort, no header — same process reads them back). Returns the
            // per-plane paths.
            void Spill(int keptIndex, ushort[][] planes) {
                var paths = new string[planes.Length];
                for (int p = 0; p < planes.Length; p++) {
                    paths[p] = Path.Combine(tempDir!, $"f{keptIndex}_p{p}.raw");
                    int n = planes[p].Length * 2;
                    Buffer.BlockCopy(planes[p], 0, spillBytes, 0, n);
                    using var fs = File.Create(paths[p]);
                    fs.Write(spillBytes, 0, n);
                }
                spilledPaths.Add(paths);
            }

            for (int i = 0; i < frames.Count; i++) {
                BaseImageData img;
                using (var fs = File.OpenRead(frames[i].Path)) img = FITSReader.Read(fs);

                if (i == refIdx) {
                    // Reference goes in untouched (debayered, not resampled).
                    refWcs = img.Properties.Wcs;
                    Spill(spilledPaths.Count, PlanesOf(img.Data));
                    weights.Add(1);
                    keptNames.Add(frames[i].Name);
                    keptPaths.Add(frames[i].Path);
                    totalExposure += frames[i].Exposure;
                } else {
                    var transform = FrameRegistration.Register(refStars, frames[i].Stars, W, H);
                    if (transform == null) {
                        _logger.LogWarning("Drop frame {File}: alignment failed", frames[i].Name);
                        dropped++;
                    } else {
                        // Pre-resample alignment-quality probe: project every
                        // current-frame star through the transform and find
                        // its nearest reference star. Median residual >2px
                        // means the transform smears the master and ASTAP will
                        // fail to match quads even with healthy star counts.
                        var residual = MedianAlignmentResidualPx(refStars, frames[i].Stars, transform);
                        if (residual > 2.0) {
                            _logger.LogWarning(
                                "Frame {File}: alignment residual median {Residual:F2}px " +
                                "exceeds 2px (transform: M00={M00:F3} M01={M01:F3} " +
                                "M10={M10:F3} M11={M11:F3} Tx={Tx:F1} Ty={Ty:F1}); " +
                                "expect smearing in the integrated master.",
                                frames[i].Name, residual,
                                transform.M00, transform.M01, transform.M10, transform.M11,
                                transform.Tx, transform.Ty);
                        } else {
                            _logger.LogDebug(
                                "Frame {File}: aligned, residual median {Residual:F2}px " +
                                "(Tx={Tx:F1}, Ty={Ty:F1})",
                                frames[i].Name, residual, transform.Tx, transform.Ty);
                        }

                        // Resample EACH colour plane with the same transform
                        // (the transform came from luminance star matching).
                        var srcPlanes = PlanesOf(img.Data);
                        var resampled = new ushort[srcPlanes.Length][];
                        for (int p = 0; p < srcPlanes.Length; p++)
                            resampled[p] = ImageResampler.ApplyTransform(srcPlanes[p], W, H, transform);
                        weights.Add(MatchExposure(resampled, img.Data, frames[i].Exposure));
                        Spill(spilledPaths.Count, resampled);
                        keptNames.Add(frames[i].Name);
                        keptPaths.Add(frames[i].Path);
                        totalExposure += frames[i].Exposure;
                    }
                }
                _jobs[jobId] = _jobs[jobId] with { Done = i + 1, Dropped = dropped };
            }

            if (spilledPaths.Count < 2)
                throw new InvalidOperationException(
                    $"Only {spilledPaths.Count} frame(s) survived alignment. Need ≥2.");

            // ---- Phase 3: tiled per-pixel integration from spills -----
            // Stream the spilled aligned planes back in horizontal strips,
            // one plane at a time, and reduce across frames per pixel. Peak
            // RAM is N · tileRows · W (one tile of every frame), not the
            // whole N · W · H · nPlanes the old in-memory path needed.
            _jobs[jobId] = _jobs[jobId] with {
                Stage = "integrating",
                Done = spilledPaths.Count,
                IntegrationPercent = 0,
            };
            int N = spilledPaths.Count;
            var output = new ushort[(long)planeSize * nPlanes];
            var (dir, stem) = MasterPlace(outputDir, target, filter, N, totalExposure);
            if (follow != null) {
                StackComet(jobId, follow, spilledPaths, keptPaths, weights, refStars, W, H, output,
                    (suffix, extra) => {
                        var path = Path.Combine(dir, stem + suffix + ".fits");
                        WriteMaster(path, output, W, H, nPlanes, bitDepth, follow.Wcs, target, filter,
                            N, totalExposure, method, dropped, keptNames, extra);
                        return path;
                    });
                _logger.LogInformation("Integration job {Job}: {N}/{Total} frames stacked on the stars and on {Comet} -> {Path}",
                    jobId, N, framePaths.Count, follow.Comet.Name, _jobs[jobId].OutputPath);
                _ = Task.Run(() => _library.RescanAsync());
                _jobs[jobId] = _jobs[jobId] with {
                    InProgress = false, Stage = "done", Combined = N, Dropped = dropped, TotalExposureSec = totalExposure
                };
                return;
            }
            int tileRows = (int)Math.Clamp(
                StripBudgetBytes / Math.Max(1, (long)N * W * 4), 1, H);
            var strips = new ushort[N][];
            for (int k = 0; k < N; k++) strips[k] = new ushort[(long)tileRows * W];
            var stripBytes = new byte[(long)tileRows * W * 2];

            int rowsDone = 0;
            int lastReportedPct = 0;
            int totalRows = nPlanes * H;
            for (int pl = 0; pl < nPlanes; pl++) {
                int planeOff = pl * planeSize;
                var fsArr = new FileStream[N];
                try {
                    for (int k = 0; k < N; k++)
                        fsArr[k] = File.OpenRead(spilledPaths[k][pl]);

                    for (int tileStart = 0; tileStart < H; tileStart += tileRows) {
                        int rows = Math.Min(tileRows, H - tileStart);
                        for (int k = 0; k < N; k++)
                            ReadRawStrip(fsArr[k], tileStart, rows, W, stripBytes, strips[k]);

                        int baseOff = tileStart * W;
                        Parallel.For(0, rows, () => (Values: new ushort[N], Weights: new double[N]), (ly, _, local) => {
                            var (scratch, weigh) = local;
                            int localOff = ly * W;
                            int outRowOff = planeOff + baseOff + localOff;
                            for (int x = 0; x < W; x++) {
                                int sidx = localOff + x;
                                int valid = 0;
                                // Skip pixels whose value is 0 — ImageResampler
                                // marks off-canvas regions as 0 after the affine
                                // shift, and averaging them in drags the edges.
                                for (int k = 0; k < N; k++) {
                                    var v = strips[k][sidx];
                                    if (v > 0) { weigh[valid] = weights[k]; scratch[valid++] = v; }
                                }
                                if (valid == 0) {
                                    output[outRowOff + x] = 0;
                                } else {
                                    var slice = ((ReadOnlySpan<ushort>)scratch)[..valid];
                                    output[outRowOff + x] = mixed && method != IntegrationMethod.Median
                                        ? IntegrationMath.WeightedMean(slice, weigh.AsSpan(0, valid), method == IntegrationMethod.SigmaClippedMean)
                                        : method switch {
                                        IntegrationMethod.Mean   => IntegrationMath.Mean(slice),
                                        IntegrationMethod.Median => IntegrationMath.Median(slice),
                                        IntegrationMethod.SigmaClippedMean
                                                                 => IntegrationMath.SigmaClippedMean(slice),
                                        _                        => IntegrationMath.Mean(slice)
                                    };
                                }
                            }
                            var done = System.Threading.Interlocked.Increment(ref rowsDone);
                            int pct = (int)(done * 100L / totalRows);
                            if (pct != lastReportedPct) {
                                lastReportedPct = pct;
                                _jobs[jobId] = _jobs[jobId] with { IntegrationPercent = pct };
                            }
                            return local;
                        }, _ => { });
                    }
                } finally {
                    for (int k = 0; k < N; k++) fsArr[k]?.Dispose();
                }
            }
            _jobs[jobId] = _jobs[jobId] with { IntegrationPercent = 100 };

            // ---- Phase 4: write integrated master FITS -------------
            _jobs[jobId] = _jobs[jobId] with { Stage = "writing" };

            var outPath = Path.Combine(dir, stem + ".fits");
            WriteMaster(outPath, output, W, H, nPlanes, bitDepth, refWcs, target, filter,
                N, totalExposure, method, dropped, keptNames);

            _logger.LogInformation(
                "Integration job {Job}: {N}/{Total} frames stacked → {Path}",
                jobId, N, framePaths.Count, outPath);

            _ = Task.Run(() => _library.RescanAsync());

            _jobs[jobId] = _jobs[jobId] with {
                InProgress = false,
                Stage = "done",
                OutputPath = outPath,
                Combined = N,
                Dropped = dropped,
                TotalExposureSec = totalExposure
            };
        } catch (Exception ex) {
            _logger.LogError(ex, "Integration job {JobId} failed", jobId);
            _jobs[jobId] = _jobs[jobId] with {
                InProgress = false,
                Stage = "error",
                Error = ex.Message
            };
        } finally {
            // Best-effort cleanup of the spilled aligned-frame temp files.
            if (tempDir != null && Directory.Exists(tempDir)) {
                try { Directory.Delete(tempDir, recursive: true); }
                catch (Exception ex) { _logger.LogDebug(ex, "Temp cleanup failed for {Dir}", tempDir); }
            }
        }
    }

    /// <summary>Folder and name (without extension) of the master, one that
    /// isn't taken yet.</summary>
    private (string Dir, string Stem) MasterPlace(string? outputDir, string target, string filter, int n, double exposure) {
        // Working-folder override (WBPP orchestrator) drops the master light
        // straight into {outputDir}; otherwise the per-rig integrated tree.
        string dir;
        if (!string.IsNullOrWhiteSpace(outputDir)) {
            dir = outputDir!;
        } else {
            var rigName = _profile.ActiveEquipmentProfile?.Name ?? "Default";
            var outRoot = _profile.Active.ImageOutputDir
                ?? throw new InvalidOperationException("ImageOutputDir not set.");
            dir = Path.Combine(outRoot, Sanitize(rigName), "integrated", Sanitize(target), Sanitize(filter));
        }
        Directory.CreateDirectory(dir);
        var name = $"master_light_{Sanitize(target)}_{Sanitize(filter)}_x{n}_{exposure:0}s";
        var stem = name;
        for (int copy = 1; new[] { "", BothSuffix, StarsSuffix, CometSuffix }.Any(s => File.Exists(Path.Combine(dir, stem + s + ".fits"))); copy++)
            stem = $"{name}_{copy}";
        return (dir, stem);
    }

    private static void WriteMaster(string path, ushort[] data, int width, int height, int planes, int bitDepth,
            WcsInfo? wcs, string target, string filter, int n, double exposure, IntegrationMethod method,
            int dropped, List<string> names, IEnumerable<KeyValuePair<string, string>>? extra = null) {
        var props = new ImageProperties {
            Width = width, Height = height, BitDepth = bitDepth,
            // Debayered RGB output (3 channels) for OSC, or mono (1).
            // Either way it is no longer a CFA mosaic.
            Channels = planes,
            BayerPattern = NINA.Core.Enum.BayerPatternEnum.None,
            IsBayered = false,
            Wcs = wcs,
        };
        // Flag as MASTERLIGHT and stamp the integration metadata via
        // custom keywords. Build a synthetic exposure that records the
        // *total* time so downstream tools display "X hours".
        var meta = new ImageMetaData {
            CreationTime = DateTime.UtcNow,
            Camera   = new ImageMetaData.CameraInfo(),
            Telescope = new ImageMetaData.TelescopeInfo(),
            Observer = new ImageMetaData.ObserverInfo(),
            Target   = new ImageMetaData.TargetInfo { Name = target },
            Exposure = new ImageMetaData.ExposureInfo {
                ExposureTime = exposure,
                Filter       = filter,
                ImageType    = "MASTERLIGHT"
            }
        };
        var customKeywords = new List<KeyValuePair<string, string>> {
            new("NCOMBINE", n.ToString()),
            new("EXPTOTAL", exposure.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)),
            new("INTMETH",  method.ToString()),
            new("REJECT",   dropped.ToString()),
            new("STACKREF", names.Count > 0 ? Path.GetFileName(names[0]) : "")
        };
        if (extra != null) customKeywords.AddRange(extra);
        FITSWriter.Write(new BaseImageData(data, props, meta), path, customKeywords: customKeywords);
    }

    // ---- following a comet ----

    internal const string BothSuffix = "_comet", StarsSuffix = "_comet_stars", CometSuffix = "_comet_only";

    private sealed class CometJob {
        public required CometElements Comet { get; init; }
        public required CometSite? Site { get; init; }
        /// <summary>The middle of every light's exposure.</summary>
        public required Dictionary<string, DateTime> Middle { get; init; }
        /// <summary>Of the reference light, once it is known.</summary>
        public WcsInfo? Wcs { get; set; }
        /// <summary>How far the comet may be from where the WCS puts it.</summary>
        public double SearchRadius { get; set; }
        public DateTime Start, End;
        /// <summary>The comet goes in the result where it was halfway.</summary>
        public DateTime Halfway => Start + (End - Start) / 2;
    }

    // From the headers alone: which comet, and when each light was exposed.
    private CometJob PrepareComet(string name, IReadOnlyList<string> paths) {
        var comet = _comets?.Find(name, 1).FirstOrDefault()
            ?? throw new InvalidOperationException($"{name} isn't in the comet list.");
        var middle = new Dictionary<string, DateTime>();
        var lights = new List<(DateTime, double)>();
        CometSite? site = null;
        foreach (var path in paths) {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            using var fs = File.OpenRead(path);
            var headers = FITSReader.ReadHeadersOnly(fs);
            var when = CometLights.Middle(headers) ?? throw new InvalidOperationException(
                $"{Path.GetFileName(path)} doesn't have the time it was taken (DATE-OBS), so the comet can't be followed.");
            middle[path] = when;
            lights.Add((when, CometLights.Number(headers, "EXPTIME", 0)));
            site ??= CometLights.Site(headers);
        }
        if (lights.Count == 0) throw new InvalidOperationException("Need at least 2 valid frames to integrate.");
        if (!CometLights.TimesArePossible(lights)) throw new InvalidOperationException(
            "These lights have the time they were calibrated instead of the time they were taken, so the comet can't be followed. Calibrate them again.");
        site ??= _profile.Active is { } p && (p.Latitude != 0 || p.Longitude != 0) ? new CometSite(p.Latitude, p.Longitude, p.Altitude) : null;
        return new CometJob { Comet = comet, Site = site, Middle = middle, Start = lights.Min(l => l.Item1), End = lights.Max(l => l.Item1) };
    }

    // The orientation of the reference light: solved, or else from its header,
    // which has where the mount believed it pointed.
    private void PlaceComet(CometJob job, string reference) {
        BaseImageData image;
        Dictionary<string, FITSHeaderCard> headers;
        using (var fs = File.OpenRead(reference)) headers = FITSReader.ReadHeadersOnly(fs);
        using (var fs = File.OpenRead(reference)) image = FITSReader.Read(fs);
        int w = image.Properties.Width, h = image.Properties.Height;
        string? why = null;
        double arcsec = 0;
        if (SolveReference != null) {
            var r = SolveReference(image).GetAwaiter().GetResult();
            if (r.Success) {
                job.Wcs = r.HasCdMatrix
                    ? WcsHeaders.FromCdMatrix(r.RaHours * 15, r.DecDeg, r.CrPix1, r.CrPix2,
                        r.CD11!.Value, r.CD12!.Value, r.CD21!.Value, r.CD22!.Value, w, h)
                    : r.ScaleArcsecPerPixel > 0
                        ? WcsHeaders.FromSolveResult(r.RaHours * 15, r.DecDeg, r.ScaleArcsecPerPixel, r.RotationDeg, w, h) : null;
                arcsec = 90;
            } else why = r.Error;
        }
        if (job.Wcs == null) {
            job.Wcs = image.Properties.Wcs ?? CometLights.Pointing(headers, w, h);
            arcsec = 600;
            if (why != null) _logger.LogWarning("Comet stacking: the plate solve failed ({Why}), so the position in the header is used", why);
        }
        double det = job.Wcs == null ? 0 : job.Wcs.CD11 * job.Wcs.CD22 - job.Wcs.CD12 * job.Wcs.CD21;
        if (job.Wcs == null || !double.IsFinite(det) || det == 0) throw new InvalidOperationException(why == null
            ? "To follow a comet, Polaris has to plate-solve one of the lights, and there is no plate solver."
            : "To follow a comet, Polaris has to plate-solve one of the lights, and the solve failed: " + why);
        job.SearchRadius = arcsec / (Math.Sqrt(Math.Abs(det)) * 3600);
        var at = Position(job, job.Halfway);
        if (!(at.X > -job.SearchRadius && at.Y > -job.SearchRadius && at.X < w + job.SearchRadius && at.Y < h + job.SearchRadius))
            throw new InvalidOperationException($"{job.Comet.Name} isn't in the field of these lights.");
        var (speed, pa) = _comets!.Motion(job.Comet, job.Halfway, job.Site);
        _logger.LogInformation("Comet stacking: {Comet} at {X:F0},{Y:F0} in {Reference}, {Speed:F2}\"/min towards {Pa:F0} degrees",
            job.Comet.Name, at.X, at.Y, Path.GetFileName(reference), speed, pa);
    }

    // 0-based pixels of the reference light.
    private (double X, double Y) Position(CometJob job, DateTime when) {
        var p = _comets!.Compute(job.Comet, when, job.Site);
        var (x, y) = job.Wcs!.RaDecToPixel(p.RaHours * 15, p.DecDeg);
        return (x - 1, y - 1);
    }

    private void StackComet(string jobId, CometJob job, List<string[]> spilled, List<string> paths,
            List<double> weights, List<DetectedStar> stars, int w, int h, ushort[] output,
            Func<string, IEnumerable<KeyValuePair<string, string>>?, string> write) {
        int planes = spilled[0].Length;
        var files = new Microsoft.Win32.SafeHandles.SafeFileHandle[spilled.Count, planes];
        try {
            for (int k = 0; k < spilled.Count; k++)
                for (int p = 0; p < planes; p++) files[k, p] = File.OpenHandle(spilled[k][p]);
            void Read(int light, int plane, int x, int y, Span<ushort> dest) {
                var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(dest);
                long at = ((long)y * w + x) * sizeof(ushort);
                while (bytes.Length > 0) {
                    int got = RandomAccess.Read(files[light, plane], bytes, at);
                    if (got == 0) throw new EndOfStreamException("Spilled frame truncated.");
                    bytes = bytes[got..];
                    at += got;
                }
            }
            var origin = Position(job, job.Halfway);
            var split = new CometSeparation(new CometSeparation.Input(w, h, planes, Read,
                    paths.Select(p => Position(job, job.Middle[p])).ToArray(), origin, job.SearchRadius, weights, stars),
                (stage, percent) => _jobs[jobId] = _jobs[jobId] with { Stage = stage, IntegrationPercent = percent });
            split.Run();
            for (int p = 0; p < planes; p++) split.Stars(p, output, p * w * h);

            _jobs[jobId] = _jobs[jobId] with { Stage = "writing", IntegrationPercent = 100 };
            if (!split.Found) {
                _logger.LogWarning("Comet stacking: {Comet} isn't visible at {X:F0},{Y:F0} (signal {S:F1}), so only the stars were stacked",
                    job.Comet.Name, origin.X, origin.Y, split.Signal);
                _jobs[jobId] = _jobs[jobId] with { OutputPath = write("", null),
                    Note = $"{job.Comet.Name} isn't visible in these lights, so only the stars were stacked." };
                return;
            }
            _logger.LogInformation("Comet stacking: nucleus of {Comet} at {X:F0},{Y:F0}, {Off:F0} px from where it was expected, signal {S:F0}",
                job.Comet.Name, split.Nucleus.X, split.Nucleus.Y,
                Math.Sqrt(Math.Pow(split.Nucleus.X - origin.X, 2) + Math.Pow(split.Nucleus.Y - origin.Y, 2)), split.Signal);

            // The comet is where its orbit says, so what is off is the WCS.
            job.Wcs!.RefPixelX += split.Nucleus.X - origin.X;
            job.Wcs.RefPixelY += split.Nucleus.Y - origin.Y;

            var ci = System.Globalization.CultureInfo.InvariantCulture;
            KeyValuePair<string, string>[] Cards(string layer) => [
                new("COMET", job.Comet.Name), new("COMLAYER", layer),
                // Where the nucleus is (FITS pixels), and when it was there.
                new("COMETX", (split.Nucleus.X + 1).ToString("0.#", ci)), new("COMETY", (split.Nucleus.Y + 1).ToString("0.#", ci)),
                new("COMETUTC", job.Halfway.ToString("yyyy-MM-ddTHH:mm:ss", ci)) ];
            // One buffer for the three: they differ only in the comet.
            var starsOnly = write(StarsSuffix, Cards("stars"));
            for (int p = 0; p < planes; p++) split.AddComet(p, output.AsSpan(p * w * h, w * h));
            var both = write(BothSuffix, Cards("stars and comet"));
            for (int p = 0; p < planes; p++) {
                var plane = output.AsSpan(p * w * h, w * h);
                plane.Fill(split.Level(p));
                split.AddComet(p, plane);
            }
            _jobs[jobId] = _jobs[jobId] with { OutputPath = both, StarsPath = starsOnly, CometPath = write(CometSuffix, Cards("comet")) };
        } finally {
            foreach (var f in files) f?.Dispose();
        }
    }

    private async Task<NINA.Polaris.Services.PlateSolveResult> Solve(PlateSolveService solver, BaseImageData image) {
        if (!solver.IsAvailable) return NINA.Polaris.Services.PlateSolveResult.Failed("No plate solver configured / installed.");
        // A copy, so that a solver that writes next to the file leaves the
        // library alone.
        var file = Path.Combine(Path.GetTempPath(), $"polaris_comet_{Guid.NewGuid():N}.fits");
        try {
            var meta = image.MetaData;
            double focal = meta.Telescope.FocalLength > 0 ? meta.Telescope.FocalLength : _profile.ActiveEquipmentProfile?.FocalLengthMm ?? 0;
            PlateSolving.PlateSolveHints.StampFocalLength(image, focal);
            FITSWriter.Write(image, file);
            var options = new PlateSolveOptions {
                FromDisk = true,
                HintRa = meta.Telescope.HasCoordinates ? meta.Telescope.RightAscension : null,
                HintDec = meta.Telescope.HasCoordinates ? meta.Telescope.Declination : null,
                SearchRadiusDeg = _profile.Active.PlateSolveSearchRadiusDeg
            };
            PlateSolving.PlateSolveHints.Apply(options, PlateSolving.PlateSolveHints.From(focal,
                meta.Camera.PixelSizeY * Math.Max(1, (int)meta.Camera.BinY), image.Properties.Height, 0));
            return await solver.SolveAsync(file, options);
        } catch (Exception ex) {
            return NINA.Polaris.Services.PlateSolveResult.Failed(ex.Message);
        } finally {
            try { File.Delete(file); } catch { /* the temp folder is cleaned anyway */ }
        }
    }

    /// <summary>Read <paramref name="rows"/> rows starting at
    /// <paramref name="startRow"/> from a raw host-order ushort spill file
    /// into <paramref name="dest"/>. <paramref name="byteScratch"/> must be
    /// at least <c>rows * w * 2</c> bytes.</summary>
    private static void ReadRawStrip(FileStream fs, int startRow, int rows, int w,
                                     byte[] byteScratch, ushort[] dest) {
        long byteOffset = (long)startRow * w * 2;
        fs.Seek(byteOffset, SeekOrigin.Begin);
        int n = rows * w * 2;
        int total = 0;
        while (total < n) {
            int r = fs.Read(byteScratch, total, n - total);
            if (r == 0) throw new EndOfStreamException("Spilled frame truncated.");
            total += r;
        }
        Buffer.BlockCopy(byteScratch, 0, dest, 0, n);
    }

    /// <summary>
    /// Median nearest-neighbor residual (in reference-pixel space)
    /// after applying the transform to every current-frame star.
    /// Used as a post-fit alignment-quality probe in the integration
    /// log: small values mean the affine truly maps cur → ref, large
    /// values mean the matcher locked onto a wrong-but-plausible
    /// transform and the master will smear.
    /// </summary>
    private static double MedianAlignmentResidualPx(
            IReadOnlyList<DetectedStar> refStars,
            IReadOnlyList<DetectedStar> curStars,
            AffineTransform transform) {
        if (refStars.Count == 0 || curStars.Count == 0) return double.NaN;
        // PERF #366: index the reference stars in a spatial grid so each
        // projected current star finds its nearest by scanning nearby cells
        // (expanding-ring search returns the exact global nearest), instead
        // of an O(cur * ref) brute-force scan per frame.
        var refGrid = new SpatialGrid<byte>(8.0);
        foreach (var rs in refStars) refGrid.Add(rs.X, rs.Y, 0);
        var residuals = new List<double>(curStars.Count);
        foreach (var cs in curStars) {
            var (tx, ty) = transform.Apply(cs.X, cs.Y);
            if (refGrid.TryNearest(tx, ty, double.PositiveInfinity, out _, out double best2))
                residuals.Add(Math.Sqrt(best2));
        }
        if (residuals.Count == 0) return double.NaN;
        residuals.Sort();
        return residuals[residuals.Count / 2];
    }

    private static string Sanitize(string s) {
        if (string.IsNullOrWhiteSpace(s)) return "Unknown";
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Replace(' ', '_');
    }
}

public record IntegrationProgress {
    public string JobId { get; init; } = "";
    public bool InProgress { get; init; }

    // Frame-count progress. Done counts inputs the current phase has
    // touched; Total is pinned to the input frame count for the
    // entire job so the UI's "done / total" reads sensibly all the
    // way through (loading 5/20, aligning 14/20, integrating 20/20,
    // done 20/20). Don't shove image-height or any other denominator
    // into Total — fold sub-phase progress into IntegrationPercent
    // instead.
    public int Done { get; init; }
    public int Total { get; init; }

    // 0..100 progress through the integration phase's per-row sweep.
    // Reads 0 outside the integrating stage, climbs to 100 at the
    // start of the writing stage, stays at 100 thereafter.
    public int IntegrationPercent { get; init; }

    public int Combined { get; init; }
    public int Dropped { get; init; }
    public double TotalExposureSec { get; init; }
    public string Stage { get; init; } = "";
    public string? Error { get; init; }
    public string? OutputPath { get; init; }
    // With a comet: OutputPath has the stars and the comet, these have one each.
    public string? StarsPath { get; init; }
    public string? CometPath { get; init; }
    // Something the user should know about a job that did finish.
    public string? Note { get; init; }
}
