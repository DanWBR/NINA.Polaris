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

using System;

namespace NINA.Image.ImageAnalysis;

/// <summary>
/// Incremental per-pixel kappa-sigma outlier rejection for a live (running)
/// stack. Each pixel has a running mean, the number of samples it took, and
/// Welford's M2 (the sum of squared deviations of those samples). Before a new
/// sample is added the pixel's standard deviation is estimated; a sample more
/// than <c>kappa</c> sigma from the mean is rejected (not added), so cosmic-ray
/// hits, satellite/plane trails and hot pixels that dither onto this sky
/// position on only a few frames are kept out of the integration.
///
/// Welford's online algorithm is used (not sum + sum-of-squares) because the
/// naive variance suffers catastrophic cancellation for bright pixels, which
/// would drive the estimated sigma to zero and over-reject star cores.
///
/// The mean is the caller's: the live stack already has it, as the sums it
/// divides for display, so only the count and M2 are kept for rejection. When
/// frames are weighted it is the weighted mean, and M2 still counts every
/// sample the same, so M2 / (n - 1) estimates the spread of single frames.
/// </summary>
public static class KappaSigmaStack {
    /// <summary>
    /// Whether <paramref name="x"/> is an inlier for a pixel that took
    /// <paramref name="n"/> samples with this mean and M2. The first
    /// <paramref name="minFrames"/> samples are always accepted so a spread
    /// estimate can build up.
    /// </summary>
    public static bool Accept(double mean, int n, float m2, double x, int minFrames, double kappa) {
        if (n < minFrames) return true;
        double std = Math.Sqrt(n > 1 ? m2 / (n - 1) : 0.0);
        // std == 0 means every accepted sample so far was identical; with no
        // spread to compare against we accept rather than reject everything.
        if (std <= 0) return true;
        return Math.Abs(x - mean) <= kappa * std;
    }

    /// <summary>
    /// M2 after accepting <paramref name="x"/> into a pixel that had
    /// <paramref name="n"/> samples with this mean.
    ///
    /// <para>Welford writes the term as (x - old mean)(x - new mean), which is
    /// (x - old mean)^2 n / (n + 1) when every sample counts the same. The second
    /// form is the one to use with a weighted mean: there a heavy frame pulls the
    /// new mean towards itself, the first form comes out small, and the spread
    /// ends up underestimated on a night that gets better, so good samples in
    /// the later frames were rejected.</para>
    /// </summary>
    public static float Grow(float m2, int n, double mean, double x) =>
        m2 + (float)((x - mean) * (x - mean) * n / (n + 1.0));
}
