using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Sky;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>The Barnard, van den Bergh, Cederblad, RCW, Gum, cometary globule,
/// planetary nebula and open cluster catalogues that
/// <c>scripts/build-extra-catalogs.py</c> adds, and the spellings a search
/// accepts for them. "CG 4" (God's Hand) found nothing, "Sh2-188" with a dash
/// found nothing, and "Abell 39" landed on the galaxy cluster Abell 396.</summary>
[TestFixture]
public class ExtraCatalogueSearchTests {

    [TestCase("Sh2-188", "Sh2 188")]
    [TestCase("Sh 2-188", "Sh2 188")]
    [TestCase("SH2 188", "Sh2 188")]
    [TestCase("Sharpless 188", "Sh2 188")]
    [TestCase("B33", "B 33")]
    [TestCase("Barnard 68", "B 68")]
    [TestCase("barnard 67a", "B 67a")]
    [TestCase("VdB 142", "vdB 142")]
    [TestCase("van den Bergh 142", "vdB 142")]
    [TestCase("Cederblad 55D", "Ced 55d")]
    [TestCase("Collinder 399", "Cr 399")]
    [TestCase("cr399", "Cr 399")]
    [TestCase("Melotte 20", "Mel 20")]
    [TestCase("Trumpler 37", "Tr 37")]
    [TestCase("rcw86", "RCW 86")]
    [TestCase("GUM 31", "Gum 31")]
    [TestCase("cg4", "CG 4")]
    [TestCase("ldn1622", "LDN 1622")]
    [TestCase("Abell39", "Abell 39")]
    [TestCase("vdBergh 92", "vdBergh 92")]
    [TestCase("M 2-9", "M 2-9")]
    public void CanonicalDesignation(string typed, string expected) {
        Assert.That(DesignationQuery.Canonical(typed), Is.EqualTo(expected));
    }

    private DsoCatalog _catalog = null!;

    [OneTimeSetUp]
    public void SetUp() {
        _catalog = new DsoCatalog(new TestEnv(), NullLogger<DsoCatalog>.Instance);
        if (!_catalog.IsAvailable) Assert.Ignore("dso.db not present");
    }

    [TestCase("CG 4", "CG 4")]
    [TestCase("cg4", "CG 4")]
    [TestCase("Sh2-188", "Sh2 188")]
    [TestCase("B33", "B 33")]
    [TestCase("Barnard 92", "B 92")]
    [TestCase("Barnard 68", "Barnard 68")]
    [TestCase("vdB 142", "vdB 142")]
    [TestCase("Collinder 399", "Cl 399")]
    [TestCase("Melotte 20", "Mel 20")]
    [TestCase("Trumpler 37", "Tr 37")]
    [TestCase("Berkeley 59", "Berkeley 59")]
    [TestCase("PuWe 1", "PuWe 1")]
    [TestCase("Abell 39", "Abell 39")]
    public async Task TheDesignationIsTheFirstResult(string query, string expected) {
        var hits = await _catalog.SearchAsync(query);
        Assert.That(hits, Is.Not.Empty);
        Assert.That(hits[0].Name, Is.EqualTo(expected));
    }

    [Test]
    public async Task GodsHandIsCg4InPuppis() {
        var hit = (await _catalog.SearchAsync("God's Hand")).FirstOrDefault();
        Assert.That(hit, Is.Not.Null);
        Assert.That(hit!.Name, Is.EqualTo("CG 4"));
        Assert.That(hit.Constellation, Is.EqualTo("Pup"));
        Assert.That(hit.RaHours, Is.EqualTo(7.569).Within(0.01));
        Assert.That(hit.DecDeg, Is.EqualTo(-46.905).Within(0.02));
    }

    [Test]
    public async Task HandOfGodFindsBothObjects() {
        var names = (await _catalog.SearchAsync("Hand of God")).Select(h => h.Name).ToList();
        Assert.That(names, Does.Contain("CG 4"));
        Assert.That(names, Does.Contain("PSR B1509-58"));
    }

    /// <summary>A designation another catalogue already names goes on that
    /// row as an alias, instead of a second object at the same place.</summary>
    [TestCase("Ced 214", "Sh2 171")]
    [TestCase("RCW 62", "IC 2944")]
    [TestCase("vdB 139", "NGC 7023")]
    [TestCase("Abell 50", "NGC 6742")]
    [TestCase("Melotte 25", "C41")]
    public async Task CrossIdentifiedDesignationsAreAliases(string query, string row) {
        var hits = await _catalog.SearchAsync(query);
        Assert.That(hits.Select(h => h.Name), Does.Contain(row));
        Assert.That(hits.Select(h => h.Name), Does.Not.Contain(DesignationQuery.Canonical(query)));
    }

    [TestCase("Boogeyman", "LDN 1622")]
    [TestCase("Silver Dollar", "NGC 253")]
    [TestCase("Lower's Nebula", "Sh2 261")]
    [TestCase("Thackeray", "IC 2944")]
    public async Task Nicknames(string query, string row) {
        var hits = await _catalog.SearchAsync(query);
        Assert.That(hits.Select(h => h.Name), Does.Contain(row));
    }

    [Test]
    public void TonightsBestKeepsNamelessSurveyRowsOut() {
        foreach (var c in new[] { "B", "vdB", "Ced", "RCW", "Gum", "CG", "PN", "OCl" })
            Assert.That(TonightsBestService.NamelessSurvey, Does.Contain(c));
    }

    /// <summary>V343 Pup came back from Sesame typed "Y*O".</summary>
    [TestCase("Y*O", "Young Star")]
    [TestCase("RR*", "Variable Star")]
    [TestCase("**", "Double Star")]
    [TestCase("*", "Star")]
    [TestCase("HB*", "Star")]
    [TestCase("CGb", "Dark Nebula")]
    [TestCase("HII", "HII Region")]
    public void SesameTypesAreReadable(string otype, string expected) {
        Assert.That(SesameResolver.TypeOf(otype), Is.EqualTo(expected));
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
