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
using NINA.Core.Enum;
using NINA.Image.FileFormat.FITS;
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Studio;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// Subs of different lengths in one stack, live and in STUDIO. They go on the
/// scale of the reference's exposure, so outlier rejection doesn't take the
/// stars of the longer ones for outliers.
/// </summary>
[TestFixture]
public class MixedExposureStackTests {
    private const int W = 480, H = 360;
    private const double Pedestal = 500, SkyRate = 20;   // ADU, ADU per second

    private static readonly (double X, double Y, double Rate)[] Stars = MakeStars();
    private static (double, double, double)[] MakeStars() {
        var r = new Random(3);
        var stars = Enumerable.Range(0, 45).Select(i => (20.0 + r.Next(W - 40), 20.0 + r.Next(H - 40), 60 + r.NextDouble() * 500)).ToList();
        stars.Add((240, 180, 1700));        // 34 500 ADU in 20 s, saturated in 60 s
        return stars.ToArray();
    }

    private static ushort[] Pixels(double seconds, int seed, bool trail = false, double skyRate = SkyRate) {
        var px = new double[W * H];
        var rnd = new Random(seed);
        double sky = Pedestal + skyRate * seconds, sigma = Math.Sqrt(25 + skyRate * seconds);
        for (int i = 0; i < px.Length; i++)
            px[i] = sky + sigma * Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        foreach (var (sx, sy, rate) in Stars)
            for (int y = (int)sy - 7; y <= sy + 7; y++)
                for (int x = (int)sx - 7; x <= sx + 7; x++)
                    px[y * W + x] += rate * seconds * Math.Exp(-((x - sx) * (x - sx) + (y - sy) * (y - sy)) / (2 * 1.6 * 1.6));
        if (trail) for (int x = 0; x < W; x++) px[100 * W + x] += 9000;
        return px.Select(v => (ushort)Math.Clamp(Math.Round(v), 0, 65535)).ToArray();
    }

    private static BaseImageData Sub(double seconds, int seed, bool trail = false, double skyRate = SkyRate) {
        var image = new BaseImageData(Pixels(seconds, seed, trail, skyRate),
            new ImageProperties { Width = W, Height = H, BitDepth = 16, BayerPattern = BayerPatternEnum.None });
        image.MetaData.Exposure.ExposureTime = seconds;
        return image;
    }

    private static double At(ushort[] px, double x, double y) => px[(int)y * W + (int)x];
    private static double Sky(double seconds) => Pedestal + SkyRate * seconds;

    // The stars measured against what one sub of the reference's length has.
    private static double WorstStar(ushort[] stack, double seconds) => Stars.SkipLast(1)
        .Where(s => Stars.Count(o => Math.Abs(o.X - s.X) < 12 && Math.Abs(o.Y - s.Y) < 12) == 1)
        .Max(s => Math.Abs((At(stack, s.X, s.Y) - Sky(seconds)) / (s.Rate * seconds) - 1));

    [TestCase(20, 60)]
    [TestCase(60, 20)]
    [TestCase(10, 120)]
    public async Task Live_BothExposuresCountOnTheScaleOfTheFirst(double first, double second) {
        var svc = new LiveStackingService(new ImageRelayService(NullLogger<ImageRelayService>.Instance),
            NullLogger<LiveStackingService>.Instance) { SigmaRejection = true };
        svc.Start();
        for (int i = 0; i < 16; i++) await svc.AddFrameAsync(Sub(i < 8 ? first : second, 50 + i));
        Assert.That(svc.FrameCount, Is.EqualTo(16));
        Assert.That(svc.RejectedPixels / (16.0 * W * H), Is.LessThan(0.03), "rejection leaves the frames alone");
        var stack = svc.GetStackedResult();
        Assert.That(stack[5 * W + 5], Is.EqualTo(Sky(first)).Within(15));
        Assert.That(WorstStar(stack, first), Is.LessThan(0.05));
        double expected = second / first;
        Assert.That(svc.LastFrameWeight, Is.EqualTo(expected).Within(expected * 0.35), "a longer sub counts more");
    }

    [Test]
    public async Task Live_AStarSaturatedInTheLongSubs_KeepsItsBrightness() {
        var svc = new LiveStackingService(new ImageRelayService(NullLogger<ImageRelayService>.Instance),
            NullLogger<LiveStackingService>.Instance) { SigmaRejection = false };
        svc.Start();
        for (int i = 0; i < 12; i++) await svc.AddFrameAsync(Sub(i < 4 ? 20 : 60, 80 + i));
        // 65535 on the scale of 20 s is 21 800: with those the star would dim.
        Assert.That(At(svc.GetStackedResult(), 240, 180), Is.EqualTo(Sky(20) + 1700 * 20).Within(700));
    }

    [Test]
    public async Task Live_ACloudyLongSub_CountsLessThanAClearOne() {
        var svc = new LiveStackingService(new ImageRelayService(NullLogger<ImageRelayService>.Instance),
            NullLogger<LiveStackingService>.Instance);
        svc.Start();
        await svc.AddFrameAsync(Sub(20, 1));
        await svc.AddFrameAsync(Sub(60, 2));
        double clear = svc.LastFrameWeight;
        await svc.AddFrameAsync(Sub(60, 3, skyRate: 80));
        Assert.That(svc.LastFrameWeight, Is.LessThan(clear * 0.5));
    }

    [Test]
    public async Task Studio_MixedLights_KeepTheStarsAndLoseTheTrail() {
        var dir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "mixed-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["Studio:Directory"] = dir, ["Profiles:Directory"] = dir }).Build();
            var profile = new ProfileService(cfg, NullLogger<ProfileService>.Instance);
            profile.Active.ImageOutputDir = dir;
            var service = new BatchStackingService(new FrameLibraryService(profile, cfg, NullLogger<FrameLibraryService>.Instance),
                profile, NullLogger<BatchStackingService>.Instance);
            var paths = new List<string>();
            for (int i = 0; i < 18; i++) {
                var path = Path.Combine(dir, $"light_{i:00}.fits");
                FITSWriter.Write(Sub(i < 12 ? 20 : 60, 200 + i, trail: i == 15), path);
                paths.Add(path);
            }
            var id = service.StartJob(new BatchStackingService.IntegrationRequest(paths, "SigmaClippedMean", OutputDir: dir));
            for (int i = 0; i < 600 && service.GetStatus(id)!.InProgress; i++) await Task.Delay(50);
            var status = service.GetStatus(id)!;
            Assert.That(status.Stage, Is.EqualTo("done"), status.Error);
            Assert.That(status.Combined, Is.EqualTo(18));

            BaseImageData master;
            using (var fs = File.OpenRead(status.OutputPath!)) master = FITSReader.Read(fs);
            // The reference is the light with the most stars, of either length.
            double seconds = Math.Abs(master.Data[5 * W + 5] - Sky(20)) < Math.Abs(master.Data[5 * W + 5] - Sky(60)) ? 20 : 60;
            Assert.That(master.Data[5 * W + 5], Is.EqualTo(Sky(seconds)).Within(20));
            Assert.That(WorstStar(master.Data, seconds), Is.LessThan(0.06));
            double row = Enumerable.Range(0, W).Select(x => (double)master.Data[100 * W + x]).OrderBy(v => v).ElementAt(W / 2);
            Assert.That(row, Is.EqualTo(Sky(seconds)).Within(25), "the trail was in one light");
        } finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ---- the pieces ----

    [Test]
    public void LocalNoise_DoesNotSeeVignettingNorTheMosaic() {
        const int w = 600, h = 400;
        var rnd = new Random(9);
        var px = new ushort[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) {
                double sky = ((y & 1) * 2 + (x & 1)) * 1500 + 6000 * (1 - 0.4 * (Math.Pow(x / 300.0 - 1, 2) + Math.Pow(y / 200.0 - 1, 2)) / 2);
                px[y * w + x] = (ushort)(sky + 40 * Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble()));
            }
        Assert.That(LiveStackFrameNorm.LocalNoise(px, w, h, 2), Is.EqualTo(40).Within(3));
    }

    [TestCase(60, 180, 1.0 / 3)]
    [TestCase(180, 60, 3)]
    [TestCase(60, 60.2, 1)]
    [TestCase(0, 60, 1)]
    [TestCase(60, 0, 1)]
    public void ExposureScale_PutsAFrameOnTheReference(double reference, double seconds, double expected)
        => Assert.That(LiveStackFrameNorm.ExposureScale(reference, seconds), Is.EqualTo(expected).Within(1e-9));

    [Test]
    public void ScaleRow_KeepsTheEmptyPixels_AndDropsTheSaturatedOnes() {
        var row = new ushort[] { 0, 300, 3000, 60000, 65535 };
        LiveStackFrameNorm.ScaleRow(row, 0.5, 200, saturated: 58000);
        Assert.That(row, Is.EqualTo(new ushort[] { 0, 1, 1300, 0, 0 }));
        var up = new ushort[] { 0, 1000, 40000 };
        LiveStackFrameNorm.ScaleRow(up, 3, 100);
        Assert.That(up, Is.EqualTo(new ushort[] { 0, 2900, 65535 }));
    }

    [Test]
    public void AColourPixelSaturatedInOneChannel_IsLeftOutWhole() {
        const int w = 8, h = 8;
        var frame = new ushort[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) frame[y * w + x] = (ushort)((y & 1) == 0 && (x & 1) == 0 ? 65000 : 3000);
        var acc = new LiveStackStrips.Accumulators(null, new float[w * h], new float[w * h], new float[w * h], new ushort[w * h], new float[w * h], null);
        new LiveStackStrips().Integrate(frame, w, h, BayerPatternEnum.RGGB, null, new[] { 0.0, 0, 0 }, 1f, null, acc,
            new LiveStackStrips.ExposureChange(0.5, 59000));
        Assert.That(acc.Count.Sum(c => c), Is.Zero);
        new LiveStackStrips().Integrate(frame, w, h, BayerPatternEnum.RGGB, null, new[] { 0.0, 0, 0 }, 1f, null, acc,
            new LiveStackStrips.ExposureChange(0.5, 0));
        Assert.That(acc.Count.All(c => c == 1), Is.True);
        Assert.That(acc.G![3 * w + 3], Is.EqualTo(1500).Within(1));
    }

    [Test]
    public void WeightedMean_ClipsAndWeighs() {
        var values = Enumerable.Repeat((ushort)100, 6).Concat(Enumerable.Repeat((ushort)132, 6)).ToArray();
        var weights = Enumerable.Repeat(1.0, 6).Concat(Enumerable.Repeat(3.0, 6)).ToArray();
        Assert.That(IntegrationMath.WeightedMean(values, weights, clip: true), Is.EqualTo(124));
        var hit = values.Append((ushort)60000).ToArray();
        var hitWeights = weights.Append(3.0).ToArray();
        Assert.That(IntegrationMath.WeightedMean(hit, hitWeights, clip: true), Is.EqualTo(124));
        Assert.That(IntegrationMath.WeightedMean(hit, hitWeights, clip: false), Is.GreaterThan(5000));
        Assert.That(IntegrationMath.WeightedMean([], [], clip: true), Is.Zero);
    }
}
