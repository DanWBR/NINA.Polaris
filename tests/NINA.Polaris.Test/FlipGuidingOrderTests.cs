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
using System.IO;
using System.Runtime.CompilerServices;
using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// The LIVE flip loses no frame: the loop holds an exposure the flip would cut
/// short, the flip waits for the one in progress while guiding continues, and
/// the next exposure starts after guiding has started again and settled. On
/// 2026-12-05 both rigs paused guiding at the flip time with 80 and 145 s of a
/// 300 s exposure still to go, and that frame was dropped.
/// </summary>
[TestFixture]
public class FlipGuidingOrderTests {
    private static string Here([CallerFilePath] string p = "") => p;
    private static readonly DateTime Now = new(2026, 12, 5, 4, 10, 0, DateTimeKind.Utc);

    [Test]
    public void AnExposureThatWouldRunIntoTheFlipIsHeld() =>
        Assert.That(MeridianFlipService.HoldLiveExposureForFlip(Now, Now.AddSeconds(220), 300), Is.True);

    [Test]
    public void AnExposureThatEndsBeforeTheFlipStarts() =>
        Assert.That(MeridianFlipService.HoldLiveExposureForFlip(Now, Now.AddSeconds(400), 300), Is.False);

    [Test]
    public void TheHoldLastsALittlePastTheFlipTimeThenImagingGoesOn() {
        Assert.Multiple(() => {
            Assert.That(MeridianFlipService.HoldLiveExposureForFlip(Now, Now.AddSeconds(-30), 300), Is.True);
            Assert.That(MeridianFlipService.HoldLiveExposureForFlip(Now, Now.AddSeconds(-120), 300), Is.False);
            Assert.That(MeridianFlipService.HoldLiveExposureForFlip(Now, null, 300), Is.False);
        });
    }

    [Test]
    public void AFlipIsArmedForATargetStillEastOrOneWatchedCrossing() {
        Assert.Multiple(() => {
            Assert.That(MeridianFlipAutoLiveService.LiveFlipDueAt(Now, false, false, -0.5, 0.6, null),
                Is.EqualTo(Now.AddHours(0.6)));
            Assert.That(MeridianFlipAutoLiveService.LiveFlipDueAt(Now, true, false, 0.05, 0.05, null),
                Is.EqualTo(Now.AddHours(0.05)));
        });
    }

    [Test]
    public void NoFlipIsArmedForATargetAcquiredWestOrAlreadyFlipped() {
        Assert.Multiple(() => {
            Assert.That(MeridianFlipAutoLiveService.LiveFlipDueAt(Now, false, false, 0.5, -0.4, null), Is.Null);
            Assert.That(MeridianFlipAutoLiveService.LiveFlipDueAt(Now, true, true, 0.3, -0.2, null), Is.Null);
        });
    }

    [Test]
    public void AfterAnAttemptThatDidNotFlipTheNextOneIsAtTheRetryTime() =>
        Assert.That(MeridianFlipAutoLiveService.LiveFlipDueAt(Now, true, false, 0.2, -0.1, Now.AddMinutes(2)),
            Is.EqualTo(Now.AddMinutes(2)));

    [Test]
    public void TheFlipWaitsForTheExposureBeforeItStopsGuidingAndRestartsGuidingAfter() {
        var src = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..",
            "src", "NINA.Polaris", "Services", "MeridianFlipService.cs"));
        int body = src.IndexOf("FlipSkyTarget? sky, CancellationToken ct) {", StringComparison.Ordinal);
        int wait = src.IndexOf("await WaitForExposureIdleAsync(_cts!.Token);", body, StringComparison.Ordinal);
        int stop = src.IndexOf("await guider.StopAsync()", body, StringComparison.Ordinal);
        int restart = src.IndexOf("await RestartGuidingAsync(guider, waitForSettle: true, _cts.Token);", stop, StringComparison.Ordinal);
        Assert.Multiple(() => {
            Assert.That(body, Is.GreaterThan(0));
            Assert.That(wait, Is.GreaterThan(body));
            Assert.That(stop, Is.GreaterThan(wait), "guiding must keep running until the exposure ends");
            Assert.That(restart, Is.GreaterThan(stop));
            Assert.That(src, Does.Not.Contain("guider.PauseAsync()"));
        });
    }
}
