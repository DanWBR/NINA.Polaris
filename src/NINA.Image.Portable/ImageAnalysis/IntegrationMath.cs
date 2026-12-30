// Copyright (C) 2016-2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This file is derived from N.I.N.A. - Nighttime Imaging 'N' Astronomy.
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// As part of N.I.N.A. Polaris this file is additionally available under the
// GNU Affero General Public License v3.0 (see LICENSE.txt and NOTICE), at the
// recipient's option, pursuant to MPL-2.0 section 3.3.

// Copyright (C) 2016-2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This file is derived from N.I.N.A. - Nighttime Imaging 'N' Astronomy.
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// As part of N.I.N.A. Polaris this file is additionally available under the
// GNU Affero General Public License v3.0 (see LICENSE.txt and NOTICE), at the
// recipient's option, pursuant to MPL-2.0 section 3.3.

namespace NINA.Image.ImageAnalysis;

/// <summary>
/// Pixel-stack reduction methods used by STUDIO master-frame creation
/// (and downstream batch integration in ST-5). Each takes an N-element
/// span of pixel values from the same coordinate across N frames and
/// returns a single ushort.
///
/// Methods are deterministic and side-effect-free so they can be called
/// from a parallel inner loop in <c>MasterFrameService</c>.
///
/// Why ushort in / ushort out? FITS payloads come in as 16-bit unsigned
/// after BZERO/BSCALE normalisation, and master frames stay 16-bit so
/// the existing FITSWriter (BITPIX=16, BZERO=32768) can serialise them
/// without a format change.
/// </summary>
public static class IntegrationMath {

    /// <summary>Arithmetic mean (rounded to nearest, clamped 0..65535).</summary>
    public static ushort Mean(ReadOnlySpan<ushort> values) {
        if (values.Length == 0) return 0;
        long sum = 0;
        for (int i = 0; i < values.Length; i++) sum += values[i];
        return (ushort)Math.Clamp((sum + values.Length / 2) / values.Length, 0, 65535);
    }

    /// <summary>
    /// Median via partial sort. For odd N returns the middle element;
    /// for even N returns the average of the two middle elements.
    /// Allocates a scratch ushort[] per call, caller can pass a reused
    /// buffer to avoid that in hot loops.
    /// </summary>
    public static ushort Median(ReadOnlySpan<ushort> values, Span<ushort> scratch = default) {
        if (values.Length == 0) return 0;
        if (values.Length == 1) return values[0];
        Span<ushort> buf = scratch.Length >= values.Length ? scratch[..values.Length] : new ushort[values.Length];
        values.CopyTo(buf);
        buf.Sort();
        int n = buf.Length;
        if ((n & 1) == 1) return buf[n / 2];
        return (ushort)((buf[n / 2 - 1] + buf[n / 2] + 1) / 2);
    }

    /// <summary>
    /// Sigma-clipped mean. Iteratively rejects values further than
    /// <paramref name="sigmaLow"/>·σ below or <paramref name="sigmaHigh"/>·σ
    /// above the running mean (using sample stdev), then re-averages
    /// the survivors. Falls back to plain mean if all values get
    /// clipped (degenerate input).
    ///
    /// Defaults of (3, 3, 2) match the common PixInsight setting used
    /// for hot/cold pixel rejection on darks and flats.
    /// </summary>
    public static ushort SigmaClippedMean(ReadOnlySpan<ushort> values,
                                          double sigmaLow = 3.0, double sigmaHigh = 3.0,
                                          int iterations = 2) {
        if (values.Length == 0) return 0;
        if (values.Length <= 2) return Mean(values);  // sigma needs at least 3

        // Working list of "still in play" values. ushort -> double for
        // the stats so 65535 squared doesn't blow up the accumulator.
        var live = new List<double>(values.Length);
        for (int i = 0; i < values.Length; i++) live.Add(values[i]);

        for (int iter = 0; iter < iterations; iter++) {
            if (live.Count <= 2) break;
            double mean = 0;
            for (int i = 0; i < live.Count; i++) mean += live[i];
            mean /= live.Count;

            double sqSum = 0;
            for (int i = 0; i < live.Count; i++) {
                var d = live[i] - mean;
                sqSum += d * d;
            }
            double stdev = Math.Sqrt(sqSum / live.Count);
            if (stdev < 1e-9) break;  // identical pixels, no need to clip

            double lo = mean - sigmaLow * stdev;
            double hi = mean + sigmaHigh * stdev;
            var next = new List<double>(live.Count);
            for (int i = 0; i < live.Count; i++) {
                if (live[i] >= lo && live[i] <= hi) next.Add(live[i]);
            }
            if (next.Count == 0) break;
            if (next.Count == live.Count) break;  // converged, no further changes
            live = next;
        }

        double final = 0;
        for (int i = 0; i < live.Count; i++) final += live[i];
        final /= live.Count;
        return (ushort)Math.Clamp(Math.Round(final), 0, 65535);
    }

    /// <summary>
    /// Weighted mean of what sigma clipping leaves, for frames that don't count
    /// the same (different exposures). The spread that clips counts every frame
    /// alike. With <paramref name="clip"/> false it is the weighted mean of all.
    /// </summary>
    public static ushort WeightedMean(ReadOnlySpan<ushort> values, ReadOnlySpan<double> weights, bool clip,
                                      double sigma = 3.0, int iterations = 2) {
        if (values.Length == 0) return 0;
        double lo = double.MinValue, hi = double.MaxValue;
        for (int iter = 0; clip && iter < iterations; iter++) {
            int n = 0; double sum = 0, squares = 0;
            foreach (var v in values) if (v >= lo && v <= hi) { n++; sum += v; }
            if (n <= 2) break;
            double mean = sum / n;
            foreach (var v in values) if (v >= lo && v <= hi) squares += (v - mean) * (v - mean);
            double sd = Math.Sqrt(squares / n);
            if (sd < 1e-9) break;
            (lo, hi) = (Math.Max(lo, mean - sigma * sd), Math.Min(hi, mean + sigma * sd));
        }
        double total = 0, weight = 0;
        for (int i = 0; i < values.Length; i++)
            if (values[i] >= lo && values[i] <= hi) { total += weights[i] * values[i]; weight += weights[i]; }
        return weight > 0 ? (ushort)Math.Clamp(Math.Round(total / weight), 0, 65535) : Mean(values);
    }
}