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
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.Image.FileFormat.FITS;
using NINA.Image.ImageData;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Studio;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// STUDIO with a comet chosen, on rendered lights where it is known what is a
/// star and what is the comet: the masters have to give each one back.
/// </summary>
[TestFixture]
public class CometSeparationTests {
    private const int W = 700, H = 460, Lights = 24;
    private const double Scale = 2.0;                 // arcseconds per pixel
    private const double Sky = 2000, Nucleus = 3000;
    private static readonly DateTime Start = new(2026, 12, 31, 4, 0, 0, DateTimeKind.Utc);
    private static readonly (double X, double Y, double Flux)[] Stars = MakeStars();

    private CometEphemerisService _comets = null!;
    private WcsInfo _wcs = null!;
    private string _dir = "";

    private static (double, double, double)[] MakeStars() {
        var r = new Random(11);
        return Enumerable.Range(0, 90).Select(_ => (r.NextDouble() * (W + 80) - 40, r.NextDouble() * (H + 80) - 40, 1500 + r.NextDouble() * 20000)).ToArray();
    }

    [SetUp]
    public void SetUp() {
        _dir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "comet-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _comets = new CometEphemerisService(CometEphemerisServiceTests.Env(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sky:CometElementsPath"] = Path.Combine(_dir, "c.json") }).Build(),
            NullLogger<CometEphemerisService>.Instance);
        _comets.ReplaceElements([new CometElements {
            Name = "C/2026 X2 (Liao-Gao)", Tperi = "2027-01-15T12:31:27", Q = .6742995306868805, E = 1.005852841714685,
            I = 123.8590872010159, OmegaNode = 211.6459798358468, ArgPeriapsis = 105.1407035569068, H = 15.6, N = 4.5 }], "jpl", DateTime.UtcNow);
        var p = _comets.Compute(_comets.AllComets[0], Start.AddMinutes(Lights));
        // Rotated by 35 degrees and mirrored.
        double s = Scale / 3600, c = Math.Cos(35 * Math.PI / 180), n = Math.Sin(35 * Math.PI / 180);
        _wcs = WcsHeaders.FromCdMatrix(p.RaHours * 15 + 0.02, p.DecDeg - 0.01, 0, 0, s * c, s * n, -s * n, s * c, W, H);
    }

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    // 0-based pixel of the comet on the first light's grid.
    private (double X, double Y) CometAt(DateTime utc) {
        var p = _comets.Compute(_comets.AllComets[0], utc);
        var (x, y) = _wcs.RaDecToPixel(p.RaHours * 15, p.DecDeg);
        return (x - 1, y - 1);
    }

    // Nucleus, coma and a tail towards +x, in units of the nucleus' peak.
    private static double CometShape(double x, double y) {
        double v = Math.Exp(-(x * x + y * y) / (2 * 2.2 * 2.2)) + 0.15 * Math.Exp(-(x * x + y * y) / (2 * 8.0 * 8));
        if (x > 0) v += 0.10 * Math.Exp(-x / 45) * Math.Exp(-y * y / (2 * Math.Pow(3 + 0.05 * x, 2)));
        return v;
    }

    private sealed record Night(double Comet = Nucleus, bool Changing = false, double Seconds = 110, bool WithTime = true);

    private List<string> WriteLights(Night night, double offX = 0) {
        var paths = new List<string>();
        for (int i = 0; i < Lights; i++) {
            var start = Start.AddMinutes(2 * i);
            var middle = start.AddSeconds(night.Seconds / 2);
            double dx = i == 0 ? 0 : 6 * Math.Sin(i * 2.1), dy = i == 0 ? 0 : 5 * Math.Cos(i * 1.7);
            bool flip = night.Changing && i >= 14;
            double clear = night.Changing ? 1 - 0.25 * Math.Abs(Math.Sin(i * 0.9)) : 1;
            double level = night.Changing ? Sky + 60 * i : Sky, slope = night.Changing ? 8.0 * (i - 12) : 0;
            var at = CometAt(middle);
            at.X += offX;
            var rnd = new Random(100 + i);
            var px = new ushort[W * H];
            var ideal = new double[W * H];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++) {
                    // Where this pixel of the light is on the first one's grid.
                    double gx = flip ? W - 1 - x + dx : x - dx, gy = flip ? H - 1 - y + dy : y - dy;
                    double v = level + slope * (2.0 * x / W - 1) + clear * night.Comet * CometShape(gx - at.X, gy - at.Y);
                    ideal[y * W + x] = v;
                }
            foreach (var (sx, sy, f) in Stars) {
                double px0 = flip ? W - 1 - sx + dx : sx + dx, py0 = flip ? H - 1 - sy + dy : sy + dy;
                for (int y = Math.Max(0, (int)py0 - 9); y <= Math.Min(H - 1, (int)py0 + 9); y++)
                    for (int x = Math.Max(0, (int)px0 - 9); x <= Math.Min(W - 1, (int)px0 + 9); x++)
                        ideal[y * W + x] += clear * f * Math.Exp(-((x - px0) * (x - px0) + (y - py0) * (y - py0)) / (2 * 1.5 * 1.5));
            }
            for (int k = 0; k < px.Length; k++) {
                double g = Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
                px[k] = (ushort)Math.Clamp(ideal[k] + 25 * g, 1, 65535);
            }
            var meta = new ImageMetaData();
            // Polaris stamps the end of the exposure.
            meta.CreationTime = night.WithTime ? start.AddSeconds(night.Seconds) : DateTime.UtcNow;
            meta.Exposure.ExposureTime = night.Seconds;
            meta.Target.Name = "Field";
            var path = Path.Combine(_dir, $"light_{i:00}.fits");
            FITSWriter.Write(new BaseImageData(px, new ImageProperties { Width = W, Height = H, BitDepth = 16, Wcs = i == 0 ? _wcs : null }, meta), path);
            paths.Add(path);
        }
        return paths;
    }

    private BatchStackingService Service(bool solves = true) {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Studio:Directory"] = _dir, ["Profiles:Directory"] = _dir }).Build();
        var profile = new ProfileService(cfg, NullLogger<ProfileService>.Instance);
        profile.Active.ImageOutputDir = _dir;
        var service = new BatchStackingService(new FrameLibraryService(profile, cfg, NullLogger<FrameLibraryService>.Instance),
            profile, NullLogger<BatchStackingService>.Instance, comets: _comets);
        if (solves) service.SolveReference = image => Task.FromResult(SolveRendered(image));
        return service;
    }

    // Any light can be the reference, so say where that one points: its shift
    // against the first is found from the brightest star.
    private PlateSolveResult SolveRendered(BaseImageData image) {
        int best = -1; double sum = double.MaxValue;
        for (int i = 0; i < Lights; i++) {
            double dx = i == 0 ? 0 : 6 * Math.Sin(i * 2.1), dy = i == 0 ? 0 : 5 * Math.Cos(i * 1.7), off = 0;
            foreach (var (sx, sy, f) in Stars.Where(s => s.X is > 30 and < W - 30 && s.Y is > 30 and < H - 30).OrderByDescending(s => s.Flux).Take(12)) {
                double seen = 0, mx = 0, my = 0;
                for (int y = (int)(sy + dy) - 3; y <= (int)(sy + dy) + 4; y++)
                    for (int x = (int)(sx + dx) - 3; x <= (int)(sx + dx) + 4; x++) {
                        double v = Math.Max(0, image.Data[y * W + x] - image.Data[5 * W + 5] - 100); seen += v; mx += v * x; my += v * y;
                    }
                off += seen <= 0 ? 100 : Math.Abs(mx / seen - sx - dx) + Math.Abs(my / seen - sy - dy);
            }
            if (off < sum) { sum = off; best = i; }
        }
        double rx = best == 0 ? 0 : 6 * Math.Sin(best * 2.1), ry = best == 0 ? 0 : 5 * Math.Cos(best * 1.7);
        _refShift = (rx, ry);
        return new PlateSolveResult { Success = true, RaHours = _wcs.RaDeg / 15, DecDeg = _wcs.DecDeg, CrPix1 = _wcs.RefPixelX + rx, CrPix2 = _wcs.RefPixelY + ry,
            CD11 = _wcs.CD11, CD12 = _wcs.CD12, CD21 = _wcs.CD21, CD22 = _wcs.CD22 };
    }
    private (double X, double Y) _refShift;

    private async Task<IntegrationProgress> Run(BatchStackingService service, List<string> paths, string comet = "C/2026 X2") {
        var id = service.StartJob(new BatchStackingService.IntegrationRequest(paths, "Mean", DrizzleScale: 2, OutputDir: Path.Combine(_dir, "out"), Comet: comet));
        for (int i = 0; i < 2400 && service.GetStatus(id)!.InProgress; i++) await Task.Delay(50);
        return service.GetStatus(id)!;
    }

    private static BaseImageData Open(string path) { using var fs = File.OpenRead(path); return FITSReader.Read(fs); }

    // Mean difference to what was rendered, over a disc.
    private static double Mean(ushort[] px, (double X, double Y) at, double radius, Func<double, double, double> truth) {
        double sum = 0; int n = 0;
        for (int y = (int)(at.Y - radius); y <= at.Y + radius; y++)
            for (int x = (int)(at.X - radius); x <= at.X + radius; x++) {
                if (x < 0 || y < 0 || x >= W || y >= H || Math.Pow(x - at.X, 2) + Math.Pow(y - at.Y, 2) > radius * radius) continue;
                sum += px[y * W + x] - truth(x, y); n++;
            }
        return sum / n;
    }

    private double StarsAt(double x, double y)
        => Stars.Sum(s => Math.Abs(s.X + _refShift.X - x) > 9 || Math.Abs(s.Y + _refShift.Y - y) > 9 ? 0
            : s.Flux * Math.Exp(-(Math.Pow(x - s.X - _refShift.X, 2) + Math.Pow(y - s.Y - _refShift.Y, 2)) / (2 * 1.5 * 1.5)));

    [TestCase(false)]
    [TestCase(true, Description = "clouds, a brighter sky every time, a gradient that turns, and a meridian flip")]
    public async Task TheMasters_GiveBackTheStarsAndTheComet(bool changing) {
        var status = await Run(Service(), WriteLights(new Night(Changing: changing)));
        Assert.That(status.Stage, Is.EqualTo("done"), status.Error);
        Assert.That(status.Note, Is.Null);
        Assert.That(status.Combined, Is.EqualTo(Lights));
        var both = Open(status.OutputPath!);
        var stars = Open(status.StarsPath!);
        var comet = Open(status.CometPath!);
        Assert.That(both.Data.Length, Is.EqualTo(W * H), "a comet turns drizzle off");

        // Halfway between the middle of the first exposure and of the last.
        var at = CometAt(Start.AddSeconds(55).AddMinutes(Lights - 1));
        at = (at.X + _refShift.X, at.Y + _refShift.Y);
        double level = comet.Data[3 * W + 3];

        // The scale of the result is the typical light's.
        double clear = Stars.Where(s => s.X is > 40 and < W - 40 && s.Y is > 40 and < H - 40).Select(s => {
            var p = (s.X + _refShift.X, s.Y + _refShift.Y);
            return Mean(stars.Data, p, 1.5, (_, _) => level) / Mean(new ushort[W * H], p, 1.5, (x, y) => -StarsAt(x, y));
        }).OrderBy(v => v).ElementAt(20);
        TestContext.Out.WriteLine($"level {level}, clear {clear:F3}, nucleus {comet.Data[(int)Math.Round(at.Y) * W + (int)Math.Round(at.X)] - level}, expected {clear * Nucleus * CometShape(0, 0):F0}");
        Assert.That(clear, Is.EqualTo(changing ? 0.84 : 0.97).Within(0.12));

        // The comet: nucleus, coma and tail, without a star.
        double Truth(double x, double y) => level + clear * Nucleus * CometShape(x - at.X, y - at.Y);
        double nucleus = Mean(comet.Data, at, 2, (_, _) => level);
        Assert.That(Mean(comet.Data, at, 2, Truth), Is.EqualTo(0).Within(0.05 * nucleus), "nucleus");
        Assert.That(Mean(comet.Data, at, 14, Truth), Is.EqualTo(0).Within(25), "coma");
        Assert.That(Mean(comet.Data, (at.X + 40, at.Y), 5, Truth), Is.EqualTo(0).Within(30), "tail");
        Assert.That(Mean(comet.Data, (at.X + 40, at.Y), 5, (_, _) => level), Is.GreaterThan(70), "tail");
        int stray = Enumerable.Range(0, W * H).Count(i => {
            double x = i % W - at.X, y = i / W - at.Y;
            return Math.Abs(comet.Data[i] - level) > 60 && (x < -40 || x > 200 || Math.Abs(y) > 40);
        });
        Assert.That(stray, Is.LessThan(20), "pixels of stars in the comet's layer");

        // The stars: nothing left along the way the comet went.
        for (int i = 0; i < Lights; i += 3) {
            var p = CometAt(Start.AddMinutes(2 * i).AddSeconds(55));
            p = (p.X + _refShift.X, p.Y + _refShift.Y);
            Assert.That(Mean(stars.Data, p, 5, (x, y) => level + clear * StarsAt(x, y)), Is.EqualTo(0).Within(40), $"trail at light {i}");
        }

        // Both together are the sum.
        int bx = (int)Math.Round(at.X), by = (int)Math.Round(at.Y);
        for (int d = -30; d <= 30; d += 3)
            Assert.That(both.Data[by * W + bx + d], Is.EqualTo(stars.Data[by * W + bx + d] + comet.Data[by * W + bx + d] - level).Within(2));

        using var header = File.OpenRead(status.CometPath!);
        var cards = FITSReader.ReadHeadersOnly(header);
        Assert.That(cards["COMET"].Value, Is.EqualTo("C/2026 X2 (Liao-Gao)"));
        Assert.That(double.Parse(cards["COMETX"].Value, System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(at.X + 1).Within(1.5));
        Assert.That(cards["COMETUTC"].Value, Does.StartWith("2026-12-31T04:23"));
        Assert.That(cards.ContainsKey("CRVAL1"), "the solve goes in the masters");
    }

    [Test]
    public async Task ACometThatDoesNotShow_LeavesTheStarsAndSaysSo() {
        var status = await Run(Service(), WriteLights(new Night(Comet: 0)));
        Assert.That(status.Stage, Is.EqualTo("done"), status.Error);
        Assert.That(status.Note, Does.Contain("isn't visible"));
        Assert.That(status.StarsPath, Is.Null);
        Assert.That(Path.GetFileName(status.OutputPath), Does.Not.Contain("comet"));
        Assert.That(File.Exists(status.OutputPath), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task WithoutASolver_TheHeaderIsEnoughWhenItIsOffByMinutes(bool calibrated) {
        // The comet is 80 px (2.7') from where the header puts it. The light with
        // the header has to be the reference, so all of them get it.
        var paths = WriteLights(new Night(), offX: 80);
        foreach (var p in paths) {
            var image = Open(p);
            FITSWriter.Write(new BaseImageData(image.Data, image.Properties with { Wcs = _wcs }, image.MetaData), p);
        }
        if (calibrated) {
            // The same lights, but with the position as the calibration keeps it.
            foreach (var p in paths) {
                var image = Open(p);
                FITSWriter.Write(new BaseImageData(image.Data, image.Properties with { Wcs = null }, image.MetaData), p,
                    customKeywords: CometLights.PointingCards(_wcs, W, H));
                Assert.That(Open(p).Properties.Wcs, Is.Null, "it must not pass for a solved light");
            }
        }
        var status = await Run(Service(solves: false), paths);
        Assert.That(status.Stage, Is.EqualTo("done"), status.Error);
        Assert.That(status.Note, Is.Null);
        // The masters get a position that has the comet where its orbit says.
        var now = _comets.Compute(_comets.AllComets[0], Start.AddSeconds(55).AddMinutes(Lights - 1));
        var solved = Open(status.OutputPath!).Properties.Wcs!.RaDecToPixel(now.RaHours * 15, now.DecDeg);
        using var header = File.OpenRead(status.CometPath!);
        var cards = FITSReader.ReadHeadersOnly(header);
        var at = CometAt(Start.AddSeconds(55).AddMinutes(Lights - 1));
        double cometX = double.Parse(cards["COMETX"].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.That(cometX, Is.EqualTo(at.X + 81).Within(9));
        Assert.That(solved.pixelX, Is.EqualTo(cometX).Within(0.2));
    }

    [Test]
    public async Task WhatCannotBeFollowed_IsRefusedWithTheReason() {
        var paths = WriteLights(new Night(WithTime: false));
        Assert.That((await Run(Service(), paths)).Error, Does.Contain("Calibrate them again"));
        paths = WriteLights(new Night());
        Assert.That((await Run(Service(), paths, "C/1999 Z9")).Error, Does.Contain("comet list"));
        foreach (var p in paths) {
            var image = Open(p);
            FITSWriter.Write(new BaseImageData(image.Data, image.Properties with { Wcs = null }, image.MetaData), p);
        }
        Assert.That((await Run(Service(solves: false), paths)).Error, Does.Contain("no plate solver"));
        _wcs.DecDeg += 5;
        Assert.That((await Run(Service(), paths)).Error, Does.Contain("isn't in the field"));
        Assert.That(Directory.Exists(Path.Combine(_dir, "out")) && Directory.GetFiles(Path.Combine(_dir, "out")).Length > 0, Is.False);
    }

    // ---- the pieces ----

    private static Dictionary<string, FITSHeaderCard> Header(params (string Key, string Value)[] cards)
        => cards.ToDictionary(c => c.Key, c => new FITSHeaderCard(c.Key, c.Value));

    [Test]
    public void Middle_KnowsWhatDateObsMeans() {
        var polaris = Header(("DATE-OBS", "2026-12-31T04:03:00.000"), ("EXPTIME", "180"), ("SWCREATE", "NINA.Polaris"));
        var other = Header(("DATE-OBS", "2026-12-31T04:00:00"), ("EXPTIME", "180"), ("SWCREATE", "N.I.N.A. 3.1"));
        var expected = new DateTime(2026, 12, 31, 4, 1, 30, DateTimeKind.Utc);
        Assert.That(CometLights.Middle(polaris), Is.EqualTo(expected));
        Assert.That(CometLights.Middle(other), Is.EqualTo(expected));
        Assert.That(CometLights.Middle(Header(("DATE-OBS", "2026-12-31"))), Is.Null);
        Assert.That(CometLights.Middle(Header(("EXPTIME", "180"))), Is.Null);
    }

    [Test]
    public void InField_FindsTheCometInFrontOfTheTelescope() {
        var p = _comets.Compute(_comets.AllComets[0], Start);
        string N(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Dictionary<string, FITSHeaderCard> At(double dec) => Header(("DATE-OBS", "2026-12-31T04:00:00"), ("EXPTIME", "60"),
            ("RA", N(p.RaHours * 15)), ("DEC", N(dec)), ("FOCALLEN", "410"), ("XPIXSZ", "3.76"), ("NAXIS1", "6248"), ("NAXIS2", "4176"));
        var found = CometLights.InField(At(p.DecDeg + 1), _comets, null);
        Assert.That(found.Select(c => c.Name), Is.EqualTo(new[] { "C/2026 X2 (Liao-Gao)" }));
        Assert.That(found[0].AwayDeg, Is.EqualTo(1).Within(0.02));
        Assert.That(CometLights.InField(At(p.DecDeg + 4), _comets, null), Is.Empty);
        Assert.That(CometLights.InField(Header(("DATE-OBS", "2026-12-31T04:00:00")), _comets, null), Is.Empty);
    }

    [Test]
    public void ALightReadAndSavedAgain_KeepsItsTime() {
        var path = WriteLights(new Night())[3];
        var again = Path.Combine(_dir, "again.fits");
        FITSWriter.Write(Open(path), again);
        string Date(string p) { using var fs = File.OpenRead(p); return FITSReader.ReadHeadersOnly(fs)["DATE-OBS"].Value; }
        Assert.That(Date(again), Is.EqualTo("2026-12-31T04:07:50.000").And.EqualTo(Date(path)));
    }

    [Test]
    public void Median_IsTheMiddleValue() {
        var r = new Random(5);
        for (int n = 1; n < 60; n++) {
            var v = Enumerable.Range(0, n).Select(_ => (float)r.Next(20)).ToArray();
            var s = v.OrderBy(x => x).ToArray();
            Assert.That(CometSeparation.Median(v), Is.EqualTo((s[n / 2] + s[(n - 1) / 2]) / 2), $"{n} values");
        }
    }

    [Test]
    public void ClippedMean_LeavesOutWhatIsFarFromTheMedian() {
        float[] v = [100, 101, 99, 100, 102, 98, 5000, 100, 101], w = [1, 1, 1, 1, 1, 1, 1, 1, 1];
        Assert.That(CometSeparation.ClippedMean(v, w, new float[9]), Is.EqualTo(100.1f).Within(0.1f));
        Assert.That(CometSeparation.ClippedMean([10, 20], [1, 3], new float[2]), Is.EqualTo(17.5f));
        Assert.That(CometSeparation.ClippedMean([], [], new float[1]), Is.NaN);
    }
}
