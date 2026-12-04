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
using System.Threading.Tasks;
using NINA.Ascom.Com;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>Site location and time on an ASCOM COM mount, against the ASCOM
/// Platform's telescope simulator. Skipped when the simulator isn't
/// registered (CI, Linux).</summary>
[TestFixture]
[Platform("Win")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class AscomComTelescopeSiteTests {
    private const string SimProgId = "ASCOM.Simulator.Telescope";

    [Test]
    public async Task SetSiteLocation_And_Time_ReachTheDriver() {
        if (Type.GetTypeFromProgID(SimProgId) == null)
            Assert.Ignore("The ASCOM telescope simulator isn't registered on this machine.");

        using var scope = new AscomComTelescope(SimProgId);
        await scope.ConnectAsync();
        Assert.That(scope.Capabilities.SupportsSetSiteLocation, Is.True);
        Assert.That(scope.Capabilities.SupportsSetSiteTime, Is.True);

        await scope.SetSiteLocationAsync(-35.3589, 149.0821, 620);
        var utc = new DateTime(2026, 12, 4, 21, 30, 0, DateTimeKind.Utc);
        await scope.SetSiteTimeAsync(utc, 11);

        var site = scope.SiteReport;
        Assert.That(site, Is.Not.Null);
        Assert.Multiple(() => {
            Assert.That(site!.Latitude, Is.EqualTo(-35.3589).Within(1e-4));
            Assert.That(site.Longitude, Is.EqualTo(149.0821).Within(1e-4));
            Assert.That(site.Elevation, Is.EqualTo(620).Within(1e-6));
            Assert.That(site.Utc!.Value, Is.EqualTo(utc).Within(TimeSpan.FromSeconds(5)));
        });
    }
}
