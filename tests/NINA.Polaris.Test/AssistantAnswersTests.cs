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
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using NINA.Polaris.Services;
using NINA.Polaris.WebSocket;

namespace NINA.Polaris.Test;

/// <summary>The short answers the assistant reads: tonight's targets and what
/// is going on in the session.</summary>
[TestFixture]
public class AssistantAnswersTests {

    private static TonightCandidate Item(string category, string name, int score, string type = "Nebula",
            string? common = null, double? mag = 8, string? catalog = null) =>
        new(category, name, common, type, 5, 10, mag, null, 20, null, 45, 180, 60, DateTime.UtcNow, score,
            null, null, null, catalog);

    [Test]
    public void Brief_KeepsTheLimit_AndEveryKindGetsAPlace() {
        var items = new List<TonightCandidate>();
        for (int i = 0; i < 40; i++) items.Add(Item("Dso", $"LBN {i}", 90 - i, "Bright Nebula", mag: null, catalog: "LBN"));
        for (int i = 0; i < 20; i++) items.Add(Item("Dso", $"NGC {i}", 50 - i, "Open Cluster", "A cluster"));
        for (int i = 0; i < 20; i++) items.Add(Item("Dso", $"M{i}", 20 - i, "Spiral Galaxy", catalog: "Messier"));
        items.Add(Item("Dso", "HD 1", 99, "Double Star"));

        var picked = TonightsBestBrief.Pick(items, 12);

        Assert.That(picked, Has.Count.EqualTo(12));
        Assert.That(picked.Count(i => i.Type == "Spiral Galaxy"), Is.GreaterThanOrEqualTo(4));
        Assert.That(picked.Count(i => i.Type == "Open Cluster"), Is.GreaterThanOrEqualTo(4));
        Assert.That(picked.Count(i => i.Type == "Bright Nebula"), Is.EqualTo(4));
        Assert.That(picked[0].CommonName, Is.EqualTo("A cluster"), "a name people know goes first");
    }

    [Test]
    public void Brief_AddsMoonPlanetsFavoritesAndOnlyBrightComets() {
        var items = new List<TonightCandidate> {
            Item("Moon", "Moon", 100), Item("Planet", "Jupiter", 90), Item("Favourite", "Mine", 10),
            Item("Notable", "A magnetar", 95), Item("Dso", "M42", 35),
            Item("Comet", "Faint", 3, mag: 16), Item("Comet", "Bright", 2, mag: 7), Item("Comet", "Unknown", 1, mag: null),
        };
        Assert.That(TonightsBestBrief.Pick(items, 5).Select(i => i.Name),
            Is.EqualTo(new[] { "Moon", "Jupiter", "Mine", "Bright", "M42" }));
    }

    [Test]
    public void Summary_TakesTheAskedFields_AndDropsTheEmptyOnes() {
        var block = new { Guiding = true, RmsTotal = 0.123456, LastAlert = (string?)null, Secret = 1, Bad = double.NaN };
        var o = SessionSummary.Pick(block, new[] { "guiding", "rmsTotal", "lastAlert", "bad" })!;
        Assert.That(o.ToJsonString(), Is.EqualTo("{\"guiding\":true,\"rmsTotal\":0.123}"));
        Assert.That(SessionSummary.Pick(null, Array.Empty<string>()), Is.Null);
        Assert.That(SessionSummary.Pick(new { }, Array.Empty<string>()), Is.Null);
    }
}
