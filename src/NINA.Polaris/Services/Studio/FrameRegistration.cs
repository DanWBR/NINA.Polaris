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

/// <summary>Star registration for the STUDIO stacks, where the frames may come
/// from any part of a night, or from several.</summary>
internal static class FrameRegistration {
    /// <summary>
    /// The transform that puts a frame onto the reference, or null.
    ///
    /// <para><see cref="StarMatcher.Match"/> looks for a shift and a small
    /// rotation. Subs from the other side of a meridian flip, or from an alt-az
    /// mount, are turned further than that: they were dropped, or stacked on a
    /// chance match of three stars. So when it finds nothing, or something that
    /// few stars agree with, the search over all rotations gets a say. If that
    /// one doesn't find the field either, the first answer stands.</para>
    /// </summary>
    public static AffineTransform? Register(List<DetectedStar> reference, List<DetectedStar> stars,
                                            int width, int height, double maxShift = 50) {
        var t = StarMatcher.Match(reference, stars, maxSearchRadius: maxShift);
        if (t != null) {
            var (inliers, overlap) = LiveStackingService.AlignmentSupport(reference, stars, t, width, height);
            if (LiveStackingService.IsSupported(inliers, overlap)) return t;
        }
        return StarMatcher.MatchAnyRotation(reference, stars) ?? t;
    }
}
