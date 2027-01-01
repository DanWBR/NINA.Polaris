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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NINA.INDI.Client;
using NINA.Image.Interfaces;
using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>Which comets LIVE offers to stack on: the ones inside the frame.</summary>
[TestFixture]
public class CometFieldTests {
    private static readonly DateTime Now = new(2026, 12, 31, 4, 0, 0, DateTimeKind.Utc);
    private string _dir = null!;
    private CometEphemerisService _comets = null!;
    private EquipmentManager _equipment = null!;
    private ProfileService _profiles = null!;
    private PlateSolveService _solver = null!;
    private Mock<ITelescope> _mount = null!;
    private CometFieldService _field = null!;
    private CometPosition _at = null!;

    [SetUp]
    public void SetUp() {
        _dir = Path.Combine(Path.GetTempPath(), "polaris-cf-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Profiles:Directory"] = _dir, ["Sky:CometElementsPath"] = Path.Combine(_dir, "comets.json") }).Build();
        _profiles = new ProfileService(config, NullLogger<ProfileService>.Instance);
        _profiles.UpdateEquipmentProfile(_profiles.ActiveEquipmentProfile!.Id, r => r.FocalLengthMm = 411);
        _comets = new CometEphemerisService(CometEphemerisServiceTests.Env(), config, NullLogger<CometEphemerisService>.Instance);
        // Without an epoch, so that nothing changes it in the background.
        _comets.ReplaceElements([new CometElements {
            Name = "C/2026 X2 (Liao-Gao)", Tperi = "2027-01-15T12:31:27", Q = .6742995306868805, E = 1.005852841714685,
            I = 123.8590872010159, OmegaNode = 211.6459798358468, ArgPeriapsis = 105.1407035569068, H = 15.6, N = 4.5 }], "jpl", DateTime.UtcNow);
        _at = _comets.Compute(_comets.AllComets[0], Now, CometStackTracker.SiteOf(_profiles));
        _equipment = new EquipmentManager(new IndiClient("localhost", 7624), NullLogger<EquipmentManager>.Instance,
            new NINA.Polaris.Services.Alpaca.AlpacaDiscoveryCache(), new NINA.Polaris.Services.Simulator.Gear.SimGearService());
        // An ASI2600 with 411 mm: 3.27 x 2.19 degrees, 1.97 from the center to a corner.
        var camera = new Mock<ICamera>();
        camera.SetupGet(c => c.IsConnected).Returns(true);
        camera.SetupGet(c => c.MaxX).Returns(6248);
        camera.SetupGet(c => c.MaxY).Returns(4176);
        camera.SetupGet(c => c.PixelSizeX).Returns(3.76);
        camera.SetupGet(c => c.PixelSizeY).Returns(3.76);
        _mount = new Mock<ITelescope>();
        _mount.SetupGet(m => m.IsConnected).Returns(true);
        Set("Camera", camera.Object);
        Set("Telescope", _mount.Object);
        _solver = new PlateSolveService(config, NullLogger<PlateSolveService>.Instance);
        _field = new CometFieldService(_comets, _equipment, _profiles, _solver);
    }

    [TearDown]
    public void TearDown() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private void Set(string property, object? value) => typeof(EquipmentManager).GetProperty(property)!.SetValue(_equipment, value);

    // The mount points so that the comet is this far north of the center.
    private void Point(double cometNorthDeg) {
        _mount.SetupGet(m => m.RightAscension).Returns(_at.RaHours);
        _mount.SetupGet(m => m.Declination).Returns(_at.DecDeg - cometNorthDeg);
    }

    private PlateSolveResult Solved(double rotationDeg) => new() {
        Success = true, RaHours = _at.RaHours, DecDeg = _at.DecDeg, ScaleArcsecPerPixel = 206.265 * 3.76 / 411, RotationDeg = rotationDeg };

    private string[]? Found() => _field.InFrame(Now)?.Select(c => c.Name).ToArray();

    private static readonly string[] TheComet = ["C/2026 X2 (Liao-Gao)"];

    [Test]
    public void WithoutASolve_ItGoesAsFarAsTheCorners() {
        Point(1.8);
        Assert.That(Found(), Is.EqualTo(TheComet));
        Point(2.1);
        Assert.That(Found(), Is.Empty);
    }

    [Test]
    public void AfterASolve_ItIsTheExactFrame() {
        _solver.RecordSolve(Solved(0), CaptureWcsContext.FullFrame(_equipment, _profiles));
        Point(1.0);
        Assert.That(Found(), Is.EqualTo(TheComet));
        Point(1.2);
        Assert.That(Found(), Is.Empty, "past the long edge, nearer than a corner");
        // With the camera turned, the same place is inside.
        _solver.RecordSolve(Solved(90), CaptureWcsContext.FullFrame(_equipment, _profiles));
        Assert.That(Found(), Is.EqualTo(TheComet));
    }

    [Test]
    public void WhereItPoints_MayNotBeKnown() {
        Point(0);
        _mount.SetupGet(m => m.IsSlewing).Returns(true);
        Assert.That(Found(), Is.Null, "slewing");
        Set("Telescope", null);
        Assert.That(Found(), Is.Null, "no mount and no solve");
        _solver.RecordSolve(Solved(0), captureContext: null);
        Assert.That(Found(), Is.EqualTo(TheComet), "the last solve stands in for the mount");
    }
}
