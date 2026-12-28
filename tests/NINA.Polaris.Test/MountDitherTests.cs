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

using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.Core.Enum;
using NINA.Image.Interfaces;
using NINA.INDI.Client;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Sequencer;
using NINA.Polaris.Services.Sequencer.Containers;
using NINA.Polaris.Services.Sequencer.Instructions;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>Dithering without a guider: where it goes, what the mount is told,
/// and when the mount must be left alone.</summary>
[TestFixture]
public class MountDitherTests {

    // An interface answered from a dictionary of property values, with the
    // method calls recorded. Anything not listed answers its type's default.
    public class Fake : DispatchProxy {
        public Dictionary<string, object?> Values = new();
        public List<(string Name, object?[] Args)> Calls = new();
        protected override object? Invoke(MethodInfo? m, object?[]? args) {
            if (m!.Name.StartsWith("get_")) {
                if (Values.TryGetValue(m.Name[4..], out var v)) return v;
            } else Calls.Add((m.Name, args ?? []));
            if (m.ReturnType == typeof(Task)) return Task.CompletedTask;
            return m.ReturnType.IsValueType && m.ReturnType != typeof(void) ? Activator.CreateInstance(m.ReturnType) : null;
        }
    }

    private static (T Face, Fake Fake) Make<T>(params (string, object?)[] values) where T : class {
        var face = DispatchProxy.Create<T, Fake>();
        var fake = (Fake)(object)face;
        foreach (var (k, v) in values) fake.Values[k] = v;
        return (face, fake);
    }

    private ProfileService _profiles = null!;
    private EquipmentManager _equip = null!;
    private Fake _mount = null!;
    private MountDitherService _dither = null!;

    [SetUp]
    public void SetUp() {
        var cfg = new ConfigurationBuilder().Build();
        _profiles = new ProfileService(cfg, NullLogger<ProfileService>.Instance);
        _profiles.ActiveEquipmentProfile.GuiderDriver = "native";
        _profiles.ActiveEquipmentProfile.FocalLengthMm = 400;
        _profiles.ActiveEquipmentProfile.DitherWithMount = true;
        _equip = new EquipmentManager(new IndiClient("localhost", 7624), NullLogger<EquipmentManager>.Instance,
            new NINA.Polaris.Services.Alpaca.AlpacaDiscoveryCache(),
            new NINA.Polaris.Services.Simulator.Gear.SimGearService());
        var (scope, mount) = Make<ITelescope>(("IsConnected", true), ("IsTracking", true), ("Declination", 0.0),
            ("Capabilities", MountCapabilities.AltAz with { SupportsPulseGuide = true }),
            ("GuideRateArcsecPerSec", ((double, double)?)(150.0, 150.0)));   // out of range: half sidereal is used
        _mount = mount;
        var (cam, _) = Make<ICamera>(("IsConnected", true), ("PixelSizeX", 3.76), ("BinX", 1));
        Put("Telescope", scope);
        Put("Camera", cam);
        _dither = new MountDitherService(_equip, _profiles, NullLogger<MountDitherService>.Instance);
    }

    private void Put(string property, object value) =>
        typeof(EquipmentManager).GetProperty(property)!.GetSetMethod(true)!.Invoke(_equip, [value]);

    private List<(GuideDirections Dir, int Ms)> Pulses() => _mount.Calls.Where(c => c.Name == "PulseGuideAsync")
        .Select(c => ((GuideDirections)c.Args[0]!, (int)c.Args[1]!)).ToList();

    // ---- where it goes ----

    [Test]
    public void OffsetsStayAroundTheTarget_AndEachMoveIsWorthMaking() {
        var rnd = new Random(1);
        (double Ra, double Dec) at = (0, 0);
        double sumRa = 0, sumDec = 0, far = 0;
        const int N = 5000;
        for (int i = 0; i < N; i++) {
            var to = MountDitherService.NextOffset(rnd, 5, false, at);
            Assert.That(Math.Sqrt(Math.Pow(to.Ra - at.Ra, 2) + Math.Pow(to.Dec - at.Dec, 2)), Is.GreaterThanOrEqualTo(2.5));
            far = Math.Max(far, Math.Sqrt(to.Ra * to.Ra + to.Dec * to.Dec));
            sumRa += to.Ra; sumDec += to.Dec;
            at = to;
        }
        Assert.That(far, Is.LessThanOrEqualTo(15.0001), "three times the amount at most");
        Assert.That((Math.Abs(sumRa / N), Math.Abs(sumDec / N)), Is.LessThan((0.4, 0.4)), "it doesn't walk away");
    }

    [Test]
    public void RaOnly_NeverMovesDec() {
        var rnd = new Random(2);
        (double Ra, double Dec) at = (0, 0);
        for (int i = 0; i < 200; i++) {
            at = MountDitherService.NextOffset(rnd, 5, true, at);
            Assert.That(at.Dec, Is.Zero);
        }
    }

    // ---- what the mount is told ----

    [Test]
    public async Task ThePulsesAreTheMoveInArcsecOverTheGuideRate() {
        _mount.Values["GuideRateArcsecPerSec"] = ((double, double)?)(60.0, 60.0);
        Assert.That(await _dither.DitherAsync(5, false, 0), Is.True);
        var p = Pulses();
        Assert.That(p, Is.Not.Empty);
        // 5 px at 1.94 arcsec/px and 60 arcsec/s: 162 ms for one amount, 485 ms for three.
        double total = Math.Sqrt(p.GroupBy(x => x.Dir is GuideDirections.guideEast or GuideDirections.guideWest)
            .Sum(g => Math.Pow(g.Sum(x => x.Ms), 2)));
        Assert.That(total, Is.InRange(78, 490));
        Assert.That(p.Count, Is.LessThanOrEqualTo(2), "one pulse per axis");
    }

    [Test]
    public async Task ALongMoveGoesInSeveralPulses() {
        _mount.Values["GuideRateArcsecPerSec"] = ((double, double)?)(60.0, 60.0);
        Assert.That(await _dither.DitherAsync(100, true, 0), Is.True);   // 1.6 s to 9.7 s
        var p = Pulses();
        Assert.That(p.Select(x => x.Ms), Is.All.LessThanOrEqualTo(MountDitherService.MaxPulseMs));
        Assert.That(p.Select(x => x.Dir).Distinct().Count(), Is.EqualTo(1));
        Assert.That(p.Sum(x => x.Ms), Is.GreaterThan(1600));
    }

    [TestCase(null, null, 7.52, 7.52)]
    [TestCase(3.0, 0.0, 3.0, 7.52)]
    [TestCase(double.NaN, 1000.0, 7.52, 7.52)]
    [TestCase(7.5, 15.0, 7.5, 15.0)]
    public void ARateThatMakesNoSenseIsHalfSidereal(double? ra, double? dec, double wantRa, double wantDec) {
        var r = MountDitherService.Rates(ra == null ? null : (ra.Value, dec!.Value));
        Assert.That((r.Ra, r.Dec), Is.EqualTo((wantRa, wantDec)).Within(0.01));
    }

    // ---- when it must not move ----

    [TestCase("IsConnected", false, "not connected")]
    [TestCase("IsParked", true, "parked")]
    [TestCase("IsSlewing", true, "slewing")]
    [TestCase("IsTracking", false, "tracking")]
    public async Task AMountThatIsNotReadyIsLeftAlone(string property, bool value, string reason) {
        _mount.Values[property] = value;
        Assert.That(_dither.Obstacle(), Does.Contain(reason));
        Assert.That(await _dither.DitherAsync(5, false, 0), Is.False);
        Assert.That(Pulses(), Is.Empty);
    }

    [Test]
    public void ItNeedsPulsesAndTheImageScale() {
        _mount.Values["Capabilities"] = MountCapabilities.AltAz;
        Assert.That(_dither.Obstacle(), Does.Contain("guide pulses"));
        _mount.Values["Capabilities"] = MountCapabilities.AltAz with { SupportsPulseGuide = true };
        _profiles.ActiveEquipmentProfile.FocalLengthMm = 0;
        Assert.That(_dither.Obstacle(), Does.Contain("focal length"));
    }

    private static IGuider Guider(string state, bool connected = true, bool settling = false) =>
        Make<IGuider>(("IsConnected", connected), ("AppState", state), ("IsGuiding", state == "Guiding"),
            ("IsCalibrating", state == "Calibrating"), ("IsPaused", state == "Paused"), ("IsSettling", settling)).Face;

    [TestCase("Stopped", true)]
    [TestCase("Looping", true)]
    [TestCase("Selected", true)]
    [TestCase("Guiding", false)]
    [TestCase("LostLock", false)]
    [TestCase("Calibrating", false)]
    [TestCase("Paused", false)]
    [TestCase("Slewing", false)]
    public void ItOnlyStandsInForAGuiderThatIsNotInUse(string state, bool expected)
        => Assert.That(_dither.StandsInFor(Guider(state)), Is.EqualTo(expected));

    /// <summary>PHD2 goes on guiding when the connection to it drops, and would
    /// pull the star back while the next frame is exposed.</summary>
    [Test]
    public void AGuiderThatVanishedWhileGuidingMayStillBeGuiding() {
        Assert.That(_dither.StandsInFor(Guider("Stopped", connected: false)), Is.True, "never guided: nothing to disturb");
        _dither.StandsInFor(Guider("Guiding"));
        Assert.That(_dither.StandsInFor(Guider("Stopped", connected: false)), Is.False);
        Assert.That(_dither.StandsInFor(Guider("Stopped")), Is.True, "still connected and stopped: somebody stopped it");
    }

    [Test]
    public void OffUnlessTheRigAsksForIt() {
        _profiles.ActiveEquipmentProfile.DitherWithMount = false;
        Assert.That(_dither.StandsInFor(Guider("Stopped", connected: false)), Is.False);
        Assert.That(new NINA.Polaris.Services.EquipmentProfile().DitherWithMount, Is.False);
    }

    // ---- LIVE ----

    private async Task<LiveStackTriggersStatus> LiveFramesAsync(params int[] frames) {
        var cfg = new ConfigurationBuilder().Build();
        var relay = new ImageRelayService(NullLogger<ImageRelayService>.Instance);
        var stack = new LiveStackingService(relay, NullLogger<LiveStackingService>.Instance);
        var solver = new PlateSolveService(cfg, NullLogger<PlateSolveService>.Instance);
        var stream = new CameraStreamService(_equip, relay, NullLogger<CameraStreamService>.Instance, new CaptureProgressService());
        var slew = new SlewCenterService(_equip, solver, _profiles, stream, NullLogger<SlewCenterService>.Instance);
        var guiders = new ActiveGuiderProvider(_profiles, new PHD2Client(NullLogger<PHD2Client>.Instance),
            new NativeGuider(_equip, _profiles, NullLogger<NativeGuider>.Instance));
        var af = new AutoFocusService(_equip, relay, guiders, _profiles, NullLogger<AutoFocusService>.Instance);
        var triggers = new LiveStackTriggersService(stack, _profiles, _equip, af, slew, solver, guiders,
            new DitherBarrier(guiders, _profiles, NullLogger<DitherBarrier>.Instance, _dither),
            NullLogger<LiveStackTriggersService>.Instance);
        var s = triggers.Settings;
        _profiles.ActiveEquipmentProfile.DitherProfile =
            new DitherSettings { Enabled = true, EveryNFrames = 3, Pixels = 2, SettleTime = 0 };
        (s.RefocusEnabled, s.RecenterEnabled) = (false, false);
        foreach (int n in frames)
            await stack.RaiseFrameIntegratedAsync(new LiveStackFrameInfo(n, null!, 1.5, 80, DateTime.UtcNow, 40, 40));
        return triggers.CurrentStatus;
    }

    [Test]
    public async Task Live_DithersEveryNFramesWithoutAGuider() {
        var st = await LiveFramesAsync(2, 3, 4, 5, 6);
        Assert.That(st.LastDitherFrame, Is.EqualTo(6));
        Assert.That(st.LastError, Is.Null);
        Assert.That(Pulses(), Is.Not.Empty);
    }

    [Test]
    public async Task Live_SaysWhatKeepsTheMountFromDithering() {
        _mount.Values["IsTracking"] = false;
        var st = await LiveFramesAsync(3, 4);
        Assert.That(st.LastError, Is.EqualTo("Dither skipped: mount not tracking"));
        Assert.That(st.LastDitherFrame, Is.Null);
    }

    [Test]
    public void TheSequencerAdvisorDoesNotAskForGuiding() {
        var root = new SequentialContainer { Items = { new DitherInstruction() } };
        Assert.That(SequenceAdvisor.Review(root), Has.Some.Contains("Start Guiding"));
        Assert.That(SequenceAdvisor.Review(root, ditherWithMount: true), Has.None.Contains("Start Guiding"));
    }
}
