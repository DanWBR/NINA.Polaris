using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.Polaris.Services.Sky;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>A search for "pgc 21338" found nothing, and so did "PGC 2557",
/// which is M31: the catalogue did not carry the galaxy catalogues' numbers,
/// and "M 31" with a space matched "Gum 31" instead of M31.</summary>
[TestFixture]
public class GalaxyDesignationSearchTests {

    [TestCase("M 31", "M31")]
    [TestCase("m031", "M31")]
    [TestCase("C 7", "C7")]
    [TestCase("ngc224", "NGC 224")]
    [TestCase("NGC  0224", "NGC 224")]
    [TestCase("ic 434", "IC 434")]
    [TestCase("pgc21338", "PGC 21338")]
    [TestCase("PGC 002557", "PGC 2557")]
    [TestCase("LEDA 2557", "PGC 2557")]
    [TestCase("ugc 00454", "UGC 454")]
    [TestCase("UGCA 86", "UGCA 86")]
    [TestCase("MCG 7-2-16", "MCG +07-02-016")]
    [TestCase("mcg -01-01-001", "MCG -01-01-001")]
    [TestCase("ESO 56-115", "ESO 056-115")]
    [TestCase("  Andromeda   Galaxy ", "Andromeda Galaxy")]
    [TestCase("Sh2-155", "Sh2 155")]
    public void CanonicalDesignation(string typed, string expected) {
        Assert.That(DesignationQuery.Canonical(typed), Is.EqualTo(expected));
    }

    private DsoCatalog _catalog = null!;

    [OneTimeSetUp]
    public void SetUp() {
        _catalog = new DsoCatalog(new TestEnv(), NullLogger<DsoCatalog>.Instance);
        if (!_catalog.IsAvailable) Assert.Ignore("dso.db not present");
    }

    [TestCase("PGC 2557", "NGC 224")]
    [TestCase("pgc 002557", "NGC 224")]
    [TestCase("UGC 454", "NGC 224")]
    [TestCase("MCG +07-02-016", "NGC 224")]
    [TestCase("PGC 21396", "NGC 2403")]
    public async Task GalaxyNumbersFindTheNgcObject(string query, string expected) {
        var hits = await _catalog.SearchAsync(query);
        Assert.That(hits.Select(h => h.Name), Does.Contain(expected));
        Assert.That(hits[0].Aliases, Does.Contain(DesignationQuery.Canonical(query)),
            "the first result carries the number that was searched");
    }

    [Test]
    public async Task MessierWithASpaceFindsTheMessierObject() {
        var hits = await _catalog.SearchAsync("M 31");
        Assert.That(hits, Is.Not.Empty);
        Assert.That(hits[0].Name, Is.EqualTo("M31"));
    }

    [Test]
    public async Task GetByNameTakesTheWholeTokenOverAPrefix() {
        var hit = await _catalog.GetByNameAsync("PGC 2557");
        Assert.That(hit, Is.Not.Null);
        Assert.That(hit!.Aliases, Does.Contain("PGC 2557"));
    }

    private const string SesamePgc21338 = """
        # PGC 21338	#Q1696418
        #=Sca=Simbad (CfA, via client/server):    1   168ms
        %@ @2977891
        %C.0 AG?
        %J 113.77857917 -46.92597222 = 07 35 06.859  -46 55 33.50
        %J.E [~ ~ ] C 2006AJ....131.1163S
        %M.B 14.48 [~]  C 1989ESOLV.C......0L
        %M.R 13.35 [~]  C 1989ESOLV.C......0L
        %I.0 ESO 257-19
        %I ESO 257-19
        %I ESO-LV 257-0190
        %I LEDA 21338
        #B 50

        #====Done (2026-Dec-09,23:47:02z)====
        """;

    [Test]
    public void SesameAnswerParses() {
        var r = SesameResolver.Parse("PGC 21338", SesamePgc21338);
        Assert.That(r, Is.Not.Null);
        Assert.That(r!.Name, Is.EqualTo("PGC 21338"));
        Assert.That(r.MainId, Is.EqualTo("ESO 257-19"));
        Assert.That(r.RaHours, Is.EqualTo(113.77857917 / 15).Within(1e-9));
        Assert.That(r.DecDeg, Is.EqualTo(-46.92597222).Within(1e-9));
        Assert.That(r.Type, Is.EqualTo("Galaxy"));
        Assert.That(r.Magnitude, Is.EqualTo(14.48));
        Assert.That(r.Aliases[0], Is.EqualTo("ESO 257-19"));
        Assert.That(r.Aliases, Does.Contain("LEDA 21338"));
    }

    [Test]
    public void SesameNothingFoundIsNull() {
        const string body = "# PGC 999999999\t#Q1\n#! *** NNNothing found *** \n\n#====Done====\n";
        Assert.That(SesameResolver.Parse("PGC 999999999", body), Is.Null);
    }

    [Test]
    public void SesameCommonNameComesFromTheNameIdentifier() {
        const string body = "%C.0 G\n%J 10.68470833 +41.26875000 = 00:42:44.33 +41:16:07.5\n"
                          + "%M.V 3.44 [~] D\n%I.0 M  31\n%I NAME Andromeda Galaxy\n%I NGC 224\n";
        var r = SesameResolver.Parse("M31", body);
        Assert.That(r!.CommonName, Is.EqualTo("Andromeda Galaxy"));
        Assert.That(r.MainId, Is.EqualTo("M 31"));
        Assert.That(r.Magnitude, Is.EqualTo(3.44));
        Assert.That(r.Aliases, Does.Not.Contain("NAME Andromeda Galaxy"));
    }

    private static string RepoRoot([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private class TestEnv : IWebHostEnvironment {
        public string WebRootPath { get; set; } = Path.Combine(RepoRoot(), "src", "NINA.Polaris", "wwwroot");
        public IFileProvider WebRootFileProvider { get; set; } = null!;
        public string ApplicationName { get; set; } = "tests";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
        public string ContentRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Test";
    }
}
