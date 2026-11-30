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

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using NINA.Polaris.Services;
using NINA.Polaris.Services.PlateSolving;

namespace NINA.Polaris.Test;

/// <summary>
/// Discussion #91: a saved frame whose header position was about 39° off
/// (the mount wasn't synced when it was captured). ASTAP had to spiral out
/// that far with a 1.85° field, the 120 s limit cut the whole-sky pass, the
/// blind retry started the same search again, and the page gave up at 180 s.
/// </summary>
[TestFixture]
public class AstapWholeSkyTimeoutTests {
    private string _dir = null!;

    [SetUp]
    public void SetUp() {
        _dir = Path.Combine(Path.GetTempPath(), "astap-wholesky-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown() {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    /// <summary>A fake ASTAP that logs its arguments, then either fails at once
    /// or runs for about three seconds.</summary>
    private (string path, string calls) FakeAstap(bool slow) {
        var calls = Path.Combine(_dir, "calls");
        File.WriteAllText(calls, "");
        string path;
        if (OperatingSystem.IsWindows()) {
            path = Path.Combine(_dir, "fake-astap.cmd");
            File.WriteAllText(path, "@echo %* >> \"" + calls + "\"\r\n"
                + (slow ? "@ping -n 4 127.0.0.1 >nul\r\n" : "") + "@exit /b 1\r\n");
        } else {
            path = Path.Combine(_dir, "fake-astap");
            File.WriteAllText(path, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> '" + calls + "'\n"
                + (slow ? "sleep 3\n" : "") + "exit 1\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return (path, calls);
    }

    private string Fits() {
        var fits = Path.Combine(_dir, "frame.fits");
        File.WriteAllText(fits, "invalid FITS exercises the normal solve path");
        return fits;
    }

    [Test]
    public void OnlyAWholeSkyRunGetsTheLongerLimit() {
        var solver = new AstapSolver(Config(new()), NullLogger<AstapSolver>.Instance);
        var hinted = new PlateSolveOptions { HintRa = 4.2, HintDec = -6.8, SearchRadiusDeg = 30, WholeSkyTimeoutSeconds = 300 };
        var wide = new PlateSolveOptions { HintRa = 4.2, HintDec = -6.8, SearchRadiusDeg = 180, WholeSkyTimeoutSeconds = 300 };
        var noPosition = new PlateSolveOptions { FovDeg = 1.85, WholeSkyTimeoutSeconds = 300 };
        var unset = new PlateSolveOptions { FovDeg = 1.85 };
        Assert.Multiple(() => {
            Assert.That(solver.RunTimeout(hinted).TotalSeconds, Is.EqualTo(120), "a hinted search keeps the normal limit");
            Assert.That(solver.RunTimeout(wide).TotalSeconds, Is.EqualTo(300), "a radius of 180° is the whole sky");
            Assert.That(solver.RunTimeout(noPosition).TotalSeconds, Is.EqualTo(300), "without a position ASTAP searches the whole sky");
            Assert.That(solver.RunTimeout(unset).TotalSeconds, Is.EqualTo(120), "callers that don't set it keep the old limit");
        });
    }

    /// <summary>If the whole-sky pass runs out of time, the blind pass would
    /// search the same sky again, so the ladder stops there.</summary>
    [Test]
    public async Task AWholeSkyPassThatTimesOut_IsNotRepeatedBlind() {
        var (path, calls) = FakeAstap(slow: true);
        var solver = new AstapSolver(Config(new() {
            ["PlateSolve:AstapPath"] = path,
            ["PlateSolve:TimeoutSeconds"] = "1"
        }), NullLogger<AstapSolver>.Instance);
        var options = new PlateSolveOptions { HintRa = 4.2, HintDec = -6.8, SearchRadiusDeg = 180, FovDeg = 1.85 };

        var result = await solver.SolveAsync(Fits(), options);

        Assert.That(result.Success, Is.False);
        Assert.That(result.TimedOut, Is.True);
        Assert.That(result.Error, Does.Contain("whole sky"));
        Assert.That(File.ReadAllLines(calls), Has.Length.EqualTo(1), "only the first pass ran");
    }

    /// <summary>A narrow hinted pass that times out still gets the blind pass:
    /// the blind pass searches sky that the hinted one never reached.</summary>
    [Test]
    public async Task ANarrowPassThatTimesOut_StillTriesBlind() {
        var (path, calls) = FakeAstap(slow: true);
        var solver = new AstapSolver(Config(new() {
            ["PlateSolve:AstapPath"] = path,
            ["PlateSolve:TimeoutSeconds"] = "1"
        }), NullLogger<AstapSolver>.Instance);
        var options = new PlateSolveOptions { HintRa = 4.2, HintDec = -6.8, SearchRadiusDeg = 30, FovDeg = 1.85 };

        await solver.SolveAsync(Fits(), options);

        var lines = File.ReadAllLines(calls);
        Assert.That(lines.Length, Is.GreaterThanOrEqualTo(2));
        Assert.That(lines[1], Does.Not.Contain("-ra"), "the second pass is the blind one");
    }

    /// <summary>A blind solve goes to Asterion first when it is installed, and
    /// ASTAP then runs without a position.</summary>
    [Test]
    public async Task ABlindSolve_TriesAsterionFirst() {
        var (path, calls) = FakeAstap(slow: false);
        var cfg = Config(new() {
            ["PlateSolve:AstapPath"] = path,
            ["PlateSolve:UseBlindFallback"] = "false",
            ["Profiles:Directory"] = _dir
        });
        var install = new AsterionInstallService(
            new ProfileService(cfg, NullLogger<ProfileService>.Instance), NullLogger<AsterionInstallService>.Instance);
        Directory.CreateDirectory(install.BinDir);
        File.WriteAllText(install.ExecutablePath, "");
        Directory.CreateDirectory(install.CatalogDir);
        File.WriteAllText(Path.Combine(install.CatalogDir, "tycho2.astx"), "");
        var asterion = new AsterionSolver(cfg, NullLogger<AstapSolver>.Instance, install);
        Assert.That(asterion.IsAvailable, Is.True);

        var service = new PlateSolveService(cfg, NullLogger<PlateSolveService>.Instance,
            new AstapSolver(cfg, NullLogger<AstapSolver>.Instance),
            new PlateSolve3Solver(cfg, NullLogger<PlateSolve3Solver>.Instance),
            new AstrometryNetOnlineSolver(cfg, NullLogger<AstrometryNetOnlineSolver>.Instance),
            new AstrometryNetLocalSolver(cfg, NullLogger<AstrometryNetLocalSolver>.Instance),
            asterion);

        var log = new List<string>();
        var options = new PlateSolveOptions { Blind = true, SearchRadiusDeg = 180, FovDeg = 1.85 };
        await service.SolveAsync(Fits(), options, onLog: log.Add);

        var headers = log.Where(l => l.StartsWith("==")).ToList();
        Assert.That(headers.First(), Does.Contain(asterion.DisplayName), "Asterion goes first");
        Assert.That(headers, Has.Some.Contains("fallback: ASTAP"));
        Assert.That(File.ReadAllLines(calls).First(), Does.Not.Contain("-ra"), "ASTAP doesn't get a position");
    }
}
