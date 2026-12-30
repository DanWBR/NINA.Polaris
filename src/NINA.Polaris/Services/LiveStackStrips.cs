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
using NINA.Image.ImageAnalysis;

namespace NINA.Polaris.Services;

/// <summary>
/// Folds one frame into the live stack a strip of rows at a time.
///
/// <para>Debayering and warping a whole frame takes six planes besides the
/// accumulators, 300 MB on a 26 MP colour sensor. Nothing needs them at once:
/// a row of the reference grid reads only the few rows of the frame that the
/// alignment points it at. So each worker debayers the rows its strip reads,
/// warps one output row, and adds that row to the accumulators where it
/// belongs. There is no joining step and no seam: every pixel goes through the
/// same arithmetic as with whole planes.</para>
///
/// <para>The strip buffers are kept between frames. <see cref="Release"/> drops
/// them.</para>
/// </summary>
internal sealed class LiveStackStrips {
    /// <summary>The stack's running sums, one value per pixel in each array.
    /// Colour sessions have R, G and B; mono sessions have Mono. The mean is the
    /// sum over Weight, or over Count when frames aren't weighted; Count is the
    /// samples taken, and M2 their spread, for rejection.</summary>
    internal readonly record struct Accumulators(
        float[]? Mono, float[]? R, float[]? G, float[]? B,
        ushort[] Count, float[]? Weight, float[]? M2);

    // A pixel that took this many samples is done: the count can't go higher,
    // and without weights it is the mean's denominator. It is 18 hours of 1 s
    // subs.
    internal const ushort MaxSamples = ushort.MaxValue;

    /// <summary>Per-pixel outlier rejection, or null to accept every sample.</summary>
    internal readonly record struct Rejection(int MinFrames, double Kappa);

    /// <summary>A frame with another exposure than the reference: what to
    /// multiply it by, and from which value on a pixel is left out as saturated
    /// (0 to keep them all).</summary>
    internal readonly record struct ExposureChange(double Scale, double Saturated);

    private const int MinStripRows = 64, MaxStripRows = 256;
    // All the workers' debayered rows together stay near this. A rotated field
    // makes each strip read more rows, and then fewer workers run.
    private const long StripBudgetBytes = 64L * 1024 * 1024;

    private sealed class Buffers {
        public ushort[] R = [], G = [], B = [];
        public ushort[] RowR = [], RowG = [], RowB = [], Row = [];
    }
    private readonly ConcurrentBag<Buffers> _buffers = new();

    public void Release() => _buffers.Clear();

    /// <summary>
    /// Integrate <paramref name="frame"/> (a CFA mosaic when
    /// <paramref name="pattern"/> says so, a mono plane otherwise), which is
    /// only read.
    /// </summary>
    /// <param name="warp">Where each reference pixel reads the frame; null for a
    /// frame that is already on the reference grid.</param>
    /// <param name="offsets">Background to take off: per channel (3), per CFA
    /// site (4) or for the frame (1). Null for none.</param>
    /// <param name="exposure">For a frame with another exposure than the
    /// reference: it is multiplied by this before the offsets come off.</param>
    /// <returns>How many samples rejection dropped.</returns>
    public long Integrate(ushort[] frame, int width, int height, BayerPatternEnum pattern, FrameWarp? warp,
                          double[]? offsets, float weight, Rejection? rejection, Accumulators acc,
                          ExposureChange? exposure = null) {
        bool colour = acc.R != null;
        bool cfa = pattern != BayerPatternEnum.None && pattern != BayerPatternEnum.Auto;
        // A mosaic can't be resampled as one image (neighbours are different
        // colours), so a warped one goes through the three planes as well.
        bool debayer = cfa && (colour || warp != null);
        if (exposure == null && offsets is { Length: > 1 } && !colour && offsets.All(o => Math.Abs(o) < 0.5)) offsets = null;

        int extra = 2;
        if (warp != null) {
            int mid = height / 2;
            var (a, b) = warp.SourceRows(mid, Math.Min(height, mid + 1), width, height);
            extra = b - a;
        }
        int rows = Math.Clamp(extra, MinStripRows, MaxStripRows);
        int strips = (height + rows - 1) / rows;
        long perWorker = debayer ? (long)(rows + extra) * width * 6 : 1;
        int workers = (int)Math.Clamp(StripBudgetBytes / perWorker, 1, Environment.ProcessorCount);

        long rejected = 0;
        Parallel.For(0, strips, new ParallelOptions { MaxDegreeOfParallelism = workers },
            () => (Buf: _buffers.TryTake(out var b) ? b : new Buffers(), Rejected: 0L),
            (strip, _, local) => {
                int y0 = strip * rows, y1 = Math.Min(height, y0 + rows);
                local.Rejected += Strip(frame, width, height, y0, y1, pattern, cfa, debayer, warp,
                                        offsets, weight, rejection, acc, exposure, local.Buf);
                return local;
            },
            local => {
                _buffers.Add(local.Buf);
                Interlocked.Add(ref rejected, local.Rejected);
            });
        return rejected;
    }

    private static long Strip(ushort[] frame, int width, int height, int y0, int y1,
            BayerPatternEnum pattern, bool cfa, bool debayer, FrameWarp? warp,
            double[]? offsets, float weight, Rejection? rejection, Accumulators acc, ExposureChange? exposure, Buffers buf) {
        int first = y0, end = y1;
        if (warp != null) (first, end) = warp.SourceRows(y0, y1, width, height);
        if (end <= first) return 0;   // the frame doesn't reach these rows

        if (debayer) {
            Ensure(ref buf.R, (end - first) * width); Ensure(ref buf.G, (end - first) * width);
            Ensure(ref buf.B, (end - first) * width);
            BayerDebayer.BilinearRows(frame, width, height, pattern, first, end, buf.R, buf.G, buf.B);
        }
        bool colour = acc.R != null;
        if (debayer) {
            Row(ref buf.RowR, width); Row(ref buf.RowG, width); Row(ref buf.RowB, width);
        }
        if (!colour) Row(ref buf.Row, width);
        int[]? sites = debayer && !colour ? BayerDebayer.SiteColours(pattern) : null;

        long rejected = 0;
        for (int y = y0; y < y1; y++) {
            if (debayer) {
                if (warp != null) {
                    warp.Row(buf.R, first, width, height, y, buf.RowR, 0);
                    warp.Row(buf.G, first, width, height, y, buf.RowG, 0);
                    warp.Row(buf.B, first, width, height, y, buf.RowB, 0);
                } else {
                    Array.Copy(buf.R, (y - first) * width, buf.RowR, 0, width);
                    Array.Copy(buf.G, (y - first) * width, buf.RowG, 0, width);
                    Array.Copy(buf.B, (y - first) * width, buf.RowB, 0, width);
                }
            }
            if (colour) {
                if (exposure is { } change) {
                    Span<ushort> r = buf.RowR.AsSpan(0, width), g = buf.RowG.AsSpan(0, width), b = buf.RowB.AsSpan(0, width);
                    // A pixel saturated in one colour is left out in all three.
                    if (change.Saturated > 0)
                        for (int x = 0; x < width; x++)
                            if (r[x] >= change.Saturated || g[x] >= change.Saturated || b[x] >= change.Saturated) r[x] = g[x] = b[x] = 0;
                    LiveStackFrameNorm.ScaleRow(r, change.Scale, offsets?[0] ?? 0);
                    LiveStackFrameNorm.ScaleRow(g, change.Scale, offsets?[1] ?? 0);
                    LiveStackFrameNorm.ScaleRow(b, change.Scale, offsets?[2] ?? 0);
                } else if (offsets != null) {
                    LiveStackFrameNorm.SubtractRow(buf.RowR.AsSpan(0, width), offsets[0]);
                    LiveStackFrameNorm.SubtractRow(buf.RowG.AsSpan(0, width), offsets[1]);
                    LiveStackFrameNorm.SubtractRow(buf.RowB.AsSpan(0, width), offsets[2]);
                }
                rejected += AddColourRow(buf.RowR, buf.RowG, buf.RowB, y * width, width, weight, rejection, acc);
                continue;
            }

            if (sites != null) {
                // Back to the reference grid's mosaic: each site takes its colour.
                int s0 = sites[(y & 1) * 2], s1 = sites[(y & 1) * 2 + 1];
                var even = s0 == 0 ? buf.RowR : s0 == 1 ? buf.RowG : buf.RowB;
                var odd = s1 == 0 ? buf.RowR : s1 == 1 ? buf.RowG : buf.RowB;
                for (int x = 0; x < width; x++) buf.Row[x] = (x & 1) == 0 ? even[x] : odd[x];
            } else if (warp != null) {
                warp.Row(frame, 0, width, height, y, buf.Row, 0);
            } else {
                Array.Copy(frame, y * width, buf.Row, 0, width);
            }
            if (exposure is { } ch) {
                var row = buf.Row.AsSpan(0, width);
                if (ch.Saturated > 0) LiveStackFrameNorm.ScaleRow(row, 1, 0, ch.Saturated);
                if (offsets is not { Length: > 1 }) LiveStackFrameNorm.ScaleRow(row, ch.Scale, offsets?[0] ?? 0);
                else {
                    double o0 = offsets[(y & 1) * 2], o1 = offsets[(y & 1) * 2 + 1];
                    for (int x = 0; x < width; x++)
                        if (row[x] != 0) row[x] = (ushort)Math.Clamp(Math.Round(row[x] * ch.Scale - ((x & 1) == 0 ? o0 : o1)), 1, 65535);
                }
            } else if (offsets is { Length: 1 }) LiveStackFrameNorm.SubtractRow(buf.Row.AsSpan(0, width), offsets[0]);
            else if (offsets != null) LiveStackFrameNorm.SubtractMosaicRow(buf.Row.AsSpan(0, width), y, offsets);
            rejected += AddMonoRow(buf.Row, y * width, width, weight, rejection, acc);
        }
        return rejected;
    }

    // Off-canvas after the warp is 0 in all three planes, and counts for nothing.
    private static long AddColourRow(ushort[] r, ushort[] g, ushort[] b, int offset, int width,
                                     float weight, Rejection? rejection, Accumulators acc) {
        long rejected = 0;
        float[] sr = acc.R!, sg = acc.G!, sb = acc.B!;
        var count = acc.Count;
        var wb = acc.Weight;
        var m2 = rejection != null ? acc.M2 : null;
        var (minFrames, kappa) = rejection ?? default;
        for (int x = 0, i = offset; x < width; x++, i++) {
            if (r[x] == 0 && g[x] == 0 && b[x] == 0) continue;
            int n = count[i];
            if (n == MaxSamples) continue;
            if (m2 != null) {
                // Reject on luminance: an outlier in brightness (cosmic ray, hot
                // pixel) drops the whole RGB triple, so the colour balance holds.
                double lum = 0.299 * r[x] + 0.587 * g[x] + 0.114 * b[x];
                double mean = n == 0 ? 0
                    : (0.299 * sr[i] + 0.587 * sg[i] + 0.114 * sb[i]) / (wb != null ? wb[i] : n);
                if (!KappaSigmaStack.Accept(mean, n, m2[i], lum, minFrames, kappa)) {
                    rejected++;
                    continue;
                }
                m2[i] = KappaSigmaStack.Grow(m2[i], n, mean, lum);
            }
            count[i] = (ushort)(n + 1);
            sr[i] += weight * r[x];
            sg[i] += weight * g[x];
            sb[i] += weight * b[x];
            if (wb != null) wb[i] += weight;
        }
        return rejected;
    }

    private static long AddMonoRow(ushort[] row, int offset, int width, float weight,
                                   Rejection? rejection, Accumulators acc) {
        long rejected = 0;
        var sums = acc.Mono!;
        var count = acc.Count;
        var wb = acc.Weight;
        var m2 = rejection != null ? acc.M2 : null;
        var (minFrames, kappa) = rejection ?? default;
        for (int x = 0, i = offset; x < width; x++, i++) {
            ushort v = row[x];
            if (v == 0) continue;
            int n = count[i];
            if (n == MaxSamples) continue;
            if (m2 != null) {
                double mean = n == 0 ? 0 : sums[i] / (double)(wb != null ? wb[i] : n);
                if (!KappaSigmaStack.Accept(mean, n, m2[i], v, minFrames, kappa)) {
                    rejected++;
                    continue;
                }
                m2[i] = KappaSigmaStack.Grow(m2[i], n, mean, v);
            }
            count[i] = (ushort)(n + 1);
            sums[i] += weight * v;
            if (wb != null) wb[i] += weight;
        }
        return rejected;
    }

    private static void Row(ref ushort[] buf, int width) { if (buf.Length < width) buf = new ushort[width]; }

    // With an eighth to spare, so a field that rotates a little more on every
    // frame doesn't reallocate on every frame.
    private static void Ensure(ref ushort[] buf, int length) {
        if (buf.Length < length) buf = new ushort[length + length / 8];
    }
}
