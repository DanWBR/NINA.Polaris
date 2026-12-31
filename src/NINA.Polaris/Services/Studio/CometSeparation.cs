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

using NINA.Image.ImageAnalysis;

namespace NINA.Polaris.Services.Studio;

/// <summary>
/// Splits a set of star-aligned lights into two layers, the stars and a comet
/// that moves against them, so each can be stacked in its own motion.
///
/// <para>The two are found in turns. With an estimate of the comet, taking it
/// out of every light leaves the stars, and those stack where they are. With an
/// estimate of the stars, taking them out leaves the comet, and that stacks along
/// its path. Each turn makes the other estimate better, and a few are enough:
/// in 98 lights of C/2024 T5 the second turn changed the nucleus by 1.3% and the
/// fourth by 0.5%.</para>
///
/// <para>The comet is followed in a region around its path, which grows while
/// the comet reaches its edge. Only the last stack of the stars covers the whole
/// frame. The lights stay on disk and are read in strips.</para>
/// </summary>
internal sealed class CometSeparation {
    /// <summary>Reads <paramref name="dest"/>.Length pixels of one plane of one
    /// light, from (x, y) along the row. Called from several threads.</summary>
    public delegate void ReadRow(int light, int plane, int x, int y, Span<ushort> dest);

    /// <param name="Path">Where the comet is on each light, 0-based pixels.</param>
    /// <param name="Origin">Where it goes in the result.</param>
    /// <param name="SearchRadius">How far from there it may really be, pixels.</param>
    /// <param name="Weights">How much each light counts.</param>
    /// <param name="Stars">Stars of the reference, to compare how bright they
    /// are on each light.</param>
    public sealed record Input(int Width, int Height, int Planes, ReadRow Read,
        IReadOnlyList<(double X, double Y)> Path, (double X, double Y) Origin, double SearchRadius,
        IReadOnlyList<double> Weights, IReadOnlyList<DetectedStar> Stars);

    private const int Turns = 4;
    private const int Cell = 64;                      // pixels, for the background
    private const int Terms = 10;                     // of a cubic in x and y
    private const int FirstMargin = 600;              // pixels around the path
    private const int MaxRegionPixels = 6_000_000;
    private const double ClipSigma = 3;
    private const int StripBytes = 96 * 1024 * 1024;
    private static readonly double[] Scales = [0, 1.2, 2.5, 5, 9];

    /// <summary>RAM this needs on top of the output, for the memory guard.</summary>
    public const long WorkingBytes = StripBytes + MaxRegionPixels * 56L;

    private readonly Input _in;
    private readonly Action<string, int> _report;
    private readonly int _n, _w, _h;
    private readonly double[][][] _background;        // [light][plane] -> cubic
    private readonly double[][] _gain;                // [light][plane]
    private readonly double[] _level;                 // [plane]

    // The region, and the comet in it with its place at Origin.
    private int _x0, _y0, _rw, _rh;
    private float[][] _comet = [];

    /// <summary>The comet was seen where it had to be. If not, the stars are
    /// stacked as if there were none.</summary>
    public bool Found { get; private set; }
    /// <summary>Its nucleus in the result, 0-based pixels.</summary>
    public (double X, double Y) Nucleus { get; private set; }
    /// <summary>How far it stands out of the noise.</summary>
    public double Signal { get; private set; }

    public CometSeparation(Input input, Action<string, int>? report = null) {
        _in = input;
        _report = report ?? ((_, _) => { });
        _n = input.Path.Count;
        (_w, _h) = (input.Width, input.Height);
        _background = new double[_n][][];
        _gain = new double[_n][];
        _level = new double[input.Planes];
    }

    /// <summary>Find both layers. Afterwards <see cref="Stars"/> and
    /// <see cref="AddComet"/> give the result plane by plane.</summary>
    public void Run() {
        MatchLights();
        int detect = _in.Planes == 3 ? 1 : 0;
        SetRegion(FirstMargin);
        for (int margin = FirstMargin; ;) {
            var first = CometStack(detect, StarStack(detect));
            var mask = Locate([first]);
            if (!Found) { _comet = []; return; }
            int wider = margin * 8 / 5;
            if (!TouchesEdge(mask) || !Fits(wider)) break;
            margin = wider;
            SetRegion(margin);
        }
        for (int turn = 0; turn < Turns; turn++) {
            var raw = new float[_in.Planes][];
            for (int p = 0; p < _in.Planes; p++) {
                raw[p] = CometStack(p, StarStack(p));
                _report("separating the comet", (turn * _in.Planes + p + 1) * 100 / (Turns * _in.Planes));
            }
            var mask = Locate(raw);
            if (!Found) { _comet = []; return; }
            Clean(raw, mask);
            _comet = raw;
        }
    }

    // ---- lights on one scale ----

    /// <summary>
    /// Each light's background, as a cubic over the frame, and how bright its
    /// stars are against the others. Without this the sky of a light taken lower
    /// or after a meridian flip would count as a part of the comet.
    /// </summary>
    private void MatchLights() {
        int cw = Math.Max(1, _w / Cell), ch = Math.Max(1, _h / Cell);
        var stars = Usable(_in.Stars);
        for (int p = 0; p < _in.Planes; p++) {
            var grids = new float[_n][];
            var flux = new double[_n][];
            Parallel.For(0, _n, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) }, k => {
                grids[k] = Grid(k, p, cw, ch);
                flux[k] = stars.Select(s => Aperture(k, p, s)).ToArray();
            });
            // What is the same on all lights (nebulae, the comet's glow, a
            // gradient) stays; only what sets a light apart is taken out.
            var common = new float[cw * ch];
            var column = new float[_n];
            for (int i = 0; i < common.Length; i++) {
                int m = 0;
                for (int k = 0; k < _n; k++) if (float.IsFinite(grids[k][i])) column[m++] = grids[k][i];
                common[i] = m == 0 ? float.NaN : Median(column.AsSpan(0, m));
            }
            var finite = common.Where(float.IsFinite).ToArray();
            _level[p] = finite.Length == 0 ? 0 : Median(finite);

            var gains = new double[_n];
            var ratio = new List<float>();
            for (int k = 0; k < _n; k++) {
                ratio.Clear();
                for (int s = 0; s < stars.Count; s++) {
                    int m = 0;
                    for (int j = 0; j < _n; j++) if (double.IsFinite(flux[j][s])) column[m++] = (float)flux[j][s];
                    if (m < 2 || !double.IsFinite(flux[k][s])) continue;
                    float typical = Median(column.AsSpan(0, m));
                    if (typical > 0) ratio.Add((float)(flux[k][s] / typical));
                }
                double seen = ratio.Count >= 5 ? Median(ratio.ToArray()) : 1;
                gains[k] = seen is > 0.2 and < 5 ? 1 / seen : 1;
            }
            for (int k = 0; k < _n; k++) {
                (_background[k] ??= new double[_in.Planes][])[p] = FitDifference(grids[k], common, _level[p], gains[k], cw, ch);
                (_gain[k] ??= new double[_in.Planes])[p] = gains[k];
            }
            _report("matching the lights", (p + 1) * 100 / _in.Planes);
        }
    }

    private static List<DetectedStar> Usable(IReadOnlyList<DetectedStar> stars)
        => stars.Where(s => s.Peak is > 0 and < 45000 && s.HFR is > 0 and < 12)
                .OrderByDescending(s => s.Flux).Take(120).ToList();

    private float[] Grid(int light, int plane, int cw, int ch) {
        var cells = new float[cw * ch];
        const int step = 5;
        var row = new ushort[_w];
        var samples = new float[cw][];
        for (int c = 0; c < cw; c++) samples[c] = new float[(Cell / step + 1) * (Cell / step + 1)];
        var count = new int[cw];
        for (int cy = 0; cy < ch; cy++) {
            Array.Clear(count);
            for (int y = cy * Cell; y < (cy + 1) * Cell && y < _h; y += step) {
                _in.Read(light, plane, 0, y, row);
                for (int c = 0; c < cw; c++)
                    for (int x = c * Cell; x < (c + 1) * Cell && x < _w; x += step)
                        if (row[x] > 0) samples[c][count[c]++] = row[x];
            }
            for (int c = 0; c < cw; c++)
                cells[cy * cw + c] = count[c] < 20 ? float.NaN : Median(samples[c].AsSpan(0, count[c]));
        }
        return cells;
    }

    // Light of a star over the sky around it, or NaN where the light doesn't reach.
    private double Aperture(int light, int plane, DetectedStar star) {
        int r = (int)Math.Clamp(Math.Ceiling(star.HFR * 2.5), 3, 12), ring = r + 4;
        int cx = (int)Math.Round(star.X), cy = (int)Math.Round(star.Y);
        if (cx < ring || cy < ring || cx >= _w - ring || cy >= _h - ring) return double.NaN;
        Span<ushort> row = stackalloc ushort[2 * ring + 1];
        var sky = new float[(2 * ring + 1) * (2 * ring + 1)];
        double sum = 0;
        int inside = 0, outside = 0;
        for (int y = -ring; y <= ring; y++) {
            _in.Read(light, plane, cx - ring, cy + y, row);
            for (int x = -ring; x <= ring; x++) {
                ushort v = row[x + ring];
                if (v == 0) return double.NaN;
                int d2 = x * x + y * y;
                if (d2 <= r * r) { sum += v; inside++; } else if (d2 > (r + 1) * (r + 1)) sky[outside++] = v;
            }
        }
        return sum - inside * (double)Median(sky.AsSpan(0, outside));
    }

    // What to subtract from a light before the gain, so that its background
    // becomes the common one: its own level, and the cubic by which its shape
    // differs from the others'.
    private static double[] FitDifference(float[] grid, float[] common, double level, double gain, int cw, int ch) {
        var use = Enumerable.Range(0, grid.Length).Where(i => float.IsFinite(grid[i]) && float.IsFinite(common[i])).ToArray();
        var fit = new double[Terms];
        if (use.Length == 0) return fit;
        // light * gain - c(x, y) = common - level
        double Wanted(int i) => grid[i] - (common[i] - level) / gain;
        int terms = use.Length >= 4 * Terms && cw >= 5 && ch >= 5 ? Terms : 1;
        var left = new float[use.Length];
        for (int round = 0; round < 3 && use.Length >= terms; round++) {
            var m = new double[terms, terms + 1];
            Span<double> t = stackalloc double[Terms];
            foreach (int i in use) {
                Basis(2.0 * (i % cw + .5) / cw - 1, 2.0 * (i / cw + .5) / ch - 1, t);
                double v = Wanted(i);
                for (int a = 0; a < terms; a++) {
                    for (int b = 0; b < terms; b++) m[a, b] += t[a] * t[b];
                    m[a, terms] += t[a] * v;
                }
            }
            if (Solve(m, terms) is not { } solution) break;
            Array.Clear(fit);
            solution.CopyTo(fit, 0);
            double Off(int i) {
                Span<double> u = stackalloc double[Terms];
                Basis(2.0 * (i % cw + .5) / cw - 1, 2.0 * (i / cw + .5) / ch - 1, u);
                double v = Wanted(i);
                for (int a = 0; a < terms; a++) v -= fit[a] * u[a];
                return Math.Abs(v);
            }
            for (int i = 0; i < use.Length; i++) left[i] = (float)Off(use[i]);
            double limit = ClipSigma * 1.4826 * Median(left.AsSpan(0, use.Length)) + 1e-6;
            var kept = use.Where(i => Off(i) <= limit).ToArray();
            if (kept.Length == use.Length) break;
            use = kept;
        }
        return fit;
    }

    private static void Basis(double x, double y, Span<double> t) {
        t[0] = 1; t[1] = x; t[2] = y; t[3] = x * x; t[4] = x * y; t[5] = y * y;
        t[6] = x * x * x; t[7] = x * x * y; t[8] = x * y * y; t[9] = y * y * y;
    }

    private static double[]? Solve(double[,] m, int n) {
        for (int c = 0; c < n; c++) {
            int best = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[best, c])) best = r;
            if (Math.Abs(m[best, c]) < 1e-9) return null;
            for (int k = 0; k <= n; k++) (m[c, k], m[best, k]) = (m[best, k], m[c, k]);
            for (int r = 0; r < n; r++) {
                if (r == c) continue;
                double f = m[r, c] / m[c, c];
                for (int k = c; k <= n; k++) m[r, k] -= f * m[c, k];
            }
        }
        var x = new double[n];
        for (int i = 0; i < n; i++) x[i] = m[i, n] / m[i, i];
        return x;
    }

    /// <summary>One row of a light on the common scale, NaN where it has no
    /// data.</summary>
    private void ReadMatched(int light, int plane, int x, int y, Span<float> dest, ushort[] buffer) {
        var raw = buffer.AsSpan(0, dest.Length);
        _in.Read(light, plane, x, y, raw);
        var c = _background[light][plane];
        double gain = _gain[light][plane], level = _level[plane], v = 2 * (y + .5) / _h - 1, step = 2.0 / _w;
        double a = c[0] + (c[2] + (c[5] + c[9] * v) * v) * v, b = c[1] + (c[4] + c[8] * v) * v, d = c[3] + c[7] * v, e = c[6];
        for (int i = 0; i < dest.Length; i++) {
            if (raw[i] == 0) { dest[i] = float.NaN; continue; }
            double u = (x + i + .5) * step - 1;
            dest[i] = (float)((raw[i] - (a + (b + (d + e * u) * u) * u)) * gain + level);
        }
    }

    // ---- the region around the path ----

    private (int X0, int Y0, int X1, int Y1) RegionFor(int margin) {
        double x0 = _in.Path.Min(p => p.X), x1 = _in.Path.Max(p => p.X), y0 = _in.Path.Min(p => p.Y), y1 = _in.Path.Max(p => p.Y);
        double m = margin + _in.SearchRadius;
        return ((int)Math.Clamp(x0 - m, 0, _w - 1), (int)Math.Clamp(y0 - m, 0, _h - 1),
                (int)Math.Clamp(x1 + m + 1, 1, _w), (int)Math.Clamp(y1 + m + 1, 1, _h));
    }

    private bool Fits(int margin) {
        var r = RegionFor(margin);
        return (long)(r.X1 - r.X0) * (r.Y1 - r.Y0) <= MaxRegionPixels
            && (r.X1 - r.X0 > _rw || r.Y1 - r.Y0 > _rh);
    }

    private void SetRegion(int margin) {
        var r = RegionFor(margin);
        // A comet that crosses much of the frame leaves a region that is too
        // large; then the margin gives way.
        while ((long)(r.X1 - r.X0) * (r.Y1 - r.Y0) > MaxRegionPixels && margin > 100) r = RegionFor(margin = margin * 3 / 4);
        (_x0, _y0, _rw, _rh) = (r.X0, r.Y0, r.X1 - r.X0, r.Y1 - r.Y0);
        _comet = [];
    }

    private bool TouchesEdge(bool[] mask) {
        // The border of the frame doesn't count, there is nothing beyond it.
        for (int x = 0; x < _rw; x++) {
            if (_y0 > 0 && mask[x]) return true;
            if (_y0 + _rh < _h && mask[(_rh - 1) * _rw + x]) return true;
        }
        for (int y = 0; y < _rh; y++) {
            if (_x0 > 0 && mask[y * _rw]) return true;
            if (_x0 + _rw < _w && mask[y * _rw + _rw - 1]) return true;
        }
        return false;
    }

    /// <summary>Take the comet, as far as it is known, out of a row of a light.</summary>
    private void SubtractComet(int light, int plane, int x, int y, Span<float> row) {
        if (_comet.Length == 0) return;
        double dx = _in.Path[light].X - _in.Origin.X + _x0, dy = _in.Path[light].Y - _in.Origin.Y + _y0;
        double sy = y - dy;
        int iy = (int)Math.Floor(sy);
        if (iy < 0 || iy >= _rh - 1) return;
        var comet = _comet[plane];
        float fy = (float)(sy - iy);
        double first = x - dx;
        int ix = (int)Math.Floor(first);
        float fx = (float)(first - ix);
        int from = Math.Max(0, -ix), to = Math.Min(row.Length, _rw - 1 - ix), at = iy * _rw + ix;
        for (int i = from; i < to; i++) {
            float top = comet[at + i] * (1 - fx) + comet[at + i + 1] * fx;
            float bottom = comet[at + i + _rw] * (1 - fx) + comet[at + i + _rw + 1] * fx;
            row[i] -= top * (1 - fy) + bottom * fy;
        }
    }

    // ---- the two stacks ----

    /// <summary>The region stacked on the stars, without the comet.</summary>
    private float[] StarStack(int plane) {
        var stars = new float[_rw * _rh];
        Stack(_rw, _rh, (k, y, row, buffer) => {
            ReadMatched(k, plane, _x0, _y0 + y, row, buffer);
            SubtractComet(k, plane, _x0, _y0 + y, row);
        }, (y, row) => row.CopyTo(stars.AsSpan(y * _rw, _rw)));
        return stars;
    }

    /// <summary>The region stacked along the comet's path, without the stars.</summary>
    private float[] CometStack(int plane, float[] stars) {
        var comet = new float[_rw * _rh];
        Stack(_rw, _rh, (k, y, row, buffer) => {
            // Row y of the comet lies between two rows of the light.
            double dx = _in.Path[k].X - _in.Origin.X, sy = y + _in.Path[k].Y - _in.Origin.Y;
            int iy = (int)Math.Floor(sy), ix = (int)Math.Floor(dx);
            float fy = (float)(sy - iy), fx = (float)(dx - ix);
            row.Fill(float.NaN);
            if (iy < 0 || iy >= _rh - 1) return;
            var pool = System.Buffers.ArrayPool<float>.Shared;
            var two = pool.Rent(2 * _rw);
            try {
                var top = two.AsSpan(0, _rw);
                var bottom = two.AsSpan(_rw, _rw);
                ReadMatched(k, plane, _x0, _y0 + iy, top, buffer);
                ReadMatched(k, plane, _x0, _y0 + iy + 1, bottom, buffer);
                for (int i = 0; i < _rw; i++) { top[i] -= stars[iy * _rw + i]; bottom[i] -= stars[(iy + 1) * _rw + i]; }
                int from = Math.Max(0, -ix), to = Math.Min(_rw, _rw - 1 - ix);
                for (int i = from; i < to; i++)
                    row[i] = (top[i + ix] * (1 - fx) + top[i + ix + 1] * fx) * (1 - fy)
                           + (bottom[i + ix] * (1 - fx) + bottom[i + ix + 1] * fx) * fy;
            } finally { pool.Return(two); }
        }, (y, row) => row.CopyTo(comet.AsSpan(y * _rw, _rw)));
        for (int i = 0; i < comet.Length; i++) if (!float.IsFinite(comet[i])) comet[i] = 0;
        return comet;
    }

    /// <summary>The whole frame stacked on the stars, without the comet.</summary>
    public void Stars(int plane, ushort[] dest, int offset) {
        int done = 0;
        Stack(_w, _h, (k, y, row, buffer) => {
            ReadMatched(k, plane, 0, y, row, buffer);
            SubtractComet(k, plane, 0, y, row);
        }, (y, row) => {
            for (int x = 0; x < _w; x++)
                dest[offset + y * _w + x] = float.IsFinite(row[x]) ? (ushort)Math.Clamp(MathF.Round(row[x]), 1, 65535) : (ushort)0;
            int d = Interlocked.Increment(ref done);
            if (d % 64 == 0) _report("integrating", (int)((plane * (long)_h + d) * 100 / (_in.Planes * (long)_h)));
        });
    }

    /// <summary>Add the comet to a plane, at its place in the result.</summary>
    public void AddComet(int plane, Span<ushort> dest) {
        if (_comet.Length == 0) return;
        for (int y = 0; y < _rh; y++)
            for (int x = 0; x < _rw; x++) {
                int at = (_y0 + y) * _w + _x0 + x;
                if (dest[at] > 0) dest[at] = (ushort)Math.Clamp(MathF.Round(dest[at] + _comet[plane][y * _rw + x]), 1, 65535);
            }
    }

    /// <summary>The usual background of a plane.</summary>
    public ushort Level(int plane) => (ushort)Math.Clamp(Math.Round(_level[plane]), 1, 65535);

    private delegate void LightRow(int light, int y, Span<float> row, ushort[] buffer);
    private delegate void StackedRow(int y, ReadOnlySpan<float> row);

    // Rows are independent, so each thread holds one row of every light.
    private void Stack(int width, int height, LightRow read, StackedRow write) {
        int threads = (int)Math.Clamp(StripBytes / Math.Max(1, (long)_n * width * sizeof(float)), 1, Environment.ProcessorCount);
        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = threads },
            () => (Rows: new float[_n * width], Buffer: new ushort[width], Out: new float[width],
                   Values: new float[_n], Weights: new float[_n], Scratch: new float[_n]),
            (y, _, s) => {
                for (int k = 0; k < _n; k++) read(k, y, s.Rows.AsSpan(k * width, width), s.Buffer);
                for (int x = 0; x < width; x++) {
                    int m = 0;
                    for (int k = 0, i = x; k < _n; k++, i += width) {
                        float v = s.Rows[i];
                        if (float.IsFinite(v)) { s.Weights[m] = (float)_in.Weights[k]; s.Values[m++] = v; }
                    }
                    s.Out[x] = ClippedMean(s.Values.AsSpan(0, m), s.Weights, s.Scratch);
                }
                write(y, s.Out);
                return s;
            }, _ => { });
    }

    /// <summary>Mean of the values within 3 sigma of the median, with sigma from
    /// the median deviation: the comet is far outside on the few lights where it
    /// covers a pixel, and must not widen the spread that rejects it.</summary>
    internal static float ClippedMean(ReadOnlySpan<float> values, ReadOnlySpan<float> weights, Span<float> scratch) {
        int n = values.Length;
        if (n == 0) return float.NaN;
        double lo = double.MinValue, hi = double.MaxValue;
        if (n >= 3) {
            var s = scratch[..n];
            values.CopyTo(s);
            float median = Median(s);
            for (int i = 0; i < n; i++) s[i] = Math.Abs(values[i] - median);
            double limit = ClipSigma * 1.4826 * Median(s) + 1e-3;
            (lo, hi) = (median - limit, median + limit);
        }
        double sum = 0, total = 0;
        for (int i = 0; i < n; i++)
            if (values[i] >= lo && values[i] <= hi) { sum += weights[i] * (double)values[i]; total += weights[i]; }
        return total > 0 ? (float)(sum / total) : float.NaN;
    }

    // ---- telling the comet from the noise ----

    /// <summary>
    /// Find the nucleus and what belongs to it: the pixels around it that stand
    /// out of the noise once smoothed, as one piece, so a leftover of a star
    /// further away doesn't count.
    /// </summary>
    private bool[] Locate(float[][] planes) {
        var sum = Combine(planes);
        var mask = new bool[_rw * _rh];
        var near = Blur(sum, 2.5);
        double noise = Noise(near, out double zero);
        // Once it was found, it stays where it is.
        var centre = Found ? Nucleus : _in.Origin;
        double radius = Found ? 4 : _in.SearchRadius, best = double.MinValue;
        int bx = -1, by = -1;
        for (int y = 0; y < _rh; y++)
            for (int x = 0; x < _rw; x++) {
                double ex = x + _x0 - centre.X, ey = y + _y0 - centre.Y;
                if (ex * ex + ey * ey > radius * radius || near[y * _rw + x] <= best) continue;
                best = near[y * _rw + x]; bx = x; by = y;
            }
        Signal = bx < 0 ? 0 : (best - zero) / noise;
        Found = Signal >= 8;
        if (!Found) return mask;
        Nucleus = (bx + _x0, by + _y0);

        var wide = Blur(sum, 7);
        double wideNoise = Noise(wide, out double wideZero), level = wideZero + 3 * wideNoise;
        var queue = new Queue<int>();
        int start = by * _rw + bx;
        mask[start] = true;
        queue.Enqueue(start);
        while (queue.TryDequeue(out int i)) {
            int x = i % _rw, y = i / _rw;
            if (x > 0) Visit(i - 1);
            if (x < _rw - 1) Visit(i + 1);
            if (y > 0) Visit(i - _rw);
            if (y < _rh - 1) Visit(i + _rw);
        }
        return mask;

        void Visit(int i) { if (!mask[i] && wide[i] > level) { mask[i] = true; queue.Enqueue(i); } }
    }

    /// <summary>Keep the comet and leave the noise out: full detail where it is
    /// bright, more and more smoothing where it is faint, and nothing outside.
    /// All colours get the same treatment, so that it doesn't tint them.</summary>
    private void Clean(float[][] planes, bool[] mask) {
        var sum = Combine(planes);
        var weight = new float[Scales.Length][];
        for (int i = 0; i < Scales.Length; i++) {
            var v = Blur(sum, Math.Sqrt(Scales[i] * Scales[i] + 4));
            double noise = Noise(v, out double zero);
            bool last = i == Scales.Length - 1;
            for (int j = 0; j < v.Length; j++) {
                double s = (v[j] - zero) / noise;
                v[j] = (float)(last ? Math.Clamp((s - 2) / 3, 0, 1) : Math.Clamp((s - 6) / 30, 0, 1));
            }
            weight[i] = last ? Blur(v, 6) : v;
        }
        // Smoothing next to the nucleus would spread its light around it.
        double[] full = [26, 34, 46, 62, 80], fade = [3, 4, 5, 6, 6];
        for (int y = 0; y < _rh; y++)
            for (int x = 0; x < _rw; x++) {
                double r = Math.Sqrt(Math.Pow(x + _x0 - Nucleus.X, 2) + Math.Pow(y + _y0 - Nucleus.Y, 2));
                if (r > 130) continue;
                for (int i = 0; i < Scales.Length; i++)
                    weight[i][y * _rw + x] = Math.Max(weight[i][y * _rw + x], (float)(1 / (1 + Math.Exp((r - full[i]) / fade[i]))));
            }
        var inside = new float[mask.Length];
        for (int i = 0; i < mask.Length; i++) inside[i] = mask[i] ? 1 : 0;
        // Reach 15 pixels past the mask and fade out over the next ones.
        inside = Blur(inside, 10);
        for (int i = 0; i < inside.Length; i++) inside[i] = Math.Clamp((inside[i] - 0.02f) / 0.2f, 0, 1);

        foreach (var plane in planes) {
            Noise(plane, out double zero);
            for (int i = 0; i < plane.Length; i++) plane[i] -= (float)zero;
            var result = new float[plane.Length];
            for (int s = Scales.Length - 1; s >= 0; s--) {
                var v = Scales[s] > 0 ? Blur(plane, Scales[s]) : plane;
                var w = weight[s];
                for (int i = 0; i < v.Length; i++) result[i] = result[i] * (1 - w[i]) + v[i] * w[i];
            }
            for (int i = 0; i < plane.Length; i++) plane[i] = result[i] * inside[i];
        }
    }

    private static float[] Combine(float[][] planes) {
        if (planes.Length == 1) return planes[0];
        var sum = new float[planes[0].Length];
        foreach (var p in planes)
            for (int i = 0; i < sum.Length; i++) sum[i] += p[i];
        return sum;
    }

    // From the dark side of the histogram, which the comet doesn't reach.
    private static double Noise(float[] v, out double median) {
        int step = Math.Max(1, v.Length / 200_000);
        var s = new float[(v.Length + step - 1) / step];
        for (int i = 0; i < s.Length; i++) s[i] = v[i * step];
        Array.Sort(s);
        median = s[s.Length / 2];
        return Math.Max(1e-6, (median - s[s.Length / 4]) / 0.6745);
    }

    private float[] Blur(float[] v, double sigma) {
        if (sigma <= 0) return v;
        int r = (int)Math.Ceiling(sigma * 3);
        var kernel = new float[2 * r + 1];
        double total = 0;
        for (int i = -r; i <= r; i++) total += kernel[i + r] = (float)Math.Exp(-i * i / (2 * sigma * sigma));
        for (int i = 0; i < kernel.Length; i++) kernel[i] /= (float)total;
        int w = _rw, h = _rh;
        var rows = new float[v.Length];
        Parallel.For(0, h, y => {
            for (int x = 0; x < w; x++) {
                float s = 0;
                for (int i = -r; i <= r; i++) s += kernel[i + r] * v[y * w + Math.Clamp(x + i, 0, w - 1)];
                rows[y * w + x] = s;
            }
        });
        var result = new float[v.Length];
        Parallel.For(0, h, y => {
            var dest = result.AsSpan(y * w, w);
            for (int i = -r; i <= r; i++) {
                float k = kernel[i + r];
                var from = rows.AsSpan(Math.Clamp(y + i, 0, h - 1) * w, w);
                for (int x = 0; x < w; x++) dest[x] += k * from[x];
            }
        });
        return result;
    }

    /// <summary>The median, by partial sorting: it reorders the values.</summary>
    internal static float Median(Span<float> v) {
        if (v.Length == 0) return 0;
        int k = v.Length / 2;
        float upper = Select(v, k);
        if ((v.Length & 1) == 1) return upper;
        float lower = v[0];
        for (int i = 1; i < k; i++) if (v[i] > lower) lower = v[i];
        return (lower + upper) / 2;
    }

    private static float Select(Span<float> v, int k) {
        int lo = 0, hi = v.Length - 1;
        while (lo < hi) {
            float pivot = v[(lo + hi) >>> 1];
            int i = lo, j = hi;
            while (i <= j) {
                while (v[i] < pivot) i++;
                while (v[j] > pivot) j--;
                if (i <= j) { (v[i], v[j]) = (v[j], v[i]); i++; j--; }
            }
            if (k <= j) hi = j; else if (k >= i) lo = i; else break;
        }
        return v[k];
    }
}
