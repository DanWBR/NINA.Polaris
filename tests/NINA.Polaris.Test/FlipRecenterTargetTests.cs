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
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.Image.ImageData;
using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// The LIVE auto-flip recentres on the stack's field, not on the mount's
/// coordinates. On 2026-12-04 two ZWO AM3s with a rough polar alignment
/// reported a field 2 and 3 degrees from where the camera pointed; the flip
/// recentred on those coordinates, and every frame after it was rejected.
/// </summary>
[TestFixture]
public class FlipRecenterTargetTests {

    // The SQA85 night: the mount said 6.5127h / +2.894, the stack's
    // reference field was solved at 6.5390h / +4.898.
    private const double MountRa = 6.5127, MountDec = 2.894;
    private const double RefRa = 6.5390, RefDec = 4.898;

    [Test]
    public void WithoutASkyTarget_TheFlipUsesTheMountCoordinates() {
        var p = MeridianFlipService.PlanFlipTargets(MountRa, MountDec, null, null);
        Assert.That(p, Is.EqualTo((MountRa, MountDec, MountRa, MountDec)));
    }

    [Test]
    public void AfterASolveAndSync_ItSlewsAndRecentresOnTheReferenceField() {
        var p = MeridianFlipService.PlanFlipTargets(MountRa, MountDec,
            new FlipSkyTarget(RefRa, RefDec, SolveAndSyncFirst: true), (6.5401, 4.881));
        Assert.That(p, Is.EqualTo((RefRa, RefDec, RefRa, RefDec)));
    }

    [Test]
    public void WithoutAReference_ItRecentresOnTheFieldSolvedBeforeTheFlip() {
        var p = MeridianFlipService.PlanFlipTargets(MountRa, MountDec,
            new FlipSkyTarget(null, null, SolveAndSyncFirst: true), (6.5401, 4.881));
        Assert.That(p, Is.EqualTo((6.5401, 4.881, 6.5401, 4.881)));
    }

    [Test]
    public void WhenTheSolveFails_TheMountReslewsOnItsOwnCoordinatesButRecentresOnTheReference() {
        // Unsynced, the mount only knows its own frame, so the flip slew stays
        // there; the recentre (solve, sync, then move) still goes to the stack.
        var p = MeridianFlipService.PlanFlipTargets(MountRa, MountDec,
            new FlipSkyTarget(RefRa, RefDec, SolveAndSyncFirst: true), null);
        Assert.That(p, Is.EqualTo((MountRa, MountDec, RefRa, RefDec)));
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, true)]
    [TestCase(false, true, true)]
    [TestCase(true, true, true)]
    public void TheReferenceIsSolvedForRecenterOrForTheLiveAutoFlip(bool recenter, bool autoFlip, bool expected)
        => Assert.That(LiveStackTriggersService.WantsReferenceSolve(recenter, autoFlip), Is.EqualTo(expected));

    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(3, true)]
    [TestCase(4, false)]
    [TestCase(8, false)]
    [TestCase(9, true)]
    [TestCase(15, true)]
    public void AlignmentFailuresWarnAtTheThirdInARowThenEverySixth(int inARow, bool warns)
        => Assert.That(LiveStackWatchdogService.ShouldWarnAlignmentFailures(inARow), Is.EqualTo(warns));

    [Test]
    public void TheWarningAfterAFlipSaysTheTelescopeIsOnAnotherField() {
        var text = LiveStackWatchdogService.AlignmentFailureMessage(3, afterFlip: true);
        Assert.That(text, Does.Contain("after the meridian flip"));
        Assert.That(text, Does.Contain("different field"));
        Assert.That(text, Does.Not.Contain("—"));
    }

    // ---- the stacker counts failures in a row and clears them on a good frame ----

    private const int W = 900, H = 700;

    private static (double x, double y)[] Field(int seed) {
        var rng = new Random(seed);
        var f = new (double, double)[60];
        for (int i = 0; i < f.Length; i++) f[i] = (30 + rng.NextDouble() * (W - 60), 30 + rng.NextDouble() * (H - 60));
        return f;
    }

    private static BaseImageData Frame((double x, double y)[] stars, double dx = 0, double dy = 0) {
        var data = new ushort[W * H];
        Array.Fill(data, (ushort)100);
        int k = 0;
        foreach (var (sx, sy) in stars) {
            double cx = sx + dx, cy = sy + dy, amp = 1500 + (k++ * 7919 % 97) * 60;
            for (int y = (int)cy - 7; y <= cy + 7; y++)
                for (int x = (int)cx - 7; x <= cx + 7; x++) {
                    if (x < 0 || y < 0 || x >= W || y >= H) continue;
                    double g = amp * Math.Exp(-0.5 * ((x - cx) * (x - cx) + (y - cy) * (y - cy)) / 4.0);
                    data[y * W + x] = (ushort)Math.Min(65535, data[y * W + x] + (int)g);
                }
        }
        return new BaseImageData(data, new ImageProperties { Width = W, Height = H, BitDepth = 16, Channels = 1 });
    }

    [Test]
    public async Task TheStackerCountsAlignmentFailuresInARowAndClearsThemOnAGoodFrame() {
        var svc = new LiveStackingService(new ImageRelayService(NullLogger<ImageRelayService>.Instance),
            NullLogger<LiveStackingService>.Instance);
        int lastEvent = 0;
        svc.AlignmentFailed += n => lastEvent = n;
        svc.Start();

        var sky = Field(5);
        await svc.AddFrameAsync(Frame(sky));
        await svc.AddFrameAsync(Frame(Field(77)));
        await svc.AddFrameAsync(Frame(Field(78)));
        Assert.That(svc.AlignmentFailuresInARow, Is.EqualTo(2));
        Assert.That(lastEvent, Is.EqualTo(2));

        await svc.AddFrameAsync(Frame(sky, 3, -2));
        Assert.That(svc.FrameCount, Is.EqualTo(2), svc.LastRejectReason);
        Assert.That(svc.AlignmentFailuresInARow, Is.EqualTo(0));
    }
}
