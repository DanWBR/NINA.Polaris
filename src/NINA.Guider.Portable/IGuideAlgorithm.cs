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

using NINA.Core.Enum;

namespace NINA.Guider.Portable;

/// <summary>What a guide algorithm may want to know about the frame it corrects.</summary>
/// <param name="DtSeconds">Seconds since the previous correction.</param>
/// <param name="Snr">Signal-to-noise ratio of the guide star.</param>
/// <param name="ExposureSeconds">Guide exposure.</param>
public readonly record struct GuideFrameInfo(double DtSeconds, double Snr, double ExposureSeconds);

/// <summary>A per-axis guide algorithm: maps the measured error (pixels) to a
/// correction (pixels) to apply this frame. Mirrors PHD2's GuideAlgorithm.</summary>
public interface IGuideAlgorithm {
    string Name { get; }
    /// <summary>Compute the correction for this frame's measured error.</summary>
    double Result(double input);
    /// <summary>Compute the correction with the frame interval available. Reactive
    /// algorithms ignore <paramref name="dtSeconds"/> (default impl forwards to
    /// <see cref="Result(double)"/>); only the time-aware predictor needs it to
    /// model periodic error + drift in real time.</summary>
    double Result(double input, double dtSeconds) => Result(input);
    /// <summary>Compute the correction with everything known about the frame.</summary>
    double Result(double input, in GuideFrameInfo frame) => Result(input, frame.DtSeconds);
    /// <summary>The correction for a frame without a usable star. Only an
    /// algorithm with a model of the mount has one; the others stand still.</summary>
    double Deduce(double exposureSeconds) => 0.0;
    /// <summary>Guiding starts. The pointing tells an algorithm that keeps a
    /// model of the gear how far the worm turned since guiding stopped.</summary>
    void GuidingStarted(double raHours, PierSide side) => Reset();
    /// <summary>Guiding stopped; what was learned may be kept.</summary>
    void GuidingStopped() { }
    /// <summary>The lock was moved by <paramref name="amountPx"/> on this axis
    /// for a dither. <paramref name="ratePxPerSec"/>: pixels per second of
    /// sidereal motion, so the amount can be read as gear time.</summary>
    void Dithered(double amountPx, double ratePxPerSec) => Reset();
    /// <summary>The settle after a dither or a start ended.</summary>
    void SettleDone(bool success) { }
    /// <summary>Clear internal history.</summary>
    void Reset();
}