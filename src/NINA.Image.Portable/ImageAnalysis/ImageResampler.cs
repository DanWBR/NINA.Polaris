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

using System.Threading.Tasks;

namespace NINA.Image.ImageAnalysis;

public static class ImageResampler {
    public static ushort[] ApplyTransform(ushort[] source, int width, int height, AffineTransform transform) {
        return ApplyTransform(source, width, height, transform, new ushort[width * height]);
    }

    /// <summary>Destination-buffer overload (MEMOPT): resamples into a
    /// caller-owned buffer so per-frame consumers (the live stacker) can
    /// reuse session scratch instead of allocating W*H ushort[] per warped
    /// plane per frame. Out-of-canvas pixels are explicitly zeroed (a
    /// reused buffer carries the previous frame). Returns the destination
    /// — or the SOURCE unchanged when the transform is degenerate, so
    /// callers must use the return value, not assume dest was filled.
    /// dest must be at least W*H long and must not alias the source.</summary>
    public static ushort[] ApplyTransform(ushort[] source, int width, int height,
            AffineTransform transform, ushort[] result) {
        if (result.Length < width * height)
            throw new ArgumentException("Destination buffer too small for declared dimensions.", nameof(result));
        if (ReferenceEquals(result, source))
            throw new ArgumentException("In-place resampling is not supported.", nameof(result));

        var map = FrameWarp.From(transform);
        if (map == null) return source;

        // BENCH-PERF: rows are fully independent (each output pixel reads
        // source and writes its own result cell), so resampling the full
        // frame parallelizes cleanly across cores. The per-pixel math is
        // bit-for-bit identical to the old serial loop, only the row
        // iteration is fanned out. On WASM (single-threaded mono) this
        // degrades to a sequential run with no behavioural change.
        Parallel.For(0, height, y => map.Row(source, 0, width, height, y, result, y * width));

        return result;
    }

    /// <summary>Same as <see cref="ApplyTransform(ushort[], int, int, AffineTransform, ushort[])"/>
    /// for a <see cref="PolynomialWarp"/>, which already maps output to
    /// source, so there is nothing to invert. Same bilinear sampling and the
    /// same zero off-canvas.</summary>
    public static ushort[] ApplyWarp(ushort[] source, int width, int height,
            PolynomialWarp warp, ushort[] result) {
        if (result.Length < width * height)
            throw new ArgumentException("Destination buffer too small for declared dimensions.", nameof(result));
        if (ReferenceEquals(result, source))
            throw new ArgumentException("In-place resampling is not supported.", nameof(result));

        var map = FrameWarp.From(warp);
        Parallel.For(0, height, y => map.Row(source, 0, width, height, y, result, y * width));

        return result;
    }
}