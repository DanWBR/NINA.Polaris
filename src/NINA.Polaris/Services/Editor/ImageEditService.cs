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
using NINA.Core.Enum;
using NINA.Image.Editor;
using NINA.Image.FileFormat.FITS;
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using SkiaSharp;

namespace NINA.Polaris.Services.Editor;

/// <summary>
/// Server-side editor pipeline + session cache. The Lightroom-style editor
/// on the front-end opens a frame once (decode + auto-stretch to an 8-bit
/// working buffer), then sends many edit-preview requests against the same
/// session as the user drags sliders. We hold the working buffer in memory
/// so each preview only pays for the cheap byte[] → EditPipeline.Apply →
/// JPEG encode, never re-decodes the source.
///
/// Why 8-bit working buffer (not full ushort): the user is already in
/// "viewing" space, the FITS has been auto-stretched into a displayable
/// tone range before they entered the editor. Lightroom's sliders feel the
/// way they do because they operate on display-referenced pixels, not
/// scene-referred radiance. This also makes the WASM version (ED-6)
/// drop-in identical, same EditPipeline, same byte[] in/out.
///
/// Sessions auto-evict after 30 min idle. A background reaper task runs
/// every 5 min, keeps the cache from holding gigabytes of decoded masters
/// across an overnight session.
/// </summary>
public class ImageEditService : IDisposable {
    private readonly ILogger<ImageEditService> _logger;
    private readonly ProfileService _profile;
    private readonly NINA.Image.Gpu.IGpuCompute _gpu;
    private readonly ConcurrentDictionary<string, EditSession> _sessions = new();
    private readonly Timer _reaper;
    private static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromMinutes(30);

    public ImageEditService(ProfileService profile, ILogger<ImageEditService> logger,
                            NINA.Image.Gpu.IGpuCompute? gpu = null) {
        _profile = profile;
        _logger = logger;
        // GPU offload for the editor blur (clarity/texture/sharpen); CPU otherwise.
        _gpu = gpu ?? new NINA.Image.Gpu.CpuGpuCompute();
        _reaper = new Timer(_ => Reap(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// Open a source file. Decodes via the appropriate reader, applies an
    /// initial auto-stretch (so the 8-bit working buffer is in displayable
    /// tone space), and returns the session id + dimensions.
    /// </summary>
    public Task<EditSessionInfo?> LoadAsync(string path, CancellationToken ct = default)
        => Task.Run<EditSessionInfo?>(() => LoadSync(path), ct);

    /// <summary>
    /// Apply <paramref name="edits"/> to the cached working buffer and
    /// return an encoded preview JPEG. <paramref name="maxDim"/> caps the
    /// long side so slider drags stay snappy on big masters; pass 0 to
    /// render at full resolution.
    /// </summary>
    /// <param name="showMask">Tint the covered area instead of only applying
    /// the mask there, so the operator can see the coverage. Preview only: an
    /// export is the picture, not a diagnostic of it.</param>
    public Task<byte[]?> RenderPreviewAsync(string sessionId, EditParams edits,
                                            int maxDim = 1600, int quality = 85,
                                            bool showMask = false,
                                            CancellationToken ct = default)
        => Task.Run<byte[]?>(() => RenderPreviewSync(sessionId, edits, maxDim, quality, showMask), ct);

    /// <summary>
    /// Apply <paramref name="edits"/> then compute a 256-bin histogram per
    /// channel. Returns a flat int[] of length 256 (mono) or 768 (RGB
    /// interleaved by R/G/B blocks).
    /// </summary>
    public Task<int[]?> ComputeHistogramAsync(string sessionId, EditParams edits,
                                               CancellationToken ct = default)
        => Task.Run<int[]?>(() => HistogramSync(sessionId, edits), ct);

    /// <summary>
    /// Full-resolution export, applies edits + crop/resize, encodes to
    /// the requested format and writes the file. Returns the absolute path
    /// of the written file (or null on failure).
    /// </summary>
    public Task<string?> ExportAsync(ExportRequest req, CancellationToken ct = default)
        => Task.Run<string?>(() => ExportSync(req), ct);

    /// <summary>Release a session early. Idempotent.</summary>
    public void Release(string sessionId) {
        if (_sessions.TryRemove(sessionId, out var s)) {
            s.Dispose();
        }
    }

    public IReadOnlyList<EditSessionInfo> ActiveSessions() {
        return _sessions.Values
            .Select(s => new EditSessionInfo(s.Id, s.SourcePath, s.Width, s.Height, s.Channels))
            .ToList();
    }

    /// <summary>
    /// ED-6: hand out the decoded working buffer for the WASM dispatch.
    /// Returns null if the session id isn't known (caller treats that
    /// as "fall back to server-mode"). Caller is responsible for
    /// streaming the byte[] back to the browser with appropriate
    /// content-type + dimension headers.
    /// </summary>
    public (byte[] data, int w, int h, int channels)? GetWorkingBuffer(
            string sessionId, EditParams? edits = null) {
        if (!_sessions.TryGetValue(sessionId, out var s)) return null;
        s.Touch();
        // The 8-bit working buffer is the linear source run through the
        // Stretch stage (GetStretched returns a fresh copy, so mutating it
        // can't corrupt the session). WASM picks up here and runs the rest
        // of the pipeline locally; re-fetching with a new Stretch re-stretches.
        var data = s.GetStretched(edits ?? EditParams.Defaults);
        return (data, s.Width, s.Height, s.Channels);
    }

    /// <summary>
    /// Histogram of the LINEAR source + the auto-stretch black/mid/white. The
    /// editor draws this as a stable reference so the stretch handles sit on
    /// the same scale as StretchParams and don't jump when the stretch is
    /// re-applied. Null when the session id is unknown.
    /// </summary>
    public (int[] hist, double autoBlack, double autoMid, double autoWhite)? GetLinearHistogram(
            string sessionId) {
        if (!_sessions.TryGetValue(sessionId, out var s)) return null;
        s.Touch();
        var r = s.GetLinearHistogram();
        return (r.Hist, r.AutoBlack, r.AutoMid, r.AutoWhite);
    }

    // ─── load ────────────────────────────────────────────────────────

    private EditSessionInfo? LoadSync(string path) {
        if (!File.Exists(path)) {
            _logger.LogWarning("Editor load: file not found ({Path})", path);
            return null;
        }

        try {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            // For linear sources (FITS) we keep the raw ushort data and defer
            // the stretch to the pipeline (EditorStretch), so the operator can
            // re-stretch the linear image from the histogram. 8-bit imports
            // have no linear data — they go straight into working8.
            byte[]? working8 = null;
            ushort[]? linear = null;
            int bitDepth = 16;
            int width, height, channels;

            switch (ext) {
                case ".fits":
                case ".fit":
                case ".fts": {
                    using var fs = File.OpenRead(path);
                    var img = FITSReader.Read(fs);
                    width = img.Properties.Width;
                    height = img.Properties.Height;
                    // CC-4: respect the FITS plane count. ChannelCombineService
                    // writes RGB FITS (NAXIS=3, NAXIS3=3) for LRGB / RGB /
                    // PixelMath outputs; without this branch every RGB master
                    // would silently flatten to its R plane in the editor, the
                    // exact regression that motivated the fix. Anything other
                    // than 1 or 3 (multi-frame cubes etc.) gets the legacy
                    // mono path, FITSReader already collapses NAXIS3>3 to a
                    // single plane.
                    channels = img.Properties.Channels == 3 ? 3 : 1;
                    // Keep the LINEAR data (plane-sequential R,G,B for RGB, or
                    // mono). EditorStretch turns it into the 8-bit working
                    // buffer per the current StretchParams, so the histogram
                    // handles can re-stretch the linear image at any time.
                    linear = img.Data;

                    // A single-plane FITS that carries a Bayer pattern is a
                    // COLOUR frame that has not been debayered yet, which is
                    // what the planetary stacker writes (the stack is the raw
                    // CFA mosaic, with BAYERPAT carried over). The viewer
                    // debayers it and showed colour; the editor did not and
                    // showed the mosaic itself, grid and all (field report).
                    // Same call the viewer makes, so the two agree.
                    var pattern = img.Properties.BayerPattern;
                    if (channels == 1
                            && pattern != BayerPatternEnum.None
                            && pattern != BayerPatternEnum.Auto) {
                        var ch = BayerDebayer.Bilinear(img.Data, width, height, pattern);
                        int plane = width * height;
                        var rgb = new ushort[plane * 3];
                        Array.Copy(ch.R, 0, rgb, 0,         plane);
                        Array.Copy(ch.G, 0, rgb, plane,     plane);
                        Array.Copy(ch.B, 0, rgb, plane * 2, plane);
                        linear = rgb;
                        channels = 3;
                        _logger.LogInformation(
                            "Editor load: debayered a {Pattern} mosaic into RGB planes ({W}x{H})",
                            pattern, width, height);
                    }
                    bitDepth = img.Properties.BitDepth;
                    break;
                }
                case ".png":
                case ".jpg":
                case ".jpeg":
                case ".tif":
                case ".tiff": {
                    using var skBmp = SKBitmap.Decode(path);
                    if (skBmp == null) {
                        _logger.LogWarning("Editor load: SkiaSharp couldn't decode {Path}", path);
                        return null;
                    }
                    width = skBmp.Width;
                    height = skBmp.Height;
                    // Force RGB (drop alpha). Skia gives us BGRA8888 by
                    // default, convert to plain RGB interleaved for the
                    // pipeline.
                    var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
                    using var rgba = new SKBitmap(info);
                    using (var canvas = new SKCanvas(rgba)) canvas.DrawBitmap(skBmp, 0, 0);
                    var src = rgba.GetPixelSpan();
                    // Detect grayscale-vs-RGB: if R==G==B at a few sample
                    // points the source is likely mono.
                    bool isMono = LooksMono(rgba);
                    if (isMono) {
                        channels = 1;
                        working8 = new byte[width * height];
                        for (int i = 0, j = 0; j < working8.Length; i += 4, j++) {
                            working8[j] = src[i]; // R == G == B
                        }
                    } else {
                        channels = 3;
                        working8 = new byte[width * height * 3];
                        for (int i = 0, j = 0; i < src.Length; i += 4, j += 3) {
                            working8[j]     = src[i];     // R
                            working8[j + 1] = src[i + 1]; // G
                            working8[j + 2] = src[i + 2]; // B
                        }
                    }
                    break;
                }
                default:
                    _logger.LogWarning("Editor load: unsupported extension {Ext}", ext);
                    return null;
            }

            var id = Guid.NewGuid().ToString("N");
            var session = linear != null
                ? new EditSession(id, path, linear, width, height, channels, bitDepth)
                : new EditSession(id, path, working8!, width, height, channels);
            _sessions[id] = session;
            _logger.LogInformation("Editor session {Id} opened ({W}x{H} ch={Ch}) for {Path}",
                id, width, height, channels, path);
            return new EditSessionInfo(id, path, width, height, channels);
        } catch (Exception ex) {
            _logger.LogError(ex, "Editor load failed for {Path}", path);
            return null;
        }
    }

    private static bool LooksMono(SKBitmap bmp) {
        // Sample 25 points in a grid; if every one has R==G==B the image
        // is monochrome stored in RGB containers.
        var px = bmp.GetPixelSpan();
        int stride = 4;
        int samples = 0;
        int w = bmp.Width, h = bmp.Height;
        for (int y = 0; y < 5; y++) {
            for (int x = 0; x < 5; x++) {
                int sx = x * (w - 1) / 4;
                int sy = y * (h - 1) / 4;
                int o = (sy * w + sx) * stride;
                if (px[o] != px[o + 1] || px[o + 1] != px[o + 2]) return false;
                samples++;
            }
        }
        return samples > 0;
    }

    // ─── preview ─────────────────────────────────────────────────────

    private byte[]? RenderPreviewSync(string sessionId, EditParams edits, int maxDim,
                                      int quality, bool showMask = false) {
        if (!_sessions.TryGetValue(sessionId, out var s)) {
            _logger.LogDebug("Editor preview: session {Id} not found", sessionId);
            return null;
        }
        s.Touch();

        // Down-sample first so the pipeline runs on a smaller buffer when
        // preview maxDim is set. Crop is applied at full-res to keep the
        // crop tight to pixel boundaries; resize after the pipeline so
        // sharpening / clarity radii are computed in source pixels.
        var working = s.GetStretched(edits);
        int w = s.Width, h = s.Height;

        // Apply the edit pipeline first (on either full-res or already
        // cropped buffer if a crop is active in edits, but for preview
        // we want speed, so downscale BEFORE the pipeline if no crop).
        if (edits.Crop == null && maxDim > 0 && (w > maxDim || h > maxDim)) {
            double scale = (double)maxDim / Math.Max(w, h);
            int tw = (int)Math.Round(w * scale);
            int th = (int)Math.Round(h * scale);
            var (downscaled, dw, dh) = EditPipeline.ApplyCropResize(working, w, h, s.Channels, null, tw, th);
            working = downscaled; w = dw; h = dh;
        }

        // The mask is measured on the pre-edit buffer, same as the pipeline
        // does internally, so the overlay marks exactly the pixels the blend
        // will spare.
        byte[]? overlay = null;
        if (showMask && edits.Mask is { } mp && !mp.IsNoOp) {
            overlay = EditMask.Build(working, w, h, s.Channels, mp);
        }

        EditPipeline.Apply(working, w, h, s.Channels, edits, _gpu);

        if (overlay != null) EditMask.Overlay(working, s.Channels, overlay);

        // If a crop is set, apply it after the pipeline (keep things in
        // the working frame's coordinate system).
        if (edits.Crop != null || (maxDim > 0 && edits.Crop != null)) {
            var (cropped, cw, ch) = EditPipeline.ApplyCropResize(
                working, w, h, s.Channels, edits.Crop, null, null);
            // And resize to fit maxDim after crop.
            if (maxDim > 0 && (cw > maxDim || ch > maxDim)) {
                double scale = (double)maxDim / Math.Max(cw, ch);
                int tw = (int)Math.Round(cw * scale);
                int th = (int)Math.Round(ch * scale);
                var (resized, rw, rh) = EditPipeline.ApplyCropResize(cropped, cw, ch, s.Channels, null, tw, th);
                working = resized; w = rw; h = rh;
            } else {
                working = cropped; w = cw; h = ch;
            }
        }

        return EncodeJpeg(working, w, h, s.Channels, quality);
    }

    // ─── histogram ───────────────────────────────────────────────────

    private int[]? HistogramSync(string sessionId, EditParams edits) {
        if (!_sessions.TryGetValue(sessionId, out var s)) return null;
        s.Touch();

        // Histogram on a small downsampled copy is statistically equivalent
        // to the full-res one for chart purposes and ~50× faster.
        var working = s.GetStretched(edits);
        int w = s.Width, h = s.Height;
        if (w > 512 || h > 512) {
            double scale = 512.0 / Math.Max(w, h);
            int tw = (int)Math.Round(w * scale);
            int th = (int)Math.Round(h * scale);
            var (down, dw, dh) = EditPipeline.ApplyCropResize(working, w, h, s.Channels, null, tw, th);
            working = down; w = dw; h = dh;
        }
        EditPipeline.Apply(working, w, h, s.Channels, edits, _gpu);

        if (s.Channels == 1) {
            var hist = new int[256];
            for (int i = 0; i < working.Length; i++) hist[working[i]]++;
            return hist;
        } else {
            var hist = new int[768];      // R[0..255] | G[256..511] | B[512..767]
            for (int i = 0; i < working.Length; i += 3) {
                hist[working[i]]++;
                hist[256 + working[i + 1]]++;
                hist[512 + working[i + 2]]++;
            }
            return hist;
        }
    }

    // ─── export ──────────────────────────────────────────────────────

    private string? ExportSync(ExportRequest req) {
        if (!_sessions.TryGetValue(req.SessionId, out var s)) {
            _logger.LogWarning("Editor export: session {Id} not found", req.SessionId);
            return null;
        }
        s.Touch();

        var working = s.GetStretched(req.Edits);
        int w = s.Width, h = s.Height;

        EditPipeline.Apply(working, w, h, s.Channels, req.Edits, _gpu);

        // Apply crop + final resize in one pass.
        var (final, fw, fh) = EditPipeline.ApplyCropResize(
            working, w, h, s.Channels, req.Edits.Crop, req.TargetWidth, req.TargetHeight);

        // Resolve output path. If caller omitted it, default to
        // {rig}/processed/{sourceStem}/edited/{stem}__edited_{stamp}.{ext}
        // alongside the source file.
        var outPath = req.OutputPath;
        if (string.IsNullOrWhiteSpace(outPath)) {
            outPath = DefaultExportPath(s.SourcePath, req.Format);
        }

        try {
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            EncodeToFile(final, fw, fh, s.Channels, req.Format, req.Quality, outPath);
            _logger.LogInformation("Editor export: {Path} ({W}x{H} ch={Ch}, fmt={Fmt})",
                outPath, fw, fh, s.Channels, req.Format);
            return outPath;
        } catch (Exception ex) {
            _logger.LogError(ex, "Editor export failed for session {Id}", req.SessionId);
            return null;
        }
    }

    private string DefaultExportPath(string sourcePath, string format) {
        var ext = format.ToLowerInvariant() switch {
            "png" => ".png",
            "tif" or "tiff" => ".tif",
            _ => ".jpg"
        };
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var sourceDir = Path.GetDirectoryName(sourcePath) ?? ".";
        var editedDir = Path.Combine(sourceDir, "edited");
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        return Path.Combine(editedDir, $"{stem}__edited_{stamp}{ext}");
    }

    // ─── encode helpers ──────────────────────────────────────────────

    private static byte[] EncodeJpeg(byte[] buf, int w, int h, int channels, int quality) {
        using var bmp = WrapAsSkiaBitmap(buf, w, h, channels);
        // JPEG decoders are friendliest with Rgba8888 source.
        SKBitmap toEncode = bmp;
        SKBitmap? rgba = null;
        try {
            if (bmp.ColorType != SKColorType.Rgba8888) {
                rgba = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
                using (var canvas = new SKCanvas(rgba)) canvas.DrawBitmap(bmp, 0, 0);
                toEncode = rgba;
            }
            using var data = toEncode.Encode(SKEncodedImageFormat.Jpeg, quality);
            return data?.ToArray() ?? Array.Empty<byte>();
        } finally { rgba?.Dispose(); }
    }

    private static void EncodeToFile(byte[] buf, int w, int h, int channels,
                                      string format, int quality, string path) {
        // Skia ships no TIFF encoder, so a .tif goes through our own writer:
        // a real baseline TIFF, 8 bits per sample like the rest of the editor.
        var f = format.ToLowerInvariant();
        if (f is "tif" or "tiff") {
            NINA.Image.FileFormat.TIFF.TiffWriter.Write8(buf, w, h, channels == 1 ? 1 : 3, path);
            return;
        }
        using var bmp = WrapAsSkiaBitmap(buf, w, h, channels);
        var fmt = f switch {
            "png" => SKEncodedImageFormat.Png,
            _ => SKEncodedImageFormat.Jpeg
        };
        SKBitmap toEncode = bmp;
        SKBitmap? rgba = null;
        try {
            // JPEG needs Rgba8888 source; PNG handles Gray8 natively.
            if (fmt == SKEncodedImageFormat.Jpeg && bmp.ColorType != SKColorType.Rgba8888) {
                rgba = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
                using (var canvas = new SKCanvas(rgba)) canvas.DrawBitmap(bmp, 0, 0);
                toEncode = rgba;
            }
            using var data = toEncode.Encode(fmt, Math.Clamp(quality, 1, 100));
            using var fs = File.Create(path);
            data?.SaveTo(fs);
        } finally { rgba?.Dispose(); }
    }

    private static SKBitmap WrapAsSkiaBitmap(byte[] buf, int w, int h, int channels) {
        if (channels == 1) {
            var bmp = new SKBitmap(w, h, SKColorType.Gray8, SKAlphaType.Opaque);
            // Copy while the array is still pinned: SetPixels keeps the bare
            // pointer, so a collection between the end of fixed{} and the copy
            // hands Skia freed address space (SIGSEGV, 2026-09-07).
            unsafe {
                fixed (byte* p = buf) {
                    bmp.SetPixels((IntPtr)p);
                    return bmp.Copy();
                }
            }
        } else {
            // RGB interleaved → expand to RGBA for Skia (which doesn't
            // have a packed-RGB ColorType).
            var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
            var dst = new byte[w * h * 4];
            for (int i = 0, j = 0; i < buf.Length; i += 3, j += 4) {
                dst[j]     = buf[i];
                dst[j + 1] = buf[i + 1];
                dst[j + 2] = buf[i + 2];
                dst[j + 3] = 255;
            }
            unsafe {
                fixed (byte* p = dst) {
                    bmp.SetPixels((IntPtr)p);
                    return bmp.Copy();          // still pinned, see above
                }
            }
        }
    }

    // ─── reaper ──────────────────────────────────────────────────────

    private void Reap() {
        var cutoff = DateTime.UtcNow - SessionIdleTimeout;
        foreach (var kv in _sessions) {
            if (kv.Value.LastTouchedUtc < cutoff) {
                if (_sessions.TryRemove(kv.Key, out var s)) {
                    _logger.LogDebug("Editor session {Id} reaped (idle > 30 min)", kv.Key);
                    s.Dispose();
                }
            }
        }
    }

    public void Dispose() {
        _reaper.Dispose();
        foreach (var s in _sessions.Values) s.Dispose();
        _sessions.Clear();
    }

    // ─── session bag ─────────────────────────────────────────────────

    private sealed class EditSession : IDisposable {
        public string Id { get; }
        public string SourcePath { get; }
        public int Width { get; }
        public int Height { get; }
        public int Channels { get; }
        public int BitDepth { get; }
        public bool IsLinear { get; }
        public DateTime LastTouchedUtc { get; private set; }

        private readonly ushort[]? _linear;   // plane-seq RGB / mono, when IsLinear
        private readonly byte[]? _working8;    // 8-bit source, when !IsLinear
        private readonly object _lock = new();
        private string? _cacheKey;
        private byte[]? _cached;                // last stretched 8-bit buffer

        // Linear source (FITS): the stretch is part of the pipeline.
        public EditSession(string id, string sourcePath, ushort[] linear,
                           int w, int h, int channels, int bitDepth) {
            Id = id; SourcePath = sourcePath; _linear = linear;
            Width = w; Height = h; Channels = channels; BitDepth = bitDepth;
            IsLinear = true;
            LastTouchedUtc = DateTime.UtcNow;
        }

        // 8-bit import (PNG/JPG/TIFF): already display-referred, no stretch.
        public EditSession(string id, string sourcePath, byte[] working8,
                           int w, int h, int channels) {
            Id = id; SourcePath = sourcePath; _working8 = working8;
            Width = w; Height = h; Channels = channels; BitDepth = 8;
            IsLinear = false;
            LastTouchedUtc = DateTime.UtcNow;
        }

        /// <summary>
        /// The 8-bit display buffer for the given edits' Stretch stage. Returns
        /// a fresh copy each call (the pipeline mutates in place). For linear
        /// sources the result is cached and only recomputed when the stretch
        /// params change, so non-stretch slider drags stay cheap.
        /// </summary>
        public byte[] GetStretched(EditParams edits) {
            if (!IsLinear) return (byte[])_working8!.Clone();
            var sp = edits.Stretch;
            var key = (sp == null || sp.Auto)
                ? "auto"
                : $"{sp.Black:F4}:{sp.Mid:F4}:{sp.White:F4}";
            lock (_lock) {
                if (_cacheKey == key && _cached != null) return (byte[])_cached.Clone();
                var stretched = EditorStretch.Apply(_linear!, Width, Height, Channels, BitDepth, sp);
                _cacheKey = key; _cached = stretched;
                return (byte[])stretched.Clone();
            }
        }

        /// <summary>
        /// Histogram of the LINEAR source (256-bin mono, or 768 RGB), plus the
        /// auto-stretch black/mid/white. This histogram is invariant to the
        /// Stretch edits, so the editor can show it as a stable reference and
        /// place the black/white handles on it (same 0..1 scale as
        /// StretchParams) without them jumping when the stretch is re-applied.
        /// </summary>
        public (int[] Hist, double AutoBlack, double AutoMid, double AutoWhite) GetLinearHistogram() {
            if (!IsLinear) {
                // 8-bit import: it's already display-referred, so its own
                // histogram is the reference and the stretch is identity.
                var w8 = _working8!;
                if (Channels == 1) {
                    var h = new int[256];
                    for (int i = 0; i < w8.Length; i++) h[w8[i]]++;
                    return (h, 0.0, 0.5, 1.0);
                } else {
                    var h = new int[768];
                    for (int i = 0; i + 2 < w8.Length; i += 3) {
                        h[w8[i]]++; h[256 + w8[i + 1]]++; h[512 + w8[i + 2]]++;
                    }
                    return (h, 0.0, 0.5, 1.0);
                }
            }
            // Two-stage stretch: the manual black/mid/white handles act in
            // DISPLAY space on the per-channel auto NEUTRAL BASE (not the raw
            // linear channels), so the reference histogram must be that base.
            // It's still invariant to the Stretch edits (Stage A only), so the
            // handles sit on it stably and seed at the (0,0.5,1) identity.
            var lin = _linear!;
            int planeSize = Width * Height;
            var baseBuf = EditorStretch.Apply(lin, Width, Height, Channels, BitDepth, null);
            if (Channels == 3) {
                var h = new int[768];
                int step = Math.Max(1, planeSize / 300000);
                for (int i = 0; i < planeSize; i += step) {
                    int j = i * 3;
                    h[baseBuf[j]]++; h[256 + baseBuf[j + 1]]++; h[512 + baseBuf[j + 2]]++;
                }
                return (h, 0.0, 0.5, 1.0);
            } else {
                var h = new int[256];
                int step = Math.Max(1, baseBuf.Length / 300000);
                for (int i = 0; i < baseBuf.Length; i += step) h[baseBuf[i]]++;
                return (h, 0.0, 0.5, 1.0);
            }
        }

        public void Touch() => LastTouchedUtc = DateTime.UtcNow;
        public void Dispose() { /* nothing native to release */ }
    }
}

public record EditSessionInfo(string SessionId, string SourcePath,
                              int Width, int Height, int Channels);

public record ExportRequest(
    string SessionId,
    EditParams Edits,
    string Format = "jpg",         // jpg | png | tif
    int Quality = 92,              // 1..100 (jpeg)
    int? TargetWidth = null,       // null = natural width (post-crop)
    int? TargetHeight = null,
    string? OutputPath = null      // null = default path next to source
);