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

using Microsoft.Extensions.Logging.Abstractions;
using NINA.Core.Enum;
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Studio;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// The live stack works on strips of the frame. Each piece has to give exactly
/// what the whole-frame version gives, so these compare against whole planes,
/// value by value.
/// </summary>
[TestFixture]
public class LiveStackStripsTests {
    // Odd and not a multiple of the strip height, so the last strip is short.
    private const int W = 331, H = 417;

    private static ushort[] Noise(int seed, int n = W * H, int lo = 800, int hi = 4000) {
        var rnd = new Random(seed);
        var d = new ushort[n];
        for (int i = 0; i < n; i++) d[i] = (ushort)(rnd.Next(400) == 0 ? rnd.Next(20000, 65536) : rnd.Next(lo, hi));
        return d;
    }

    private static AffineTransform Rotation(double deg, double tx, double ty) {
        var t = LiveStackingService.RotationAbout(deg, W, H);
        return new AffineTransform { M00 = t.M00, M01 = t.M01, M10 = t.M10, M11 = t.M11, Tx = t.Tx + tx, Ty = t.Ty + ty };
    }

    private static PolynomialWarp Curved() {
        var output = new List<(double, double)>();
        var source = new List<(double, double)>();
        for (int y = 0; y <= H; y += 40)
            for (int x = 0; x <= W; x += 40) {
                double u = (x - W / 2.0) / W, v = (y - H / 2.0) / H;
                output.Add((x, y));
                source.Add((x + 3 + 6 * u * u - 4 * u * v, y - 5 + 9 * u * u + 3 * v * v));
            }
        return PolynomialWarp.Fit(output, source, W, H)!;
    }

    // name, transform (null = curved), so the warp can be built either way
    private static IEnumerable<TestCaseData> Warps() {
        yield return new TestCaseData(0.0, 0.0, 0.0, false).SetArgDisplayNames("identity");
        yield return new TestCaseData(0.0, 6.4, -9.7, false).SetArgDisplayNames("shift");
        yield return new TestCaseData(1.3, 6.4, -9.7, false).SetArgDisplayNames("field rotation");
        yield return new TestCaseData(181.2, 3.0, 11.0, false).SetArgDisplayNames("after a meridian flip");
        yield return new TestCaseData(0.0, 20.0, 380.0, false).SetArgDisplayNames("mostly off the frame");
        yield return new TestCaseData(0.0, 0.0, 0.0, true).SetArgDisplayNames("second order");
    }

    private static LiveStackStrips.Accumulators Empty(bool colour) => new(
        colour ? null : new float[W * H], colour ? new float[W * H] : null, colour ? new float[W * H] : null,
        colour ? new float[W * H] : null, new ushort[W * H], new float[W * H], new float[W * H]);

    [TestCaseSource(nameof(Warps))]
    public void ColourFrame_AddsWhatWholePlanesWouldAdd(double deg, double tx, double ty, bool curved) {
        var acc = Empty(colour: true);
        var want = Empty(colour: true);
        var strips = new LiveStackStrips();
        var affine = Rotation(deg, tx, ty);
        var poly = curved ? Curved() : null;
        var offsets = new[] { 120.4, -60.2, 0.3 };
        long rejected = 0, wantRejected = 0;

        for (int f = 0; f < 6; f++) {
            var frame = Noise(f);
            rejected += strips.Integrate(frame, W, H, BayerPatternEnum.RGGB,
                poly != null ? FrameWarp.From(poly) : FrameWarp.From(affine), offsets, 0.7f + f * 0.1f,
                new LiveStackStrips.Rejection(3, 1.5), acc);

            var ch = BayerDebayer.Bilinear(frame, W, H, BayerPatternEnum.RGGB);
            ushort[] Warp(ushort[] p) => poly != null ? ImageResampler.ApplyWarp(p, W, H, poly, new ushort[W * H])
                                                      : ImageResampler.ApplyTransform(p, W, H, affine, new ushort[W * H]);
            ushort[] r = Warp(ch.R), g = Warp(ch.G), b = Warp(ch.B);
            LiveStackFrameNorm.Subtract(r, offsets[0]);
            LiveStackFrameNorm.Subtract(g, offsets[1]);
            LiveStackFrameNorm.Subtract(b, offsets[2]);
            float w = 0.7f + f * 0.1f;
            for (int i = 0; i < W * H; i++) {
                if (r[i] == 0 && g[i] == 0 && b[i] == 0) continue;
                double lum = 0.299 * r[i] + 0.587 * g[i] + 0.114 * b[i];
                int n = want.Count[i];
                double mean = n == 0 ? 0
                    : (0.299 * want.R![i] + 0.587 * want.G![i] + 0.114 * want.B![i]) / want.Weight![i];
                if (!KappaSigmaStack.Accept(mean, n, want.M2![i], lum, 3, 1.5)) { wantRejected++; continue; }
                want.M2[i] = KappaSigmaStack.Grow(want.M2[i], n, mean, lum);
                want.Count[i]++;
                want.R![i] += w * r[i]; want.G![i] += w * g[i]; want.B![i] += w * b[i];
                want.Weight![i] += w;
            }
        }

        Assert.That(acc.Count, Is.EqualTo(want.Count));
        Assert.That(acc.R, Is.EqualTo(want.R));
        Assert.That(acc.G, Is.EqualTo(want.G));
        Assert.That(acc.B, Is.EqualTo(want.B));
        Assert.That(acc.Weight, Is.EqualTo(want.Weight));
        Assert.That(acc.M2, Is.EqualTo(want.M2));
        Assert.That(rejected, Is.EqualTo(wantRejected));
        Assert.That(wantRejected, Is.GreaterThan(0), "the frames have outliers for rejection to find");
        Assert.That(want.Count.Sum(c => (long)c), Is.GreaterThan(0), "the warp leaves part of the frame in view");
    }

    [TestCaseSource(nameof(Warps))]
    public void MosaicStackedInMono_KeepsTheReferencePhase(double deg, double tx, double ty, bool curved) {
        var acc = Empty(colour: false);
        var frame = Noise(3);
        var affine = Rotation(deg, tx, ty);
        var poly = curved ? Curved() : null;
        var offsets = new[] { 10.0, 20.0, 0.2, 40.0 };
        new LiveStackStrips().Integrate(frame, W, H, BayerPatternEnum.GBRG,
            poly != null ? FrameWarp.From(poly) : FrameWarp.From(affine), offsets, 1f, null, acc);

        var ch = BayerDebayer.Bilinear(frame, W, H, BayerPatternEnum.GBRG);
        ushort[] Warp(ushort[] p) => poly != null ? ImageResampler.ApplyWarp(p, W, H, poly, new ushort[W * H])
                                                  : ImageResampler.ApplyTransform(p, W, H, affine, new ushort[W * H]);
        var want = BayerDebayer.Remosaic(Warp(ch.R), Warp(ch.G), Warp(ch.B), W, H, BayerPatternEnum.GBRG);
        LiveStackFrameNorm.SubtractMosaic(want, W, H, offsets);
        Assert.That(acc.Mono, Is.EqualTo(want.Select(v => (float)v).ToArray()));
    }

    [TestCaseSource(nameof(Warps))]
    public void MonoFrame_AddsTheWarpedFrame_AndLeavesTheInputAlone(double deg, double tx, double ty, bool curved) {
        var acc = Empty(colour: false);
        var frame = Noise(4);
        var before = (ushort[])frame.Clone();
        var affine = Rotation(deg, tx, ty);
        var poly = curved ? Curved() : null;
        new LiveStackStrips().Integrate(frame, W, H, BayerPatternEnum.None,
            poly != null ? FrameWarp.From(poly) : FrameWarp.From(affine), new[] { 33.3 }, 1f, null, acc);

        var want = poly != null ? ImageResampler.ApplyWarp(frame, W, H, poly, new ushort[W * H])
                                : ImageResampler.ApplyTransform(frame, W, H, affine, new ushort[W * H]);
        LiveStackFrameNorm.Subtract(want, 33.3);
        Assert.That(acc.Mono, Is.EqualTo(want.Select(v => (float)v).ToArray()));
        Assert.That(frame, Is.EqualTo(before), "the relay and the writer still hold this buffer");
    }

    [Test]
    public void ReferenceFrame_GoesInUnwarpedToTheLastPixel() {
        var acc = Empty(colour: true);
        var frame = Noise(5);
        new LiveStackStrips().Integrate(frame, W, H, BayerPatternEnum.BGGR, null, null, 1f, null, acc);
        var ch = BayerDebayer.Bilinear(frame, W, H, BayerPatternEnum.BGGR);
        Assert.That(acc.R, Is.EqualTo(ch.R.Select(v => (float)v).ToArray()));
        Assert.That(acc.B, Is.EqualTo(ch.B.Select(v => (float)v).ToArray()));
        Assert.That(acc.Count, Is.All.EqualTo(1));
    }

    /// <summary>The count is 16 bits. A pixel that reaches its end keeps the mean
    /// it has: wrapping to 0 would divide the whole night by nothing.</summary>
    [Test]
    public void APixelWithAFullCount_KeepsItsMean([Values(true, false)] bool colour) {
        var acc = Empty(colour) with { Weight = null };
        Array.Fill(acc.Count, LiveStackStrips.MaxSamples);
        var sums = colour ? acc.G! : acc.Mono!;
        Array.Fill(sums, 1e8f);
        new LiveStackStrips().Integrate(Noise(9), W, H, colour ? BayerPatternEnum.RGGB : BayerPatternEnum.None,
            null, null, 1f, new LiveStackStrips.Rejection(3, 3), acc);
        Assert.That(acc.Count, Is.All.EqualTo(LiveStackStrips.MaxSamples));
        Assert.That(sums, Is.All.EqualTo(1e8f));
    }

    [Test]
    public void BackgroundOfAMosaic_IsTheBackgroundOfItsPlanes() {
        var cfa = Noise(6);
        var ch = BayerDebayer.Bilinear(cfa, W, H, BayerPatternEnum.GRBG);
        var want = LiveStackFrameNorm.ForPlanes(new[] { ch.R, ch.G, ch.B }, W, H);
        var got = LiveStackFrameNorm.ForCfa(cfa, W, H, BayerPatternEnum.GRBG);
        Assert.That(got.Background, Is.EqualTo(want.Background));
        Assert.That(got.Noise, Is.EqualTo(want.Noise));
    }

    [Test]
    public void SnrFromAHistogram_IsTheSnrOfTheValues() {
        foreach (int seed in new[] { 1, 2, 3 }) {
            var d = Noise(seed);
            Array.Clear(d, 0, 5000);   // the empty border of a warped stack
            var hist = new int[65536];
            foreach (var v in d) hist[v]++;
            Assert.That(ImageStatistics.ComputeBackgroundSnrFromHistogram(hist),
                Is.EqualTo(ImageStatistics.ComputeBackgroundSnrFromData(d)).Within(1e-6));
        }
        Assert.That(ImageStatistics.ComputeBackgroundSnrFromHistogram(new int[65536]), Is.Zero);
    }

    /// <summary>The rows are corrected in bands that run side by side, each on
    /// the values the frame came with. One band per frame height has no
    /// neighbour to get wrong, so a frame cut out around a row gives the
    /// reference for that row.</summary>
    [Test]
    public void HotPixelCorrection_DoesNotDependOnTheBands([Values(true, false)] bool cfa) {
        var d = Noise(7, lo: 900, hi: 1100);
        var want = (ushort[])d.Clone();
        var (coldRef, hotRef) = WholeFrameCosmetic(want, W, H, cfa);
        var (cold, hot) = CosmeticCorrection.Apply(d, W, H, 1, cfa: cfa);
        Assert.That(d, Is.EqualTo(want));
        Assert.That((cold, hot), Is.EqualTo((coldRef, hotRef)));
        Assert.That(hot, Is.GreaterThan(50));
    }

    // The correction written the plain way: one float copy of the frame, one loop.
    private static (long, long) WholeFrameCosmetic(ushort[] data, int w, int h, bool cfa) {
        int step = cfa ? 2 : 1, radius = 2 * step;
        var sorted = data.OrderBy(v => v).ToArray();
        // The median is the first value whose running count reaches half.
        double median = sorted[Math.Max(0, data.Length / 2 - 1)];
        double dev = data.Average(v => Math.Abs(v - median));
        double coldVal = median - 5 * dev, hotVal = median + dev;
        var src = data.Select(v => (float)v).ToArray();
        long cold = 0, hot = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) {
                float p = src[y * w + x];
                if (p >= coldVal && p <= hotVal) continue;
                var around = new List<float>();
                for (int j = -radius; j <= radius; j += step)
                    for (int i = -radius; i <= radius; i += step)
                        if ((i != 0 || j != 0) && x + i >= 0 && x + i < w && y + j >= 0 && y + j < h) around.Add(src[(y + j) * w + x + i]);
                around.Sort();
                int n = around.Count;
                double m = n % 2 == 1 ? around[n / 2] : 0.5 * (around[n / 2 - 1] + around[n / 2]);
                if (p > hotVal && p > m + 3 * dev) {
                    double sum = 0; int c = 0;
                    for (int j = -step; j <= step; j += step)
                        for (int i = -step; i <= step; i += step)
                            if ((i != 0 || j != 0) && x + i >= 0 && x + i < w && y + j >= 0 && y + j < h) { sum += src[(y + j) * w + x + i]; c++; }
                    double a = sum / c;
                    if (a < m + dev / 2) { hot++; data[y * w + x] = (ushort)Math.Clamp(Math.Round(a), 0, 65535); }
                } else if (p < coldVal && p + 5 * dev < m) {
                    cold++;
                    data[y * w + x] = (ushort)Math.Clamp(Math.Round(m), 0, 65535);
                }
            }
        return (cold, hot);
    }

    // ---- what the relay hands out ----

    private static BaseImageData Osc(int seed) => new(Noise(seed), new ImageProperties {
        Width = W, Height = H, BitDepth = 16, IsBayered = true, BayerPattern = BayerPatternEnum.RGGB
    });

    private static async Task<(LiveStackingService, ImageRelayService)> OneFrameStack() {
        var relay = new ImageRelayService(NullLogger<ImageRelayService>.Instance);
        var svc = new LiveStackingService(relay, NullLogger<LiveStackingService>.Instance) { PreviewMaxDim = 0, RawColorPreviewMaxDim = 100 };
        svc.Start();
        await svc.AddFrameAsync(Osc(8));
        Assert.That(svc.ColorActive, Is.True);
        return (svc, relay);
    }

    [Test]
    public async Task ColourPreview_IsTheFullStackReduced() {
        var (svc, _) = await OneFrameStack();
        var (want, w, h) = FitsThumbnailer.DownsampleForPreview(svc.GetStackedResultRgb(), W, H, 3, 100);
        var got = svc.BuildColourPreview(100);
        Assert.That((got.Width, got.Height), Is.EqualTo((w, h)));
        Assert.That(got.Pixels, Is.EqualTo(want));
    }

    /// <summary>Plate solve and annotate read this one: they need the sensor's
    /// sampling, not the reduced copy on the wire.</summary>
    [Test]
    public async Task TheRelayBuildsTheFullStackWhenAsked_AndSharesItWhileItIsHeld() {
        var (svc, relay) = await OneFrameStack();
        var key = relay.LatestImageKey;
        var full = relay.LatestImageData!;
        Assert.That((full.Properties.Width, full.Properties.Height, full.Properties.Channels), Is.EqualTo((W, H, 3)));
        Assert.That(full.Data, Is.EqualTo(svc.GetStackedResultRgb()));
        Assert.That(relay.LatestImageData, Is.SameAs(full));
        Assert.That(relay.LatestImageKey, Is.SameAs(key), "reading the image isn't a new frame");
        Assert.That(relay.LatestImage!.Width, Is.LessThan(W), "the clients get the reduced copy");
        GC.KeepAlive(full);
    }

    [Test]
    public async Task AfterAReset_TheRelayFallsBackToTheReducedCopy() {
        var (svc, relay) = await OneFrameStack();
        svc.Reset();
        Assert.That(relay.LatestImageData!.Properties.Width, Is.LessThan(W));
    }

    [Test]
    public async Task ALaterFrameOfAnotherKind_IsServedAsItIs() {
        var (_, relay) = await OneFrameStack();
        var snap = new BaseImageData(new ushort[64 * 64], new ImageProperties { Width = 64, Height = 64, BitDepth = 16 });
        await relay.RelayImageAsync(snap, FrameKind.Preview);
        Assert.That(relay.LatestImageData, Is.SameAs(snap));
    }
}
