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
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Sky;

namespace NINA.Polaris.Test;

/// <summary>When and where a recording of the ISS happens, and in which order.</summary>
[TestFixture]
public class IssCaptureTests {
    private static readonly DateTime Aim = new(2027, 1, 2, 21, 20, 0, DateTimeKind.Utc);

    private static SatellitePass Pass(double startBefore, double endAfter, double speed = 1) {
        PassPoint P(double s) => new(Aim.AddSeconds(s), 60, 135, 480);
        return new SatellitePass(P(-startBefore), P(0), P(endAfter), false, true, -2.4, speed, 47);
    }
    private static PassPoint Look(DateTime t) => new(t, 60 - Math.Abs((t - Aim).TotalSeconds) / 10, 135, 480);

    [Test]
    public void Pass_IsRecordedAroundItsHighestPoint() {
        var plan = IssCapturePlan.ForPass(Pass(200, 180), Look, frameDiagonalDeg: 4, marginSec: 10, sunAltDeg: -12);
        Assert.That(plan.AimUtc, Is.EqualTo(Aim));
        Assert.That(plan.InFrameSec, Is.EqualTo(4));
        Assert.That(plan.StartUtc, Is.EqualTo(Aim.AddSeconds(-12)));
        Assert.That(plan.StopUtc, Is.EqualTo(Aim.AddSeconds(12)));
        Assert.That(plan.HoldUtc, Is.LessThan(plan.StartUtc));
        Assert.That(plan.PointUtc, Is.LessThan(plan.HoldUtc.AddMinutes(-4)));
    }

    [Test]
    public void Pass_ThatEndsInShadowAtTheTop_IsCaughtWhileStillLit() {
        // The highest point one can see is the last one before the shadow.
        var plan = IssCapturePlan.ForPass(Pass(200, 0), Look, 4, 10, -12);
        Assert.That(plan.AimUtc, Is.EqualTo(Aim.AddSeconds(-2)));
        Assert.That(plan.AltDeg, Is.EqualTo(59.8).Within(1e-9), "the direction belongs to that moment");
    }

    [Test]
    public void Pass_ShorterThanTheCrossing_IsCaughtInItsMiddle() {
        var plan = IssCapturePlan.ForPass(Pass(2, 1), Look, 8, 10, -12);
        Assert.That(plan.AimUtc, Is.EqualTo(Aim.AddSeconds(-0.5)));
    }

    [Test]
    public void AltAz_ComesBackFromRaDec() {
        foreach (var lat in new[] { -47.7, -5.18, 0.5, 35.0, 60.0 })
            foreach (var alt in new[] { 11.0, 45, 80 })
                foreach (var az in new[] { 3.0, 100, 181, 275, 355 }) {
                    var (ra, dec) = IssCapturePlan.AltAzToRaDec(alt, az, Aim, lat, -37.36);
                    var (alt2, az2) = AltitudeService.RaDecToAltAz(ra, dec, Aim, lat, -37.36);
                    Assert.That(alt2, Is.EqualTo(alt).Within(1e-3), $"{lat} {alt} {az}");
                    Assert.That(az2, Is.EqualTo(az).Within(1e-3), $"{lat} {alt} {az}");
                }
    }

    // ---- the run ----

    /// <summary>A rig on a clock that jumps instead of waiting.</summary>
    private sealed class FakeRig : IIssCaptureRig {
        public DateTime Now = Aim.AddHours(-2);
        public DateTime AimNow = Aim;
        public double SunAlt = -12;
        public bool Busy, NoFrames, PointingFails, Hang;
        public readonly List<(DateTime At, string What)> Log = new();
        private void Note(string what) => Log.Add((Now, what));
        public DateTime At(string what) => Log.Single(x => x.What == what).At;

        public DateTime UtcNow => Now;
        public async Task Delay(TimeSpan time, CancellationToken ct) {
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            ct.ThrowIfCancellationRequested();
            Now += time;
        }
        public IssCapturePlan? Plan(IssCaptureRequest req) {
            var p = IssCapturePlan.ForPass(Pass(200, 180), Look, 4, req.MarginSec, SunAlt);
            var late = AimNow - Aim;
            return p with { AimUtc = AimNow, StartUtc = p.StartUtc + late, StopUtc = p.StopUtc + late,
                HoldUtc = p.HoldUtc + late, PointUtc = p.PointUtc + late };
        }
        public Task RefreshOrbitAsync(CancellationToken ct) { Note("orbit"); AimNow = Aim.AddSeconds(3); return Task.CompletedTask; }
        public void CheckReady(IssCaptureRequest req, IssCapturePlan plan) { }
        public void ThrowIfBusy() { if (Busy) throw new IssCaptureException("busy", "a sequence"); }
        public Task BeginAsync(IssCaptureRequest req, CancellationToken ct) { Note("begin"); return Task.CompletedTask; }
        public Task<string?> PointAtAsync(IssCapturePlan plan, CancellationToken ct) {
            Note("point");
            if (PointingFails) throw new IssCaptureException("The mount didn't reach the position in time.");
            Now += TimeSpan.FromSeconds(70);
            return Task.FromResult<string?>("not solved");
        }
        public Task<string?> PointAtMoonAsync(DateTime deadline, CancellationToken ct) { Note("moon"); return Task.FromResult<string?>(null); }
        public Task<string?> StandStillAsync(CancellationToken ct) { Note("still"); return Task.FromResult<string?>(null); }
        public Task StartCameraAsync(IssCaptureRequest req, CancellationToken ct) { Note("camera"); return Task.CompletedTask; }
        public void StartRecording(IssCaptureRequest req, IssCapturePlan plan) => Note("record");
        public Task<IssRecording?> StopRecordingAsync(IssCapturePlan plan) {
            Note("stop");
            return Task.FromResult(NoFrames ? null : new IssRecording("iss.ser", 100, 0, 50));
        }
        public Task RestoreAsync() { Note("restore"); return Task.CompletedTask; }
        public void Notify(string kind, string text) => Note("say " + kind);
    }

    private static IssCaptureRequest Request(bool move = true, string? body = null, bool filter = false) =>
        new(body == null ? "pass" : "transit", Aim, body, move, 0.0005, 200, 1, 8, 10, filter);
    private static IssCaptureService Service(FakeRig rig) => new(rig, NullLogger<IssCaptureService>.Instance);

    [Test]
    public async Task Run_PointsStandsStillAndRecords_OnTheTimesOfTheNewestOrbit() {
        var rig = new FakeRig();
        var iss = Service(rig);
        iss.Schedule(Request());
        await iss.Running!;
        Assert.That(iss.State, Is.EqualTo(IssCaptureState.Done), iss.Error);
        Assert.That(rig.Log.Select(x => x.What), Is.EqualTo(new[] {
            "orbit", "say warn", "begin", "point", "still", "camera", "record", "stop", "say ok", "restore" }));
        // Three seconds later than the orbit it was scheduled with.
        Assert.That(rig.At("record"), Is.EqualTo(Aim.AddSeconds(3 - 12)));
        Assert.That(rig.At("stop"), Is.EqualTo(Aim.AddSeconds(3 + 12)));
        Assert.That(rig.At("point") - rig.At("say warn"), Is.EqualTo(TimeSpan.FromSeconds(60)), "a minute of warning");
        Assert.That(rig.At("still"), Is.EqualTo(iss.Plan!.HoldUtc), "the target was calculated for this moment");
        Assert.That(iss.Warnings, Is.EqualTo(new[] { "not solved" }));
        Assert.That(iss.Result!.MiddleFrame, Is.EqualTo(50));
    }

    [Test]
    public async Task Run_WithoutTheMount_OnlyRecords() {
        var rig = new FakeRig();
        var iss = Service(rig);
        iss.Schedule(Request(move: false));
        await iss.Running!;
        Assert.That(rig.Log.Select(x => x.What), Is.EqualTo(new[] {
            "orbit", "begin", "camera", "record", "stop", "say ok", "restore" }));
    }

    [Test]
    public async Task Run_LeavesTheRigAlone_WhenSomethingElseIsRunning() {
        var rig = new FakeRig { Busy = true };
        var iss = Service(rig);
        iss.Schedule(Request());
        await iss.Running!;
        Assert.That(iss.State, Is.EqualTo(IssCaptureState.Failed));
        Assert.That(iss.ErrorDetail, Is.EqualTo("a sequence"));
        Assert.That(rig.Log.Select(x => x.What), Has.No.Member("begin").And.No.Member("restore"));
    }

    [Test]
    public async Task Run_PutsTheRigBack_WhenThePointingFails() {
        var rig = new FakeRig { PointingFails = true };
        var iss = Service(rig);
        iss.Schedule(Request());
        await iss.Running!;
        Assert.That(iss.State, Is.EqualTo(IssCaptureState.Failed));
        Assert.That(rig.Log.Select(x => x.What), Has.No.Member("record"));
        Assert.That(rig.Log[^1].What, Is.EqualTo("restore"));
    }

    [Test]
    public async Task Run_WithoutFrames_SaysSo() {
        var iss = Service(new FakeRig { NoFrames = true });
        iss.Schedule(Request());
        await iss.Running!;
        Assert.That(iss.State, Is.EqualTo(IssCaptureState.Failed));
        Assert.That(iss.Result, Is.Null);
    }

    [Test]
    public async Task Cancel_EndsTheWait_AndLetsAnotherBeScheduled() {
        var rig = new FakeRig { Hang = true };
        var iss = Service(rig);
        iss.Schedule(Request());
        Assert.Throws<IssCaptureException>(() => iss.Schedule(Request()), "one at a time");
        Assert.That(iss.IsNear, Is.False, "hours away, it doesn't block a sequence");
        await iss.CancelAsync();
        Assert.That(iss.State, Is.EqualTo(IssCaptureState.Cancelled));
        Assert.That(rig.Log, Is.Empty);
        Assert.DoesNotThrow(() => iss.Schedule(Request()));
        await iss.CancelAsync();
    }

    [Test]
    public void TheMount_NeverMovesByDayNorToTheSun() {
        Assert.Throws<IssCaptureException>(() => Service(new FakeRig()).Prepare(Request(move: true, "Sun", filter: true)));
        Assert.Throws<IssCaptureException>(() => Service(new FakeRig { SunAlt = 20 }).Prepare(Request(move: true, "Moon")));
        Assert.DoesNotThrow(() => Service(new FakeRig { SunAlt = 20 }).Prepare(Request(move: false, "Moon")));
        Assert.DoesNotThrow(() => Service(new FakeRig()).Prepare(Request(move: true, "Moon")));
    }

    [Test]
    public void TheSun_NeedsTheFilterConfirmed() {
        var iss = Service(new FakeRig { SunAlt = 20 });
        Assert.Throws<IssCaptureException>(() => iss.Prepare(Request(move: false, "Sun")));
        Assert.DoesNotThrow(() => iss.Prepare(Request(move: false, "Sun", filter: true)));
    }

    [Test]
    public void TooLate_IsRefused() {
        var iss = Service(new FakeRig { Now = Aim.AddSeconds(-60) });
        Assert.Throws<IssCaptureException>(() => iss.Prepare(Request()));
        Assert.DoesNotThrow(() => iss.Prepare(Request(move: false)), "the camera alone is quick");
    }
}
