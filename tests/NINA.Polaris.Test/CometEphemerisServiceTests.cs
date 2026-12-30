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
using System.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using NINA.Polaris.Services;

namespace NINA.Polaris.Test;

/// <summary>
/// Tests for the comet Keplerian propagator. The positions and the motion are
/// checked against JPL Horizons; the rest guards against regressions:
///   - The service starts and loads the curated comets.json
///   - Position output is finite (no NaN from a borked Kepler iteration)
///   - Geocentric distance is in a plausible AU range
///   - Magnitude estimate doesn't blow up when r or Δ are near typical values
/// AstronomyEngine's own test suite covers Earth's heliocentric vector
/// accuracy that we depend on; here we just guard against regressions in
/// our orbit math and JSON loading.
/// </summary>
[TestFixture]
public class CometEphemerisServiceTests {

    private CometEphemerisService MakeService() {
        var env = new TestEnv();
        // Point the downloaded-elements override at a path that does not
        // exist, so these tests keep exercising the BUNDLED file regardless of
        // whether the machine running them has ever refreshed from JPL.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Sky:CometElementsPath"] = Path.Combine(Path.GetTempPath(),
                "polaris-test-no-such-comets-" + Guid.NewGuid().ToString("N") + ".json")
        }).Build();
        return new CometEphemerisService(env, config, NullLogger<CometEphemerisService>.Instance);
    }

    [Test]
    public void LoadComets_FindsCuratedList() {
        var sut = MakeService();
        Assert.That(sut.AllComets, Is.Not.Empty, "comets.json should ship with at least a few entries");
        Assert.That(sut.AllComets.Any(c => c.Name.StartsWith("1P")), "Halley should be in the curated list");
    }

    // Elements from the JPL Small-Body Database (full precision) and positions
    // from JPL Horizons (astrometric RA/Dec, ICRF, DE441), both read on
    // 2026-12-30. C/2026 X2 crosses the sky at 5" a minute.
    private static CometElements Jpl(string name, double epoch, double tp, double q, double e, double i, double node, double peri) => new() {
        Name = name, Q = q, E = e, I = i, OmegaNode = node, ArgPeriapsis = peri, H = 10, N = 10, Epoch = epoch,
        Tperi = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(tp - 2451545.0).ToString("yyyy-MM-ddTHH:mm:ss.fff")
    };
    private static readonly CometElements X2 = Jpl("C/2026 X2 (Liao-Gao)", 2461384.5, 2461421.021847968312, .6742995306868805,
        1.005852841714685, 123.8590872010159, 211.6459798358468, 105.1407035569068);
    private static readonly CometElements A2 = Jpl("C/2026 A2 (Bok)", 2461281.5, 2461396.852360685625, 1.937777864096091,
        .9976593524905686, 82.30577095171235, 206.5879585955151, 155.9375937130941);
    private static readonly CometElements P161 = Jpl("161P/Hartley-IRAS", 2459819.5, 2461372.575277929114, 1.271455461135705,
        .8352814944627391, 95.80237665086428, 1.582927698640991, 47.00425858597641);
    // Fitted to an earlier return: 2023 for Encke, 2015 for the other two.
    private static CometElements Earlier(string name, string tperi, double epoch, double q, double e, double i, double node, double peri)
        => new() { Name = name, Tperi = tperi, Epoch = epoch, Q = q, E = e, I = i, OmegaNode = node, ArgPeriapsis = peri, H = 10, N = 10 };
    private static readonly CometElements P2 = Earlier("2P/Encke", "2023-10-22T13:37:16.482", 2460750.5, 0.339196132360472,
        0.8470857651429065, 11.34290090487419, 334.0135507463909, 187.2805398546573);
    private static readonly CometElements P10 = Earlier("10P/Tempel 2", "2015-11-14T08:28:37.585", 2458211.5, 1.415686928970722,
        0.5377289538617454, 12.03432917325523, 117.7954355601268, 195.4938775684155);
    private static readonly CometElements P67 = Earlier("67P/Churyumov-Gerasimenko", "2015-08-13T02:07:40.034", 2457305.5, 1.243265640702404,
        0.6409081308996354, 7.040294937543767, 50.13557377155012, 12.79824970228189);
    private static readonly CometSite Site = new(-30, -70, 2000);
    private static readonly DateTime Day = new(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    private static (double East, double North) Off(CometPosition p, double raDeg, double decDeg)
        => ((p.RaHours * 15 - raDeg) * 3600 * Math.Cos(decDeg * Math.PI / 180), (p.DecDeg - decDeg) * 3600);

    // comet, topocentric, RA and Dec at 0 h and 8 h UT, tolerance of the position
    private static readonly object[] Horizons = {
        new object[] { X2, false, 253.416825837, 12.462424377, 254.088201261, 12.727554994, 2.0 },
        new object[] { X2, true, 253.415334626, 12.463276034, 254.090291918, 12.728610522, 2.0 },
        new object[] { A2, false, 345.603413257, 14.855467334, 345.789675635, 14.699674174, 2.0 },
        // Elements of 2022: without the planets this is 2800" off.
        new object[] { P161, false, 286.389044021, 25.694377959, 286.374328347, 25.769492755, 60.0 },
        new object[] { P2, false, 338.132697767, 3.613195942, 338.128300921, 3.579687820, 1.0 },
        new object[] { P10, false, 12.075070085, -9.360127853, 12.201362252, -9.271381307, 6.0 },
        new object[] { P67, false, 277.462938279, -25.965844298, 277.560585488, -25.961934898, 20.0 },
    };

    [TestCaseSource(nameof(Horizons))]
    public void PositionAndMotion_AgreeWithHorizons(CometElements c, bool topocentric,
            double ra0, double dec0, double ra8, double dec8, double tolerance) {
        c = CometOrbit.BringTo([c], 2461405.5)[0];
        var sut = MakeService();
        CometSite? site = topocentric ? Site : null;
        var at0 = Off(sut.Compute(c, Day, site), ra0, dec0);
        var at8 = Off(sut.Compute(c, Day.AddHours(8), site), ra8, dec8);
        TestContext.Out.WriteLine($"{c.Name}: 0h {at0.East:F2}\" {at0.North:F2}\"  8h {at8.East:F2}\" {at8.North:F2}\"");
        Assert.That(Math.Sqrt(at0.East * at0.East + at0.North * at0.North), Is.LessThan(tolerance));
        // What a stack on the comet needs: the displacement, not the position.
        double e = at8.East - at0.East, n = at8.North - at0.North;
        Assert.That(Math.Sqrt(e * e + n * n), Is.LessThan(0.5), "arcseconds of drift in 8 hours");
    }

    [Test]
    public void ElementsAndState_RoundTrip([Values(0.0001, 0.5, 0.9799, 0.9801, 0.9997, 1.0, 1.0006, 1.2)] double e,
                                           [Values(-300.0, -20.0, 0.5, 250.0)] double days) {
        var c = Jpl("X", 2461400.5, 2461400.5 - days, 1.1, e, 40, 200, 100);
        var back = CometOrbit.FromState(c, CometOrbit.StateAt(c, 2461400.5), 2461400.5)!;
        Assert.That(back.Q, Is.EqualTo(c.Q).Within(1e-8));
        Assert.That(back.E, Is.EqualTo(c.E).Within(1e-8));
        Assert.That(back.I, Is.EqualTo(c.I).Within(1e-6));
        Assert.That(back.OmegaNode, Is.EqualTo(c.OmegaNode).Within(1e-6));
        var a = CometOrbit.StateAt(c, 2461430.5); var b = CometOrbit.StateAt(back, 2461430.5);
        Assert.That(new[] { b.x, b.y, b.z }, Is.EqualTo(new[] { a.x, a.y, a.z }).Within(2e-7));
    }

    [Test]
    public void Motion_IsTheSpeedOnTheSky() {
        var (speed, pa) = MakeService().Motion(X2, Day.AddHours(4));
        // Horizons, 0 h to 8 h: 2357" east, 954" north in 480 minutes.
        Assert.That(speed, Is.EqualTo(5.30).Within(0.05));
        Assert.That(pa, Is.EqualTo(68.0).Within(0.5));
    }

    [TestCase("C/2026 X2", "C/2026 X2 (Liao-Gao)")]
    [TestCase("2026x2", "C/2026 X2 (Liao-Gao)")]
    [TestCase("liao", "C/2026 X2 (Liao-Gao)")]
    [TestCase("Liao-Gao", "C/2026 X2 (Liao-Gao)")]
    [TestCase("161P", "161P/Hartley-IRAS")]
    [TestCase("161P/Hartley-IRAS", "161P/Hartley-IRAS")]
    [TestCase("hartl", "161P/Hartley-IRAS")]
    [TestCase("M31", null)]
    [TestCase("X2", null)]
    [TestCase("2026", null)]
    [TestCase("", null)]
    public void Find_ByDesignationOrName(string query, string? expected) {
        var sut = WithComets(X2, A2, P161);
        Assert.That(sut.Find(query).Select(c => c.Name).FirstOrDefault(), Is.EqualTo(expected));
    }

    [Test]
    public void MpcFormat_HasTheColumnsOfTheBundledFile() {
        var lines = WithComets(X2, P161).ToMpcFormat(Day).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Has.Length.EqualTo(2));
        var x = lines[0];
        Assert.That(x[4], Is.EqualTo('C'));
        Assert.That(x[14..29], Is.EqualTo("2027 01 15.5277"), "15.5218 and the 8.4 minutes the light takes");
        Assert.That(x[30..39].Trim(), Is.EqualTo("0.674300"));
        Assert.That(x[41..49], Is.EqualTo("1.005853"));
        Assert.That(x[51..59], Is.EqualTo("105.1407"));
        Assert.That(x[61..69], Is.EqualTo("211.6460"));
        Assert.That(x[71..79], Is.EqualTo("123.8591"));
        Assert.That(x[81..89], Is.EqualTo("20261231"));
        Assert.That(x[96..100], Is.EqualTo(" 4.0"));
        Assert.That(x[102..158].Trim(), Is.EqualTo("C/2026 X2 (Liao-Gao)"));
        Assert.That(lines[1][..5], Is.EqualTo("0161P"));
    }

    private CometEphemerisService WithComets(params CometElements[] comets) {
        var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "comets-" + Guid.NewGuid().ToString("N") + ".json");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sky:CometElementsPath"] = path }).Build();
        var sut = new CometEphemerisService(new TestEnv(), config, NullLogger<CometEphemerisService>.Instance);
        try { sut.ReplaceElements(comets, "jpl", DateTime.UtcNow); } finally { File.Delete(path); }
        return sut;
    }

    [Test]
    public void Compute_ProducesFiniteCoords_ForAllCurated() {
        var sut = MakeService();
        var when = new DateTime(2026, 5, 21, 0, 0, 0, DateTimeKind.Utc);
        foreach (var c in sut.AllComets) {
            var p = sut.Compute(c, when);
            Assert.That(double.IsFinite(p.RaHours),  $"{c.Name} RA must be finite");
            Assert.That(double.IsFinite(p.DecDeg),   $"{c.Name} Dec must be finite");
            Assert.That(p.RaHours, Is.InRange(0, 24));
            Assert.That(p.DecDeg,  Is.InRange(-90, 90));
            Assert.That(p.GeoDistanceAu, Is.GreaterThan(0).And.LessThan(50),
                $"{c.Name} geocentric distance implausible: {p.GeoDistanceAu} AU");
            Assert.That(p.HelioDistanceAu, Is.GreaterThan(0).And.LessThan(50),
                $"{c.Name} heliocentric distance implausible: {p.HelioDistanceAu} AU");
        }
    }

    [Test]
    public void Compute_MagnitudeFormula_PlausibleForKnownComet() {
        var sut = MakeService();
        var encke = sut.AllComets.First(c => c.Name == "2P/Encke");
        // Around the 2027 perihelion Encke should be bright (~mag 8).
        var atPerihelion = new DateTime(2027, 2, 10, 12, 0, 0, DateTimeKind.Utc);
        var p = sut.Compute(encke, atPerihelion);
        Assert.That(p.EstimatedMagnitude, Is.LessThan(15),
            "Encke near perihelion should be brighter than mag 15");
    }

    /// <summary>
    /// Minimal IWebHostEnvironment stub pointing at the real wwwroot in
    /// the source tree, which is where comets.json actually lives.
    /// </summary>
    internal static IWebHostEnvironment Env() => new TestEnv();

    private class TestEnv : IWebHostEnvironment {
        public string WebRootPath { get; set; } = LocateWwwroot();
        public IFileProvider WebRootFileProvider { get; set; } = null!;
        public string ApplicationName { get; set; } = "tests";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
        public string ContentRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Test";

        private static string LocateWwwroot() {
            // Primary: walk up from THIS SOURCE FILE (tests/NINA.Polaris.Test/…)
            // to the repo root. Walking up from AppContext.BaseDirectory broke
            // whenever the test run used `--artifacts-path` (bin/ redirected to
            // a temp dir outside the repo), which made comets.json "missing"
            // and these tests fail for a purely environmental reason.
            var fromSource = WalkUpFor(SourceDir());
            if (fromSource != null) return fromSource;
            // Fallback: the classic bin-relative walk (works for plain builds).
            return WalkUpFor(AppContext.BaseDirectory) ?? "wwwroot";
        }

        private static string? WalkUpFor(string start) {
            var dir = start;
            for (var i = 0; i < 8; i++) {
                var candidate = Path.Combine(dir, "src", "NINA.Polaris", "wwwroot");
                if (Directory.Exists(candidate)) return candidate;
                dir = Path.GetDirectoryName(dir) ?? "";
                if (string.IsNullOrEmpty(dir)) break;
            }
            return null;
        }

        private static string SourceDir(
            [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
            => Path.GetDirectoryName(sourceFile) ?? "";
    }
}