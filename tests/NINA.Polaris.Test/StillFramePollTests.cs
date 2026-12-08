using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NINA.Image.Portable.Streaming;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>Issue #101: a still exposure on a Player One (and SVBony) camera
/// held the SDK lock for the whole exposure, so temperature and cooler reads,
/// and the status endpoints behind them, waited up to a minute.</summary>
[TestFixture]
public class StillFramePollTests {
    private enum Rc { Ok, Timeout, Broken }

    [Test]
    public void ReturnsTheFirstResultThatIsNotATimeout() {
        int calls = 0;
        var rc = StillFramePoll.Wait(wait => ++calls < 4 ? Rc.Timeout : Rc.Ok, Rc.Timeout, 10_000);
        Assert.That(rc, Is.EqualTo(Rc.Ok));
        Assert.That(calls, Is.EqualTo(4));
    }

    [Test]
    public void AnErrorThatIsNotATimeoutEndsTheWaitAtOnce() {
        int calls = 0;
        var rc = StillFramePoll.Wait(wait => { calls++; return Rc.Broken; }, Rc.Timeout, 10_000);
        Assert.That(rc, Is.EqualTo(Rc.Broken));
        Assert.That(calls, Is.EqualTo(1));
    }

    [Test]
    public void EachPollWaitsAtMostTheStreamCap() {
        int longest = 0;
        StillFramePoll.Wait(wait => {
            longest = Math.Max(longest, wait);
            Thread.Sleep(1);
            return Rc.Timeout;
        }, Rc.Timeout, 30);
        Assert.That(longest, Is.LessThanOrEqualTo(StreamStallPolicy.MaxPollWaitMs));
        Assert.That(longest, Is.GreaterThan(0));
    }

    [Test]
    public void GivesUpWithTheTimeoutCodeWhenTheWholeWaitRunsOut() {
        var sw = Stopwatch.StartNew();
        var rc = StillFramePoll.Wait(wait => { Thread.Sleep(wait); return Rc.Timeout; }, Rc.Timeout, 300);
        Assert.That(rc, Is.EqualTo(Rc.Timeout));
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(2_000));
    }

    [Test]
    public void AnAbortStopsTheWait() {
        bool aborted = false;
        int calls = 0;
        Assert.Throws<OperationCanceledException>(() => StillFramePoll.Wait(wait => {
            if (++calls == 3) aborted = true;
            return Rc.Timeout;
        }, Rc.Timeout, 60_000, () => aborted));
        Assert.That(calls, Is.EqualTo(3));
    }

    [Test]
    public void ACancelledTokenStopsTheWait() {
        using var cts = new CancellationTokenSource();
        int calls = 0;
        Assert.Throws<OperationCanceledException>(() => StillFramePoll.Wait(wait => {
            if (++calls == 2) cts.Cancel();
            return Rc.Timeout;
        }, Rc.Timeout, 60_000, ct: cts.Token));
    }

    /// <summary>The point of the change: a status read that needs the same
    /// lock gets it within one poll while the exposure is still running.</summary>
    [Test]
    public void AStatusReadGetsTheLockDuringALongExposure() {
        var sdk = new object();
        var exposure = Stopwatch.StartNew();
        var capture = Task.Run(() => StillFramePoll.Wait(wait => {
            lock (sdk) {
                Thread.Sleep(wait);
                return exposure.ElapsedMilliseconds > 3_000 ? Rc.Ok : Rc.Timeout;
            }
        }, Rc.Timeout, 10_000));

        Thread.Sleep(500);
        var read = Stopwatch.StartNew();
        lock (sdk) { }
        read.Stop();

        Assert.That(capture.IsCompleted, Is.False, "the exposure should still be running");
        Assert.That(read.ElapsedMilliseconds, Is.LessThan(1_000));
        Assert.That(capture.Result, Is.EqualTo(Rc.Ok));
    }

    private static string Here([CallerFilePath] string p = "") => p;
    private static string Driver(string project, string file) => File.ReadAllText(Path.Combine(
        Path.GetDirectoryName(Here())!, "..", "..", "src", project, file));

    /// <summary>Both still paths wait through the poll, and the only direct
    /// frame calls left with a caller-chosen wait are the short ones inside it
    /// and the video pull loop.</summary>
    [TestCase("NINA.Camera.PlayerOneSdk", "PlayerOneSdkCamera.cs", 1)]
    [TestCase("NINA.Camera.SvbonySdk", "SvbonySdkCamera.cs", 2)]
    public void TheStillPathsWaitThroughThePoll(string project, string file, int stillPolls) {
        var src = Driver(project, file);
        Assert.That(Regex.Matches(src, @"StillFramePoll\.Wait\(").Count, Is.EqualTo(stillPolls));
        Assert.That(src, Does.Not.Contain("bytes.Length), waitMs)"));
    }
}
