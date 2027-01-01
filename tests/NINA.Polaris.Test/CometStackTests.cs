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
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.Core.Enum;
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// A live stack on a comet, with rendered frames: stars, a comet that moves
/// against them at the speed of its orbit, dithers, a rotated camera and a
/// meridian flip.
/// </summary>
[TestFixture]
public class CometStackTests {
    private const int W = 640, H = 420;
    private const double Scale = 2.0;                 // arcseconds per pixel
    private static readonly DateTime Start = new(2026, 12, 31, 4, 0, 0, DateTimeKind.Utc);
    private CometEphemerisService _comets = null!;
    private CometElements _comet = null!;
    private (double Ra, double Dec) _centre;
    private double[] _cd = null!;
    private int _solves;

    [SetUp]
    public void SetUp() {
        var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "cs-" + Guid.NewGuid().ToString("N") + ".json");
        _comets = new CometEphemerisService(CometEphemerisServiceTests.Env(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sky:CometElementsPath"] = path }).Build(),
            NullLogger<CometEphemerisService>.Instance);
        // C/2026 X2, 5.3" a minute on this day. Without an epoch, so that nothing
        // changes it in the background.
        _comets.ReplaceElements([new CometElements {
            Name = "C/2026 X2 (Liao-Gao)", Tperi = "2027-01-15T12:31:27", Q = .6742995306868805, E = 1.005852841714685,
            I = 123.8590872010159, OmegaNode = 211.6459798358468, ArgPeriapsis = 105.1407035569068, H = 15.6, N = 4.5 }], "jpl", DateTime.UtcNow);
        File.Delete(path);
        _comet = _comets.AllComets[0];
        var p = _comets.Compute(_comet, Start);
        _centre = (p.RaHours * 15 + 0.03, p.DecDeg - 0.02);
        // Rotated by 35 degrees and mirrored.
        double s = Scale / 3600, c = Math.Cos(35 * Math.PI / 180), n = Math.Sin(35 * Math.PI / 180);
        _cd = [s * c, s * n, -s * n, s * c];
        _solves = 0;
    }

    // Pixel (0-based) of the comet on the first frame's grid.
    private (double X, double Y) CometAt(DateTime utc) {
        const double d = Math.PI / 180;
        var p = _comets.Compute(_comet, utc);
        double a = (p.RaHours * 15 - _centre.Ra) * d, de = p.DecDeg * d, d0 = _centre.Dec * d;
        double z = Math.Sin(d0) * Math.Sin(de) + Math.Cos(d0) * Math.Cos(de) * Math.Cos(a);
        double xi = Math.Cos(de) * Math.Sin(a) / z / d, eta = (Math.Cos(d0) * Math.Sin(de) - Math.Sin(d0) * Math.Cos(de) * Math.Cos(a)) / z / d;
        double det = _cd[0] * _cd[3] - _cd[1] * _cd[2];
        return ((W - 1) / 2.0 + (_cd[3] * xi - _cd[1] * eta) / det, (H - 1) / 2.0 + (-_cd[2] * xi + _cd[0] * eta) / det);
    }

    private readonly record struct Pose(double Dx, double Dy, bool Flip) {
        public (double X, double Y) Of((double X, double Y) p)
            => Flip ? (W - 1 - p.X + Dx, H - 1 - p.Y + Dy) : (p.X + Dx, p.Y + Dy);
    }

    private static readonly (double X, double Y, double Flux)[] Stars = MakeStars();
    private static (double, double, double)[] MakeStars() {
        var r = new Random(11);
        return Enumerable.Range(0, 70).Select(_ => (r.NextDouble() * (W + 80) - 40, r.NextDouble() * (H + 80) - 40, 6000 + r.NextDouble() * 30000)).ToArray();
    }

    private BaseImageData Frame(DateTime middle, Pose pose, int seed) {
        var px = new double[W * H];
        var rnd = new Random(seed);
        for (int i = 0; i < px.Length; i++) px[i] = 1000 + 12 * (rnd.NextDouble() + rnd.NextDouble() + rnd.NextDouble() - 1.5);
        void Dot((double X, double Y) at, double flux, double sigma) {
            for (int y = Math.Max(0, (int)at.Y - 9); y <= Math.Min(H - 1, (int)at.Y + 9); y++)
                for (int x = Math.Max(0, (int)at.X - 9); x <= Math.Min(W - 1, (int)at.X + 9); x++)
                    px[y * W + x] += flux * Math.Exp(-((x - at.X) * (x - at.X) + (y - at.Y) * (y - at.Y)) / (2 * sigma * sigma));
        }
        foreach (var (x, y, f) in Stars) Dot(pose.Of((x, y)), f, 1.4);
        Dot(pose.Of(CometAt(middle)), 4000, 2.2);
        return new BaseImageData(px.Select(v => (ushort)Math.Clamp(v, 0, 65535)).ToArray(),
            new ImageProperties { Width = W, Height = H, BitDepth = 16, BayerPattern = BayerPatternEnum.None });
    }

    private LiveStackingService Stack(Func<int, PlateSolveResult> solve, out CometStackTracker tracker) {
        tracker = new CometStackTracker(_comets, null, NullLogger<CometStackTracker>.Instance,
            (_, _) => Task.FromResult(solve(++_solves)));
        return new LiveStackingService(new ImageRelayService(NullLogger<ImageRelayService>.Instance),
            NullLogger<LiveStackingService>.Instance, comet: tracker) { SigmaRejection = false };
    }

    private PlateSolveResult Solved(Pose pose = default) {
        // The matrix of a flipped frame is the one of the first with both signs changed.
        double k = pose.Flip ? -1 : 1;
        return new() { Success = true, RaHours = _centre.Ra / 15, RaDeg = _centre.Ra, DecDeg = _centre.Dec, ScaleArcsecPerPixel = Scale,
            CD11 = k * _cd[0], CD12 = k * _cd[1], CD21 = k * _cd[2], CD22 = k * _cd[3],
            CrPix1 = (W + 1) / 2.0 + pose.Dx, CrPix2 = (H + 1) / 2.0 + pose.Dy };
    }

    private static Pose PoseOf(int i) => i == 0 ? default : new(6 * Math.Sin(i * 2.1), 5 * Math.Cos(i * 1.7), i >= 8);

    private async Task Run(LiveStackingService svc, int frames) {
        svc.Start();
        for (int i = 0; i < frames; i++) {
            var middle = Start.AddMinutes(i);
            await svc.AddFrameAsync(Frame(middle, PoseOf(i), 100 + i), CancellationToken.None, middle);
        }
    }

    private static double PeakNear(ushort[] px, (double X, double Y) at, int radius = 2) {
        double best = 0;
        for (int y = (int)Math.Round(at.Y) - radius; y <= at.Y + radius; y++)
            for (int x = (int)Math.Round(at.X) - radius; x <= at.X + radius; x++) best = Math.Max(best, px[y * W + x]);
        return best - 1000;
    }

    [Test]
    public async Task OnTheComet_ItStaysSharpAndTheStarsTrail() {
        var svc = Stack(_ => Solved(), out var tracker);
        Assert.That(tracker.Select("liao-gao"), Is.True);
        await Run(svc, 14);
        Assert.That(svc.FrameCount, Is.EqualTo(14));
        Assert.That(_solves, Is.EqualTo(1), "one solve for the whole stack");
        var last = CometAt(Start.AddMinutes(13)); var first = CometAt(Start);
        double moved = Math.Sqrt(Math.Pow(last.X - first.X, 2) + Math.Pow(last.Y - first.Y, 2));
        Assert.That(moved, Is.GreaterThan(30), "the test needs a comet that moves");
        Assert.That(tracker.Status.State, Is.EqualTo("tracking"));
        Assert.That(tracker.Status.ShiftPx, Is.EqualTo(moved).Within(0.2));

        var px = svc.GetStackedResult();
        Assert.That(PeakNear(px, first), Is.GreaterThan(3300), "4000 in each frame, less the interpolation");
        var star = Stars.Where(s => s.X is > 100 and < W - 100 && s.Y is > 100 and < H - 100).MaxBy(s => s.Flux);
        Assert.That(PeakNear(px, (star.X, star.Y)), Is.LessThan(star.Flux / 4));
    }

    [Test]
    public async Task OnTheStars_TheCometSmears() {
        var svc = Stack(_ => Solved(), out var tracker);
        await Run(svc, 14);
        Assert.That(_solves, Is.Zero);
        Assert.That(tracker.Status.State, Is.EqualTo("off"));
        Assert.That(PeakNear(svc.GetStackedResult(), CometAt(Start)), Is.LessThan(1500));
        var star = Stars.Where(s => s.X is > 100 and < W - 100 && s.Y is > 100 and < H - 100).MaxBy(s => s.Flux);
        Assert.That(PeakNear(svc.GetStackedResult(), (star.X, star.Y)), Is.GreaterThan(star.Flux * 0.7));
    }

    [Test]
    public async Task WhenTheFirstFrameDoesNotSolve_ALaterOneDoes() {
        // The third frame is the one that solves, with its own dither.
        var svc = Stack(n => n < 3 ? PlateSolveResult.Failed("no") : Solved(PoseOf(2)), out var tracker);
        tracker.Select("C/2026 X2");
        await Run(svc, 12);
        Assert.That(svc.FrameCount, Is.EqualTo(11), "the second frame waited for the solve and was left out");
        Assert.That(PeakNear(svc.GetStackedResult(), CometAt(Start)), Is.GreaterThan(3300));
    }

    [Test]
    public async Task WithoutASolve_TheStackGoesOnWithTheStars() {
        var svc = Stack(_ => PlateSolveResult.Failed("no"), out var tracker);
        tracker.Select("C/2026 X2");
        await Run(svc, 8);
        Assert.That(tracker.Status.State, Is.EqualTo("no-solve"));
        Assert.That(_solves, Is.EqualTo(CometStackTracker.MaxSolveAttempts));
        Assert.That(svc.FrameCount, Is.EqualTo(7));
        svc.Reset();
        Assert.That(tracker.Status.State, Is.EqualTo("off"));
        Assert.That(tracker.Selected, Is.EqualTo("C/2026 X2 (Liao-Gao)"), "the choice stays");
    }

    [Test]
    public async Task ACometOutsideTheField_IsNotFollowed() {
        var svc = Stack(_ => { var r = Solved(); r.DecDeg += 5; return r; }, out var tracker);
        tracker.Select("C/2026 X2");
        await Run(svc, 3);
        Assert.That(tracker.Status.State, Is.EqualTo("not-in-field"));
        Assert.That(svc.FrameCount, Is.EqualTo(3));
    }

    [Test]
    public async Task AStackSomewhereElse_IsOnTheStars() {
        // The comet chosen for an earlier target isn't in this frame.
        IReadOnlyList<CometInField> frame = [];
        var tracker = new CometStackTracker(_comets, null, NullLogger<CometStackTracker>.Instance,
            (_, _) => { _solves++; return Task.FromResult(Solved()); }, () => frame);
        var svc = new LiveStackingService(new ImageRelayService(NullLogger<ImageRelayService>.Instance),
            NullLogger<LiveStackingService>.Instance, comet: tracker) { SigmaRejection = false };
        tracker.Select("C/2026 X2");
        await Run(svc, 3);
        Assert.That(svc.FrameCount, Is.EqualTo(3));
        Assert.That(_solves, Is.Zero);
        Assert.That(tracker.Status.State, Is.EqualTo("off"));
        // Back at the comet, the choice still holds.
        frame = [new CometInField(tracker.Selected!, 10, 5, 0)];
        svc.Reset();
        await Run(svc, 3);
        Assert.That(tracker.Status.State, Is.EqualTo("tracking"));
    }

    [Test]
    public void AnUnknownComet_IsRefused() {
        Stack(_ => Solved(), out var tracker);
        Assert.That(tracker.Select("C/1999 Z9"), Is.False);
        Assert.That(tracker.Selected, Is.Null);
        Assert.That(tracker.Select("C/2026 X2") && tracker.Select(""), Is.True);
        Assert.That(tracker.Selected, Is.Null);
    }
}
