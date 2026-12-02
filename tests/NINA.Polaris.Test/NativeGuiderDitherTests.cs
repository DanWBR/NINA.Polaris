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
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.Guider.Portable;
using NINA.INDI.Client;
using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// Native-guider dither direction (issue #94). RA-only dithers used to move the
/// lock along the guide camera's X axis, which is RA only when the camera sits
/// at ~0°/180°. On a guide camera with RA at 81° to camera X they went almost
/// entirely into Dec, and always the same way.
/// </summary>
[TestFixture]
public class NativeGuiderDitherTests {

    // The reporting rig, as measured (RA axis 81.0°, Dec -11.2°) and as stored
    // after the pier-side convention flipped the RA sign (RA -99.0°).
    private static readonly GuideCalibration RigMeasured = new(
        XAngle: 1.414, YAngle: -0.195, XRate: 0.00113, YRate: 0.00114,
        DeclinationRad: -0.44, IsValid: true);
    private static readonly GuideCalibration RigStored = new(
        XAngle: -1.7278432910197257, YAngle: -0.19525262802766108, XRate: 0.00113, YRate: 0.00114,
        DeclinationRad: -0.44, IsValid: true);
    // Guide camera turned a quarter turn: RA along camera Y.
    private static readonly GuideCalibration QuarterTurn = new(
        XAngle: Math.PI / 2, YAngle: Math.PI, XRate: 0.002, YRate: 0.002,
        DeclinationRad: 0, IsValid: true);
    private static readonly GuideCalibration Unrotated = new(
        XAngle: 0, YAngle: Math.PI / 2, XRate: 0.002, YRate: 0.002,
        DeclinationRad: 0, IsValid: true);

    private static IEnumerable<TestCaseData> Calibrations() {
        yield return new TestCaseData(RigMeasured).SetName("RaOnly_Rig_AsMeasured_81deg");
        yield return new TestCaseData(RigStored).SetName("RaOnly_Rig_AsStored_minus99deg");
        yield return new TestCaseData(QuarterTurn).SetName("RaOnly_QuarterTurn_90deg");
        yield return new TestCaseData(Unrotated).SetName("RaOnly_Unrotated_0deg");
    }

    private static NativeGuider NewGuider(GuideCalibration cal) {
        var cfg = new ConfigurationBuilder().Build();
        var profiles = new ProfileService(cfg, NullLogger<ProfileService>.Instance);
        var indi = new IndiClient("localhost", 7624);
        var equip = new EquipmentManager(indi, NullLogger<EquipmentManager>.Instance,
            new NINA.Polaris.Services.Alpaca.AlpacaDiscoveryCache(),
            new NINA.Polaris.Services.Simulator.Gear.SimGearService());
        var g = new NativeGuider(equip, profiles, NullLogger<NativeGuider>.Instance);
        g.InstallSessionForTest("Guiding");
        g.InstallCalibratedLoopForTest(cal);
        return g;
    }

    /// <summary>One dither through the real DitherAsync: the camera-frame move
    /// of the lock position.</summary>
    private static async Task<(double Dx, double Dy)> DitherOnce(NativeGuider g, bool raOnly) {
        var before = g.LockForTest;
        await g.DitherAsync(pixels: 2, raOnly: raOnly, settlePixels: 1, settleTime: 5, settleTimeout: 60);
        var after = g.LockForTest;
        return (after.X - before.X, after.Y - before.Y);
    }

    /// <summary>The bug itself: whatever way the guide camera sits, an RA-only
    /// dither moves the mount in RA, with Dec no larger than the calibration's
    /// own orthogonality error allows.</summary>
    [TestCaseSource(nameof(Calibrations))]
    public async Task RaOnly_MovesAlongCalibratedRaAxis(GuideCalibration cal) {
        var g = NewGuider(cal);
        double maxDecFraction = Math.Sin(cal.OrthogonalityErrorDeg * Math.PI / 180.0) + 1e-9;
        for (int i = 0; i < 200; i++) {
            var (dx, dy) = await DitherOnce(g, raOnly: true);
            double mag = Math.Sqrt(dx * dx + dy * dy);
            var (ra, dec) = MountCoordTransform.CameraToMount(cal, dx, dy);

            Assert.That(mag, Is.InRange(1.0 - 1e-9, 2.0 + 1e-9), "between half and all of the 2 px requested");
            Assert.That(Math.Abs(ra), Is.EqualTo(mag).Within(1e-9), "the whole move should be along RA");
            Assert.That(Math.Abs(dec), Is.LessThanOrEqualTo(mag * maxDecFraction),
                "an RA-only dither moved the mount in Dec");
        }
    }

    /// <summary>With RA along camera Y, the lock moves in camera Y only.</summary>
    [Test]
    public async Task RaOnly_QuarterTurnCamera_MovesCameraYNotX() {
        var g = NewGuider(QuarterTurn);
        for (int i = 0; i < 100; i++) {
            var (dx, dy) = await DitherOnce(g, raOnly: true);
            Assert.That(Math.Abs(dx), Is.LessThan(1e-9));
            Assert.That(Math.Abs(dy), Is.InRange(1.0 - 1e-9, 2.0 + 1e-9));
        }
    }

    /// <summary>The second effect: RA-only always used angle 0, so every dither
    /// moved the lock the same way. Both signs must occur, about equally.</summary>
    [Test]
    public async Task RaOnly_SignIsRandom_SoTheLockDoesNotWalkOneWay() {
        var g = NewGuider(RigStored);
        int positive = 0, n = 1000;
        for (int i = 0; i < n; i++) {
            var (dx, dy) = await DitherOnce(g, raOnly: true);
            var (ra, _) = MountCoordTransform.CameraToMount(RigStored, dx, dy);
            if (ra > 0) positive++;
        }
        // Binomial(1000, 0.5): 420..580 is beyond five standard deviations.
        Assert.That(positive, Is.InRange(420, 580), "RA dithers should go both ways about equally");
    }

    /// <summary>Not RA-only: unchanged, a random direction of the same size.</summary>
    [Test]
    public async Task AnyDirection_UsesBothCameraAxes() {
        var g = NewGuider(RigMeasured);
        bool usedX = false, usedY = false;
        for (int i = 0; i < 100; i++) {
            var (dx, dy) = await DitherOnce(g, raOnly: false);
            Assert.That(Math.Sqrt(dx * dx + dy * dy), Is.InRange(1.0 - 1e-9, 2.0 + 1e-9));
            if (Math.Abs(dx) > 0.5) usedX = true;
            if (Math.Abs(dy) > 0.5) usedY = true;
        }
        Assert.That(usedX && usedY, Is.True);
    }

    /// <summary>Without a calibration there is no RA axis to follow: fall back
    /// to the random-angle dither rather than camera X.</summary>
    [Test]
    public async Task RaOnly_WithoutCalibration_FallsBackToARandomDirection() {
        var g = NewGuider(GuideCalibration.Invalid);
        bool usedY = false;
        for (int i = 0; i < 100; i++) {
            var (dx, dy) = await DitherOnce(g, raOnly: true);
            Assert.That(Math.Sqrt(dx * dx + dy * dy), Is.InRange(1.0 - 1e-9, 2.0 + 1e-9));
            if (Math.Abs(dy) > 0.5) usedY = true;
        }
        Assert.That(usedY, Is.True);
    }

    /// <summary>The guide-log marker: Dithered carries the RA/Dec offset and the
    /// real new lock position (the log used to write the first post-dither error
    /// and a lock of 0, 0).</summary>
    [Test]
    public async Task Dithered_ReportsTheMountOffsetAndTheNewLock() {
        var g = NewGuider(RigStored);
        var seen = new List<GuideDitherInfo>();
        g.Dithered += d => seen.Add(d);

        var (dx, dy) = await DitherOnce(g, raOnly: true);

        var after = g.LockForTest;
        var (ra, dec) = MountCoordTransform.CameraToMount(RigStored, dx, dy);
        Assert.Multiple(() => {
            Assert.That(seen, Has.Count.EqualTo(1));
            Assert.That(seen[0].LockX, Is.EqualTo(after.X).Within(1e-9));
            Assert.That(seen[0].LockY, Is.EqualTo(after.Y).Within(1e-9));
            Assert.That(seen[0].RaPixels, Is.EqualTo(ra).Within(1e-9));
            Assert.That(seen[0].DecPixels, Is.EqualTo(dec).Within(1e-9));
            Assert.That(Math.Abs(seen[0].RaPixels), Is.InRange(1.0 - 1e-9, 2.0 + 1e-9));
        });
    }
}
