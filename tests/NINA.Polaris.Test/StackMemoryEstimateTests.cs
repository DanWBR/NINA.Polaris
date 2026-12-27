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

using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// Pins the live-stack memory estimate to measurements. It is what the
/// stacking-resolution dropdown shows and what Auto picks against, so an
/// estimate that is too low gets the process killed in the middle of the night
/// on a choice the UI endorsed, and one that is too high throws away resolution
/// the board could have given: the previous one refused every option on a 2 GB
/// board, and Auto went to 1:4 whatever the camera.
///
/// Bench (2026-12-27): the whole server in a Linux virtual machine, stacking
/// 26 MP subs of an ASI2600MC Pro, or an 11.7 MP crop of them, one every two to
/// three seconds, with a client connected and every sub saved. Rejection and
/// frame weights on, no masters. Peak RSS from /proc.
/// </summary>
[TestFixture]
public class StackMemoryEstimateTests {

    private const long Mib = 1024 * 1024;
    private const long TwoGig = 1971 * Mib, FourGig = 3919 * Mib;
    private const long Mp26 = 6248L * 4176, Mp12 = 4188L * 2792;
    private static readonly LiveStackingService.StackCostOptions Defaults = new(Rejection: true, Weighting: true, Calibration: false);

    // sensor pixels, stacking resolution, colour, RAM, measured peak in MiB
    private static readonly object[] Measured = {
        new object[] { Mp12, 1, true, TwoGig, 1009L },
        new object[] { Mp26, 1, true, TwoGig, 1496L },
        new object[] { Mp26, 2, true, TwoGig, 1114L },
        new object[] { Mp12, 1, true, FourGig, 1132L },
        new object[] { Mp26, 1, true, FourGig, 1654L },
        new object[] { Mp26, 2, true, FourGig, 1236L },
        new object[] { Mp12, 1, false, TwoGig, 1052L },
        new object[] { Mp26, 1, false, TwoGig, 1777L },
        new object[] { Mp26, 2, false, TwoGig, 1115L },
    };

    [TestCaseSource(nameof(Measured))]
    public void EstimateTracksTheMeasuredPeak(long pixels, int bin, bool colour, long ram, long measuredMib) {
        long estimate = LiveStackingService.EstimateStackBytes(pixels, bin, colour, ram, Defaults) / Mib;
        Assert.That(estimate, Is.EqualTo(measuredMib).Within(8).Percent);
    }

    private static int Auto(long pixels, bool colour, long ram) =>
        LiveStackingService.ResolveAutoBinning(pixels, colour, ram, Defaults);

    /// <summary>Each of these ran in the bench without coming near the limit.</summary>
    [Test]
    public void ASmallBoardGetsTheResolutionItCanRun() {
        Assert.That(Auto(3840L * 2160, true, TwoGig), Is.EqualTo(1), "8.3 MP colour on 2 GB");
        Assert.That(Auto(Mp12, true, TwoGig), Is.EqualTo(1), "11.7 MP colour on 2 GB");
        Assert.That(Auto(Mp12, false, TwoGig), Is.EqualTo(1), "11.7 MP mono on 2 GB");
        Assert.That(Auto(Mp26, true, FourGig), Is.EqualTo(1), "26 MP colour on 4 GB");
    }

    /// <summary>26 MP at 1:1 ran on 2 GB too, but it left less than 500 MB for the system,
    /// the drivers and ASTAP together, which is not enough on a real board.</summary>
    [Test]
    public void AStackThatWouldLeaveNoRoomForTheRestIsNotPicked() {
        Assert.That(Auto(Mp26, true, TwoGig), Is.EqualTo(2));
        Assert.That(Auto(Mp26, false, TwoGig), Is.EqualTo(2));
        Assert.That(Auto(9576L * 6388, true, FourGig), Is.EqualTo(2), "61 MP colour on 4 GB");
    }

    [Test]
    public void AutoPicksAResolutionItsOwnEstimateAllows() {
        foreach (var ramGib in new[] { 2, 4, 8, 16 }) {
            long ram = ramGib * 1024L * Mib;
            foreach (long pixels in new[] { 2_000_000, Mp12, Mp26, 61_000_000 }) {
                int bin = Auto(pixels, true, ram);
                Assert.That(bin, Is.AnyOf(1, 2, 4));
                if (bin != 4)
                    Assert.That(LiveStackingService.EstimateStackBytes(pixels, bin, true, ram, Defaults),
                        Is.LessThanOrEqualTo(LiveStackingService.StackBudgetBytes(ram)), $"{pixels} px on {ramGib} GiB");
            }
        }
    }

    /// <summary>The subs keep the sensor's size whatever the stacking
    /// resolution, so 1:4 can't cost a quarter of 1:1.</summary>
    [Test]
    public void SmallerResolutionsCostLessButKeepTheCostOfTheSubs() {
        long full = LiveStackingService.EstimateStackBytes(Mp26, 1, true, FourGig, Defaults);
        long half = LiveStackingService.EstimateStackBytes(Mp26, 2, true, FourGig, Defaults);
        long quarter = LiveStackingService.EstimateStackBytes(Mp26, 4, true, FourGig, Defaults);
        Assert.That(half, Is.LessThan(full));
        Assert.That(quarter, Is.LessThan(half));
        Assert.That(quarter, Is.GreaterThan(LiveStackingService.StackFloorBytes + Mp26 * 14));
    }

    [Test]
    public void MastersCountAgainstTheBudget() {
        long without = LiveStackingService.EstimateStackBytes(Mp26, 2, true, TwoGig, Defaults);
        long with = LiveStackingService.EstimateStackBytes(Mp26, 2, true, TwoGig, Defaults with { Calibration = true });
        Assert.That(with - without, Is.EqualTo(Mp26 * 6));
    }
}
