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

namespace NINA.Image.ImageAnalysis;

/// <summary>
/// Reads one row of the reference grid out of a frame, through an affine
/// transform or a <see cref="PolynomialWarp"/>, with bilinear sampling and
/// zero where the frame does not reach.
///
/// <para>The rows are independent, so a caller can warp the whole frame
/// (<see cref="ImageResampler"/>) or a strip of it. For a strip,
/// <see cref="SourceRows"/> says which rows of the frame it reads, and
/// <see cref="Row"/> takes a buffer that holds only those. The arithmetic is
/// the same either way, so strips give the same pixels as the whole frame.</para>
/// </summary>
public sealed class FrameWarp {
    private readonly PolynomialWarp? _poly;
    private readonly double _m00, _m01, _m10, _m11, _tx, _ty;

    private FrameWarp(PolynomialWarp poly) { _poly = poly; }

    private FrameWarp(double m00, double m01, double m10, double m11, double tx, double ty) {
        _m00 = m00; _m01 = m01; _m10 = m10; _m11 = m11; _tx = tx; _ty = ty;
    }

    public static FrameWarp From(PolynomialWarp warp) => new(warp);

    /// <summary>The inverse of a frame-to-reference transform, or null when it
    /// cannot be inverted.</summary>
    public static FrameWarp? From(AffineTransform transform) {
        // output = M * input + T => input = M^-1 * (output - T)
        double det = transform.M00 * transform.M11 - transform.M01 * transform.M10;
        if (Math.Abs(det) < 1e-12) return null;
        double invDet = 1.0 / det;
        double m00 = transform.M11 * invDet;
        double m01 = -transform.M01 * invDet;
        double m10 = -transform.M10 * invDet;
        double m11 = transform.M00 * invDet;
        return new FrameWarp(m00, m01, m10, m11,
            -(m00 * transform.Tx + m01 * transform.Ty),
            -(m10 * transform.Tx + m11 * transform.Ty));
    }

    /// <summary>
    /// The rows of the frame that output rows <paramref name="y0"/> (included)
    /// to <paramref name="y1"/> (excluded) read, as a half-open range clamped
    /// to the frame. Empty (First == End) when they all fall outside it.
    /// </summary>
    public (int First, int End) SourceRows(int y0, int y1, int width, int height) {
        double lo = double.MaxValue, hi = double.MinValue;
        void Take(double v) { if (v < lo) lo = v; if (v > hi) hi = v; }
        if (_poly == null) {
            // Linear in x and y: the extremes are at the strip's corners.
            foreach (int y in new[] { y0, y1 - 1 }) {
                Take(_m11 * y + _ty);
                Take(_m10 * (width - 1) + _m11 * y + _ty);
            }
        } else {
            for (int y = y0; y < y1; y++) {
                _poly.Row(y, out _, out _, out _, out double a, out double b, out double c);
                double uL = (0 - _poly.X0) / _poly.Scale, uR = (width - 1 - _poly.X0) / _poly.Scale;
                Take(a + (b + c * uL) * uL);
                Take(a + (b + c * uR) * uR);
                if (c != 0) {
                    double uV = -b / (2 * c);
                    if (uV > uL && uV < uR) Take(a + (b + c * uV) * uV);
                }
            }
        }
        // One row of margin each side covers rounding, plus the row below that
        // the bilinear sampling reads.
        lo = Math.Clamp(Math.Floor(lo) - 1, 0, height);
        hi = Math.Clamp(Math.Floor(hi) + 3, 0, height);
        return hi <= lo ? (0, 0) : ((int)lo, (int)hi);
    }

    /// <summary>
    /// Write output row <paramref name="y"/> into <paramref name="dest"/> at
    /// <paramref name="destOffset"/>. <paramref name="source"/> holds the
    /// frame's rows from <paramref name="firstSourceRow"/> on; the width and
    /// height are the whole frame's.
    /// </summary>
    public void Row(ushort[] source, int firstSourceRow, int width, int height, int y,
                    ushort[] dest, int destOffset) {
        if (_poly != null) { PolyRow(source, firstSourceRow, width, height, y, dest, destOffset); return; }
        for (int x = 0; x < width; x++) {
            double srcX = _m00 * x + _m01 * y + _tx;
            double srcY = _m10 * x + _m11 * y + _ty;

            int x0 = (int)Math.Floor(srcX);
            int y0 = (int)Math.Floor(srcY);
            // Write 0 explicitly: a reused buffer carries earlier pixels.
            if (x0 < 0 || x0 >= width - 1 || y0 < 0 || y0 >= height - 1) {
                dest[destOffset + x] = 0;
                continue;
            }

            double fx = srcX - x0;
            double fy = srcY - y0;
            int b = (y0 - firstSourceRow) * width + x0;
            double val = source[b] * (1 - fx) * (1 - fy) + source[b + 1] * fx * (1 - fy)
                       + source[b + width] * (1 - fx) * fy + source[b + width + 1] * fx * fy;
            dest[destOffset + x] = (ushort)Math.Clamp(val, 0, 65535);
        }
    }

    private void PolyRow(ushort[] source, int firstSourceRow, int width, int height, int y,
                         ushort[] dest, int destOffset) {
        double xc = _poly!.X0, scale = _poly.Scale;
        _poly.Row(y, out double ax, out double bx, out double cx, out double ay, out double by, out double cy);
        for (int x = 0; x < width; x++) {
            double u = (x - xc) / scale;
            double srcX = ax + (bx + cx * u) * u;
            double srcY = ay + (by + cy * u) * u;

            int x0 = (int)Math.Floor(srcX);
            int y0 = (int)Math.Floor(srcY);
            if (x0 < 0 || x0 >= width - 1 || y0 < 0 || y0 >= height - 1) {
                dest[destOffset + x] = 0;
                continue;
            }

            double fx = srcX - x0;
            double fy = srcY - y0;
            int b = (y0 - firstSourceRow) * width + x0;
            double val = source[b] * (1 - fx) * (1 - fy) + source[b + 1] * fx * (1 - fy)
                       + source[b + width] * (1 - fx) * fy + source[b + width + 1] * fx * fy;
            dest[destOffset + x] = (ushort)Math.Clamp(val, 0, 65535);
        }
    }
}
