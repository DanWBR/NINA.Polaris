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
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Studio;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// Frames turned by any angle. The live stack follows a rotation that grows
/// frame by frame, but a gap in the session (a cloud, an autofocus run) lets an
/// alt-az field turn by several degrees in one step, and after that every frame
/// was dropped. STUDIO matched each sub on its own, so it lost the ones from the
/// other side of a meridian flip.
/// </summary>
[TestFixture]
public class AnyRotationMatchTests {
    private const int W = 2400, H = 1600;

    // A sky larger than the frame, brightest first, so a turned frame loses
    // some stars at the corners and gains others.
    private static List<DetectedStar> Sky(int seed, int n = 260) {
        var rng = new Random(seed);
        double r = Math.Sqrt(W * W + H * H) / 2 + 100;
        return Enumerable.Range(0, n).Select(_ => new DetectedStar {
            X = W / 2.0 + (2 * rng.NextDouble() - 1) * r, Y = H / 2.0 + (2 * rng.NextDouble() - 1) * r,
            Flux = 100 * Math.Pow(rng.NextDouble() + 0.01, -1.2), HFR = 2
        }).ToList();
    }

    // That sky through a camera turned by deg and shifted, with centroid noise,
    // a brightness that varies a little, and a few detections that aren't stars.
    private static List<DetectedStar> Frame(List<DetectedStar> sky, double deg, double dx, double dy, int seed) {
        var rng = new Random(seed);
        var t = LiveStackingService.RotationAbout(deg, W, H);
        var seen = new List<DetectedStar>();
        foreach (var s in sky) {
            var (x, y) = t.Apply(s.X, s.Y);
            x += dx + (rng.NextDouble() - 0.5) * 0.6; y += dy + (rng.NextDouble() - 0.5) * 0.6;
            if (x > 5 && y > 5 && x < W - 5 && y < H - 5)
                seen.Add(new DetectedStar { X = x, Y = y, Flux = s.Flux * (0.85 + 0.3 * rng.NextDouble()), HFR = 2 });
        }
        for (int i = 0; i < 8; i++)
            seen.Add(new DetectedStar { X = rng.NextDouble() * W, Y = rng.NextDouble() * H, Flux = 100 + 900 * rng.NextDouble(), HFR = 1 });
        return seen.OrderByDescending(s => s.Flux).Take(200).ToList();
    }

    [Test]
    public void FindsTheFieldAtAnyAngle([Values(0, 4, 8, 20, 45, 90, 135, 180, -60, -171.5)] double deg, [Values(1, 2, 3)] int seed) {
        var sky = Sky(seed);
        var reference = Frame(sky, 0, 0, 0, 100 + seed);
        var t = StarMatcher.MatchAnyRotation(reference, Frame(sky, deg, 180, -120, 200 + seed));
        Assert.That(t, Is.Not.Null);
        // The transform undoes the turn and the shift: every star of the sky goes back to where it was.
        var turn = LiveStackingService.RotationAbout(deg, W, H);
        foreach (var (px, py) in new[] { (100.0, 100.0), (W - 100.0, 100.0), (W / 2.0, H / 2.0), (W - 100.0, H - 100.0) }) {
            var (x, y) = turn.Apply(px, py);
            var (bx, by) = t!.Apply(x + 180, y - 120);
            Assert.That(Math.Sqrt((bx - px) * (bx - px) + (by - py) * (by - py)), Is.LessThan(1.0), $"({px}, {py})");
        }
    }

    [Test]
    public void AnotherFieldIsNotAMatch() {
        for (int seed = 0; seed < 25; seed++)
            Assert.That(StarMatcher.MatchAnyRotation(Frame(Sky(seed), 0, 0, 0, 1), Frame(Sky(seed + 1000), 0, 0, 0, 2)),
                Is.Null, $"seed {seed}");
    }

    [Test]
    public void AFewStarsAreNotEnough() {
        var sky = Sky(4).Take(12).ToList();
        var few = Frame(sky, 0, 0, 0, 1).Take(7).ToList();
        Assert.That(StarMatcher.MatchAnyRotation(few, few), Is.Null);
    }

    [TestCase(179.6)]
    [TestCase(25)]
    public void StudioRegistersASubFromTheOtherSideOfTheFlip(double deg) {
        var sky = Sky(6);
        var reference = Frame(sky, 0, 0, 0, 1);
        var sub = Frame(sky, deg, 90, 40, 2);
        var t = FrameRegistration.Register(reference, sub, W, H);
        Assert.That(t, Is.Not.Null);
        var (inliers, overlap) = LiveStackingService.AlignmentSupport(reference, sub, t!, W, H);
        Assert.That(inliers, Is.GreaterThan(overlap / 2));
    }

    [Test]
    public void StudioKeepsTheUsualMatchWhenItHolds() {
        var sky = Sky(7);
        var reference = Frame(sky, 0, 0, 0, 1);
        var sub = Frame(sky, 0.2, 12, -9, 2);
        var want = StarMatcher.Match(reference, sub)!;
        var got = FrameRegistration.Register(reference, sub, W, H)!;
        Assert.That((got.M00, got.M01, got.Tx, got.Ty), Is.EqualTo((want.M00, want.M01, want.Tx, want.Ty)));
    }

    // ---- the live stack ----

    private static BaseImageData Image(List<DetectedStar> sky, double deg, double dx, double dy, int seed) {
        var rng = new Random(seed);
        var d = new ushort[W * H];
        for (int i = 0; i < d.Length; i++) d[i] = (ushort)(1000 + rng.Next(-15, 16));
        var t = LiveStackingService.RotationAbout(deg, W, H);
        foreach (var s in sky) {
            var (cx, cy) = t.Apply(s.X, s.Y);
            cx += dx; cy += dy;
            double amp = Math.Min(40000, s.Flux * 20);
            for (int y = Math.Max(0, (int)cy - 7); y <= Math.Min(H - 1, (int)cy + 7); y++)
                for (int x = Math.Max(0, (int)cx - 7); x <= Math.Min(W - 1, (int)cx + 7); x++)
                    d[y * W + x] = (ushort)Math.Min(65535, d[y * W + x]
                        + amp * Math.Exp(-((x - cx) * (x - cx) + (y - cy) * (y - cy)) / 6.5));
        }
        return new BaseImageData(d, new ImageProperties { Width = W, Height = H, BitDepth = 16 });
    }

    private static LiveStackingService Live() {
        var svc = new LiveStackingService(new ImageRelayService(NullLogger<ImageRelayService>.Instance),
            NullLogger<LiveStackingService>.Instance);
        svc.Start();
        return svc;
    }

    [TestCase(8)]
    [TestCase(-14)]
    [TestCase(70)]
    public async Task TheStackGoesOnAfterTheFieldTurnedDuringAGap(double gapDeg) {
        var svc = Live();
        var sky = Sky(11);
        double deg = 0;
        for (int i = 0; i < 4; i++, deg += 0.4) await svc.AddFrameAsync(Image(sky, deg, i, -i, i));
        deg += gapDeg;
        for (int i = 4; i < 8; i++, deg += 0.4) await svc.AddFrameAsync(Image(sky, deg, i, -i, i));

        Assert.That(svc.FrameCount, Is.EqualTo(8), svc.LastRejectReason);
        Assert.That(svc.MeridianFlipsHandled, Is.Zero, "the field turned, the mount didn't flip");
        // Every frame landed where the reference is: the stars are still sharp.
        var stack = svc.GetStackedResult();
        foreach (var s in sky.Where(s => s.Flux > 400 && Math.Abs(s.X - W / 2.0) < 400 && Math.Abs(s.Y - H / 2.0) < 400)) {
            int peak = stack[(int)Math.Round(s.Y) * W + (int)Math.Round(s.X)] - 1000;
            Assert.That(peak, Is.GreaterThan(0.6 * Math.Min(40000, s.Flux * 20)), $"star at ({s.X:F0}, {s.Y:F0})");
        }
    }

    [Test]
    public async Task AnotherTargetIsStillRejected() {
        var svc = Live();
        for (int i = 0; i < 3; i++) await svc.AddFrameAsync(Image(Sky(21), 0, i, 0, i));
        for (int i = 0; i < 3; i++) await svc.AddFrameAsync(Image(Sky(22), 0, i, 0, 10 + i));
        Assert.That((svc.FrameCount, svc.RejectedFrames), Is.EqualTo((3, 3)));
    }
}
