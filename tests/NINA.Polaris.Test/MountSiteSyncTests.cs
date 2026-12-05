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
using System.Runtime.CompilerServices;
using NUnit.Framework;
using S = NINA.Polaris.Services.MountSiteSyncService;

namespace NINA.Polaris.Test;

[TestFixture]
public class MountSiteSyncTests {
    private static string Here([CallerFilePath] string p = "") => p;

    [Test]
    public void ANightRunsFromNoonToNoon() {
        Assert.Multiple(() => {
            Assert.That(S.NightKey(new DateTime(2026, 11, 9, 19, 0, 0)), Is.EqualTo("2026-11-09"));
            Assert.That(S.NightKey(new DateTime(2026, 11, 10, 2, 30, 0)), Is.EqualTo("2026-11-09"),
                "after midnight still belongs to the evening before");
            Assert.That(S.NightKey(new DateTime(2026, 11, 10, 11, 59, 0)), Is.EqualTo("2026-11-09"));
            Assert.That(S.NightKey(new DateTime(2026, 11, 10, 12, 0, 0)), Is.EqualTo("2026-11-10"));
        });
    }

    [Test]
    public void EachChoiceSendsWhatItSays() {
        Assert.Multiple(() => {
            Assert.That(S.SendsTime("both") && S.SendsLocation("both"));
            Assert.That(S.SendsTime("time") && !S.SendsLocation("time"));
            Assert.That(!S.SendsTime("location") && S.SendsLocation("location"));
            Assert.That(!S.SendsTime("none") && !S.SendsLocation("none"));
        });
    }

    // 2026-12-04 on the SQA85: the host booted a year behind, the mount
    // connected, and the answer was kept for the night 2025-11-25 one second
    // after a client set the clock. These cover what happens once the clock
    // is set.

    [Test]
    public void APromptOpenedOnTheWrongDateClosesWhenTonightAlreadyHasAnAnswer() =>
        Assert.That(S.DecideAfterClockSet(promptOpen: true, nightNow: "2026-12-04",
            savedNight: "2026-12-04", savedChoice: "both", appliedChoice: null),
            Is.EqualTo(S.AfterClockSet.ApplySaved));

    [Test]
    public void APromptStaysOpenWhenTonightHasNoAnswerYet() =>
        Assert.That(S.DecideAfterClockSet(promptOpen: true, nightNow: "2026-12-04",
            savedNight: "2026-12-03", savedChoice: "both", appliedChoice: null),
            Is.EqualTo(S.AfterClockSet.Nothing));

    [Test]
    public void AChoiceAppliedOnTheWrongDateIsKeptUnderTheCorrectedNight() =>
        Assert.That(S.DecideAfterClockSet(promptOpen: false, nightNow: "2026-12-04",
            savedNight: "2025-11-25", savedChoice: "time", appliedChoice: "time"),
            Is.EqualTo(S.AfterClockSet.Rekey));

    [Test]
    public void WithoutAMountChoiceTheClockChangeDoesNotTouchTheMount() =>
        Assert.That(S.DecideAfterClockSet(promptOpen: false, nightNow: "2026-12-04",
            savedNight: "2026-12-04", savedChoice: "both", appliedChoice: null),
            Is.EqualTo(S.AfterClockSet.Nothing));

    [Test]
    public void ThePromptReadsTheHostClockOnEveryTick() {
        var src = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src", "NINA.Polaris");
        var cs = File.ReadAllText(Path.Combine(src, "WebSocket", "Status", "EquipmentStatusContributor.cs"));
        Assert.That(cs, Does.Contain("polarisUtc = DateTime.UtcNow.ToString(\"o\")"));
    }

    [Test]
    public void ThePromptIsAnsweredFromAnyClientThroughTheStatusStream() {
        var src = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src", "NINA.Polaris", "wwwroot");
        var js = File.ReadAllText(Path.Combine(src, "js", "app.js"));
        var html = File.ReadAllText(Path.Combine(src, "index.html"));
        Assert.Multiple(() => {
            Assert.That(js, Does.Contain("this.mountSiteSync = msg.mountSiteSync"));
            Assert.That(js, Does.Contain("'/api/telescope/site-sync'"));
            foreach (var c in S.Choices)
                Assert.That(html, Does.Contain($"answerMountSiteSync('{c}')"), c);
        });
    }
}
