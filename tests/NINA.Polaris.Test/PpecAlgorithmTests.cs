// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using NINA.Core.Enum;
using NINA.Guider.Portable;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>PHD2's Predictive PEC, against PHD2's own code and on a simulated
/// mount whose clock the test owns.</summary>
[TestFixture]
public class PpecAlgorithmTests {
    private const double Worm = 432;

    private static double Gear(double t) => 3.0 * Math.Sin(2 * Math.PI * t / Worm)
        + 1.1 * Math.Sin(2 * Math.PI * t / (Worm / 2) + 0.7) + 0.002 * t;

    /// <summary>A mount: the star drifts with the gear and follows the corrections.</summary>
    private sealed class Mount {
        public double Now, GearTime, Moved;
        public readonly Random Rng = new(11);
        public void Wait(double s) { Now += s; GearTime += s; }
        public double Error => Gear(GearTime) - Moved;
        public double Noise() { double n = -6; for (int i = 0; i < 12; i++) n += Rng.NextDouble(); return 0.25 * n; }
    }

    private static PpecAlgorithm New(Mount m, double period = 200, bool auto = true)
        => new(0.6, 0.5, 0.2, period, auto, () => m.Now);

    private static double Guide(Mount m, IGuideAlgorithm a, int frames, double cadence = 2.2) {
        double sum = 0;
        for (int i = 0; i < frames; i++) {
            m.Wait(cadence);
            sum += m.Error * m.Error;
            m.Moved += a.Result(m.Error + m.Noise(), new GuideFrameInfo(cadence, 25, cadence));
        }
        return Math.Sqrt(sum / frames);
    }

    /// <summary>900 frames with a wrong first guess of the period, two dithers
    /// and 15 frames without a star, as PHD2's code answers them.</summary>
    [Test]
    public void EveryCorrection_IsTheOnePhd2Gives() {
        var rows = File.ReadLines(Path.Combine(TestContext.CurrentContext.TestDirectory,
                "TestData", "Ppec", "phd2_reference.txt"))
            .Where(l => !l.StartsWith('#'))
            .Select(l => l.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray()).ToList();
        Assert.That(rows, Has.Count.EqualTo(900));
        double now = 1000;
        var g = new GaussianProcessGuider(new GaussianProcessParameters(), () => now);
        for (int i = 0; i < rows.Count; i++) {
            var r = rows[i];
            now += r[0];
            if (i is 300 or 520) g.Dithered(4.0, 2.5);
            if (i is 306 or 526) g.DitherSettled(true);
            double c = i is >= 640 and < 655 ? g.Deduce(2.0) : g.Result(r[2], r[1], 2.0);
            Assert.That(c, Is.EqualTo(r[3]).Within(1e-6), $"correction of frame {i}");
            Assert.That(g.PeriodSec, Is.EqualTo(r[4]).Within(1e-4), $"period at frame {i}");
        }
    }

    [Test]
    public void OnceLearned_ItGuidesBetterThanHysteresis() {
        var m = new Mount(); var a = New(m);
        Guide(m, a, 800);
        double ppec = Guide(m, a, 800);
        var h = new Mount(); var hyst = new HysteresisAlgorithm(0.1, 0.6, 0.2);
        Guide(h, hyst, 800);
        double reactive = Guide(h, hyst, 800);
        Assert.That(ppec, Is.LessThan(0.85 * reactive), $"ppec {ppec:F3} px, hysteresis {reactive:F3} px");
        Assert.That(a.PeriodSec, Is.EqualTo(Worm).Within(10));
    }

    /// <summary>The model must follow the newest data all night. PHD2's keeps
    /// the first 2.8 hours and loses the period after them.</summary>
    [Test]
    public void ALongNight_KeepsThePeriodAndTheGain() {
        var m = new Mount(); var a = New(m);
        Guide(m, a, 1200, 5);
        double early = Guide(m, a, 800, 5);
        Guide(m, a, 3000, 5);
        double late = Guide(m, a, 800, 5);
        Assert.That(a.PeriodSec, Is.EqualTo(Worm).Within(10));
        Assert.That(late, Is.LessThan(1.15 * early), $"early {early:F3} px, late {late:F3} px");
    }

    [Test]
    public void TimeWithoutData_IsNotInvented() {
        var t = Enumerable.Range(0, 100).Select(i => 40_000.0 + 2.0 * i).ToArray();
        var y = t.Select(_ => 7.0).ToArray();
        var (rt, rg, _) = GaussianProcessGuider.Regularize(t, y, t.Select(_ => 1.0).ToArray());
        Assert.That(rt.First(), Is.GreaterThanOrEqualTo(40_000));
        Assert.That(rg, Is.All.EqualTo(7.0).Within(1e-9));
    }

    [Test]
    public void ALostStar_IsBridgedOnlyByALearnedModel() {
        var young = new Mount(); var a = New(young, Worm);
        Guide(young, a, 60);
        young.Wait(2.2);
        Assert.That(a.Deduce(2.2), Is.Zero, "nothing learned yet");

        var m = new Mount(); a = New(m, Worm);
        Guide(m, a, 900);
        double start = m.GearTime, moved = 0, worst = 0;
        for (int i = 0; i < 40; i++) {
            m.Wait(2.2);
            double c = a.Deduce(2.2);
            m.Moved += c; moved += Math.Abs(c);
            worst = Math.Max(worst, Math.Abs(m.Error));
        }
        double alone = Enumerable.Range(0, 41).Max(i => Math.Abs(Gear(start + 2.2 * i) - Gear(start)));
        Assert.That(moved, Is.GreaterThan(0));
        Assert.That(worst, Is.LessThan(0.6 * alone), $"with the model {worst:F2} px, without {alone:F2} px");
    }

    /// <summary>A dither west turns the worm ahead. With 25 s of gear time each
    /// way, only the right sign keeps the model in step.</summary>
    [Test]
    public void ADither_MovesTheWormTheRightWay() {
        double Run(double sign) {
            var m = new Mount(); var a = New(m, Worm, auto: false);
            Guide(m, a, 500);
            for (int d = 0; d < 6; d++) {
                double before = Gear(m.GearTime);
                m.GearTime += 25;
                // The star is back on the lock when the dither has settled.
                m.Moved += Gear(m.GearTime) - before;
                a.Dithered(sign * 50, 2.0);
                Guide(m, a, 3);
                a.SettleDone(true);
                Guide(m, a, 60);
            }
            return Guide(m, a, 200);
        }
        double right = Run(+1), wrong = Run(-1);
        Assert.That(right, Is.LessThan(wrong), $"right {right:F3} px, wrong {wrong:F3} px");
    }

    [TestCase(60.0, 0.0, true, TestName = "Restart_AfterAMinute_KeepsTheModel")]
    [TestCase(300.0, 0.0, false, TestName = "Restart_AfterMostOfAWormTurn_StartsOver")]
    [TestCase(60.0, 1.0, false, TestName = "Restart_OnAnotherTarget_StartsOver")]
    public void Restart(double pause, double raHours, bool keeps) {
        var m = new Mount(); var a = New(m, Worm, auto: false);
        a.GuidingStarted(5.0, PierSide.pierWest);
        Guide(m, a, 500);
        a.GuidingStopped();
        m.Wait(pause);
        a.GuidingStarted(5.0 + raHours, PierSide.pierWest);
        Assert.That(a.LearnedFraction, keeps ? Is.GreaterThan(0.9) : Is.Zero);
    }

    /// <summary>Stop, watch the camera in Loop, start again: the pause counts
    /// from the end of the guiding, not from the end of the Loop.</summary>
    [Test]
    public void Restart_AfterALongLoop_StartsOver() {
        var m = new Mount(); var a = New(m, Worm, auto: false);
        a.GuidingStarted(5.0, PierSide.pierWest);
        Guide(m, a, 500);
        a.GuidingStopped();
        m.Wait(300);
        a.GuidingStopped();
        a.GuidingStarted(5.0, PierSide.pierWest);
        Assert.That(a.LearnedFraction, Is.Zero);
    }

    [Test]
    public void Restart_OnTheOtherPierSide_StartsOver_ButKeepsThePeriod() {
        var m = new Mount(); var a = New(m);
        a.GuidingStarted(5.0, PierSide.pierWest);
        Guide(m, a, 900);
        double period = a.PeriodSec;
        a.GuidingStopped();
        a.GuidingStarted(5.0, PierSide.pierEast);
        Assert.That(a.LearnedFraction, Is.Zero);
        Assert.That(a.PeriodSec, Is.EqualTo(period).And.Not.EqualTo(200));
    }

    [Test]
    public void ChangingTheWeights_KeepsWhatWasLearned() {
        var m = new Mount(); var a = New(m);
        Guide(m, a, 900);
        double period = a.PeriodSec, learned = a.LearnedFraction;
        a.Configure(0.8, 0.3, 0.1, 200, true);
        Assert.That(a.PeriodSec, Is.EqualTo(period));
        Assert.That(a.LearnedFraction, Is.EqualTo(learned));
        a.Configure(0.8, 0.3, 0.1, 480, false);
        Assert.That(a.PeriodSec, Is.EqualTo(480), "a period the user typed is used");
    }
}
