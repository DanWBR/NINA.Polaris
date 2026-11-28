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

using NINA.Polaris.Endpoints;
using NUnit.Framework;

namespace NINA.Polaris.Test.Studio;

/// <summary>
/// Where the processing wizard's export lands: the stack's edited/ folder,
/// next to the editor's exports, without overwriting an earlier export.
/// </summary>
[TestFixture]
public class ProcessedExportPathTests {
    private string _dir = null!;

    [SetUp]
    public void SetUp() {
        _dir = Path.Combine(Path.GetTempPath(), "polaris-pwiz-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown() {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public void FirstExport_GoesToTheEditedFolder() {
        var src = Path.Combine(_dir, "M42_master.fits");
        Assert.That(StudioEndpoints.ProcessedExportPath(src, "tif"),
            Is.EqualTo(Path.Combine(_dir, "edited", "M42_master_processed.tif")));
    }

    [Test]
    public void TakenName_GetsTheNextNumber() {
        var src = Path.Combine(_dir, "M42_master.fits");
        Directory.CreateDirectory(Path.Combine(_dir, "edited"));
        File.WriteAllText(Path.Combine(_dir, "edited", "M42_master_processed.jpg"), "");
        File.WriteAllText(Path.Combine(_dir, "edited", "M42_master_processed_2.jpg"), "");
        Assert.That(StudioEndpoints.ProcessedExportPath(src, "jpg"),
            Is.EqualTo(Path.Combine(_dir, "edited", "M42_master_processed_3.jpg")));
    }
}
