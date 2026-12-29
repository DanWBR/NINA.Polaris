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

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.INDI.Client;
using NINA.INDI.Protocol;
using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>The INDI drivers of each rig, against a stand-in that answers the
/// way indi-web 1.1.0 does, including what it throws away.</summary>
[TestFixture]
public class RigIndiDriversTests {

    private sealed class Profile {
        public List<string> Labels = [];
        public string? Remote, Scripts;
        public int Port = 7624, Autostart, Autoconnect;
    }

    /// <summary>indi-web 1.1.0 as its source has it: a profile update resets
    /// what the body leaves out, a driver list replaces the remote drivers too,
    /// and a driver command without a server never returns.</summary>
    private sealed class IndiWeb : IDisposable {
        public readonly Dictionary<string, Profile> Profiles = [];
        public readonly List<string> Installed = ["ZWO CCD", "ZWO EAF", "EQMod Mount", "LX200 OnStep"];
        public readonly List<string> Running = [];
        public readonly List<string> Calls = [];
        public string Active = "";
        public bool Up;
        public readonly int Port;
        private readonly HttpListener _http = new();

        public IndiWeb() {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start(); Port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            _http.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _http.Start();
            _ = Task.Run(async () => {
                while (_http.IsListening) {
                    HttpListenerContext c;
                    try { c = await _http.GetContextAsync(); } catch { return; }
                    var body = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
                    var (code, json) = Answer(c.Request.HttpMethod, c.Request.Url!.Segments.Skip(2)
                        .Select(s => Uri.UnescapeDataString(s.TrimEnd('/'))).ToArray(), body);
                    c.Response.StatusCode = code;
                    c.Response.ContentType = "application/json";
                    await c.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json));
                    c.Response.Close();
                }
            });
        }

        private static string Json(object o) => JsonSerializer.Serialize(o);
        private static object Driver(string label) => new { name = label, label, binary = "indi_" + label.Split(' ')[0].ToLower(), family = "CCDs" };

        private (int, string) Answer(string verb, string[] p, string body) {
            if (verb != "GET") Calls.Add(verb + " " + string.Join("/", p));
            switch (verb, p) {
                case ("GET", ["profiles"]):
                    return (200, Json(Profiles.Select((k, i) => new { id = i, name = k.Key, port = k.Value.Port,
                        autostart = k.Value.Autostart, autoconnect = k.Value.Autoconnect, scripts = k.Value.Scripts })));
                case ("GET", ["profiles", var n, "labels"]):
                    return (200, Json(Profiles.TryGetValue(n, out var l) ? l.Labels.Select(x => new { label = x }) : []));
                case ("GET", ["profiles", var n, "remote"]):
                    return (200, Profiles.TryGetValue(n, out var r) && r.Remote != null ? Json(new { drivers = r.Remote }) : "{}");
                case ("POST", ["profiles", var n]):
                    Profiles.TryAdd(n, new Profile()); return (200, "{}");
                case ("POST", ["profiles", var n, "drivers"]): {
                    var items = JsonNode.Parse(body)!.AsArray();
                    Profiles[n].Labels = items.Where(i => i!["label"] != null).Select(i => (string)i!["label"]!).ToList();
                    Profiles[n].Remote = (string?)items.FirstOrDefault(i => i!["remote"] != null)?["remote"];
                    return (200, "{}");
                }
                case ("PUT", ["profiles", var n]): {
                    var b = JsonNode.Parse(body)!;
                    var pr = Profiles[n];
                    pr.Port = (int?)b["port"] ?? 7624;
                    pr.Scripts = (string?)b["scripts"] ?? "";
                    pr.Autoconnect = (int?)b["autoconnect"] ?? 0;
                    if (((int?)b["autostart"] ?? 0) == 1) foreach (var o in Profiles.Values) o.Autostart = 0;
                    pr.Autostart = (int?)b["autostart"] ?? 0;
                    return (200, "{}");
                }
                case ("GET", ["server", "status"]):
                    return (200, Json(new[] { new { status = Up ? "True" : "False", active_profile = Active } }));
                case ("GET", ["server", "drivers"]): return (200, Json(Up ? Running.Select(Driver) : []));
                case ("POST", ["server", "stop"]): Up = false; Active = ""; Running.Clear(); return (200, "{}");
                case ("POST", ["server", "start", var n]):
                    Active = n; Up = true; Running.Clear();
                    Running.AddRange(Profiles[n].Labels.Where(Installed.Contains));
                    return (200, "{}");
                case ("GET", ["drivers"]): return (200, Json(Installed.Select(Driver)));
                case ("POST", ["drivers", var what, var label]):
                    if (!Up) throw new InvalidOperationException("indi-web would hang here");
                    if (what is "stop" or "restart" && !Running.Remove(label)) return (500, "{}");
                    if (what is "start" or "restart") Running.Add(label);
                    return (200, "{}");
            }
            return (404, "{}");
        }

        public void Dispose() => _http.Close();
    }

    private sealed class Manager(IConfiguration cfg) : IndiWebManagerService(cfg, NullLogger<IndiWebManagerService>.Instance) {
        public override bool IsSupportedOs => true;
    }

    private IndiWeb _web = null!;
    private string _dir = null!;
    private ProfileService _profiles = null!;
    private Manager _host = null!;
    private IndiClient _indi = null!;
    private RigIndiDriversService _svc = null!;
    private readonly List<string> _busy = [];

    [SetUp]
    public void SetUp() {
        _web = new IndiWeb();
        _dir = Path.Combine(Path.GetTempPath(), "polaris-rigdrv-" + Guid.NewGuid().ToString("N"));
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Profiles:Directory"] = _dir, ["IndiWeb:Port"] = _web.Port.ToString(),
        }).Build();
        _profiles = new ProfileService(cfg, NullLogger<ProfileService>.Instance);
        _host = new Manager(cfg) {
            Installed = true, PortReleaseDelay = TimeSpan.Zero, StartPollDelay = TimeSpan.FromMilliseconds(10),
        };
        _indi = new IndiClient("localhost", 1) { ConnectTimeout = TimeSpan.FromMilliseconds(50) };
        _busy.Clear();
        _svc = new RigIndiDriversService(_profiles, _host, _indi, new NotificationService(),
            NullLogger<RigIndiDriversService>.Instance, () => _busy);
        _profiles.UpdateEquipmentProfile(_profiles.ActiveEquipmentProfile.Id, r => r.Name = "SQA85");
    }

    [TearDown]
    public void TearDown() {
        _web.Dispose();
        _host.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private EquipmentProfile Rig => _profiles.ActiveEquipmentProfile;

    private async Task Ok(Task<RigIndiResult> t) {
        var r = await t;
        Assert.That(r.Ok, Is.True, r.Error ?? string.Join(", ", r.Busy ?? []));
    }

    [Test]
    public async Task TheFirstDriverMakesAProfileNamedAfterTheRigAndTheServerStartsOnRequest() {
        await Ok(_svc.AddAsync("ZWO CCD"));
        Assert.That(Rig.IndiProfile, Is.EqualTo("SQA85"));
        Assert.That(_web.Up, Is.False, "adding a driver to a rig that is down doesn't start anything");
        await Ok(_svc.StartRigAsync());
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO CCD" }));
        Assert.That((_web.Profiles["SQA85"].Autostart, _web.Profiles["SQA85"].Autoconnect), Is.EqualTo((1, 1)));
        var s = await _svc.GetStatusAsync();
        Assert.That((s.RigRunning, s.Configured, s.Drivers.Single().State), Is.EqualTo((true, true, "running")));
    }

    [Test]
    public async Task AddingAndRemovingOneDriverLeavesTheOthersRunning() {
        await Ok(_svc.AddAsync("ZWO CCD"));
        await Ok(_svc.StartRigAsync());
        _web.Calls.Clear();
        await Ok(_svc.AddAsync("ZWO EAF"));
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO CCD", "ZWO EAF" }));
        await Ok(_svc.RemoveAsync("ZWO CCD", force: false));
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO EAF" }));
        Assert.That(_web.Profiles["SQA85"].Labels, Is.EqualTo(new[] { "ZWO EAF" }));
        Assert.That(Rig.IndiDrivers, Is.EqualTo(new[] { "ZWO EAF" }));
        Assert.That(_web.Calls, Has.None.Contains("server/"));
    }

    [Test]
    public async Task WithOneDriverStoppedByHandTheServerIsStillTheRigs() {
        await Ok(_svc.AddAsync("ZWO CCD"));
        await Ok(_svc.AddAsync("ZWO EAF"));
        await Ok(_svc.StartRigAsync());
        await Ok(_svc.DriverActionAsync("ZWO EAF", "stop", false));
        var s = await _svc.GetStatusAsync();
        Assert.That((s.RigRunning, s.Partial), Is.EqualTo((false, true)));
        await Ok(_svc.AddAsync("EQMod Mount"));
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO CCD", "EQMod Mount" }));
        Assert.That(RigIndiDriversService.IsServing(Rig, ["ZWO CCD"], "outro", [new("LX200 OnStep", null, null)]), Is.False);
    }

    [Test]
    public async Task EditingAProfileKeepsItsRemoteDriversItsScriptsAndItsPort() {
        _web.Profiles["Minha"] = new Profile { Labels = ["ZWO CCD"], Remote = "indi_eqmod@10.0.0.9", Scripts = "[{\"Driver\":\"ZWO CCD\"}]", Port = 7625 };
        await Ok(_svc.AdoptAsync("Minha"));
        await Ok(_svc.AddAsync("ZWO EAF"));
        await _host.CreateProfileAsync("Minha", ["ZWO CCD", "EQMod Mount"]);
        var p = _web.Profiles["Minha"];
        Assert.That(p.Labels, Is.EqualTo(new[] { "ZWO CCD", "EQMod Mount" }));
        Assert.That(p.Remote, Is.EqualTo("indi_eqmod@10.0.0.9"));
        Assert.That(p.Scripts, Does.Contain("ZWO CCD"));
        Assert.That((p.Port, p.Autostart), Is.EqualTo((7625, 1)));
    }

    [Test]
    public async Task AProfileEditedInTheIndiWebPanelWinsOverTheRigsCopy() {
        await Ok(_svc.AddAsync("ZWO CCD"));
        _web.Profiles["SQA85"].Labels = ["ZWO CCD", "EQMod Mount"];
        var s = await _svc.GetStatusAsync();
        Assert.That(s.Drivers.Select(d => d.Label), Is.EqualTo(new[] { "ZWO CCD", "EQMod Mount" }));
        Assert.That(Rig.IndiDrivers, Has.Count.EqualTo(2));
        _web.Profiles["SQA85"].Labels = [];
        await _svc.GetStatusAsync();
        Assert.That(Rig.IndiDrivers, Has.Count.EqualTo(2), "an empty answer never wipes the rig");
    }

    [Test]
    public async Task AProfileThatExistsWithTheRigsNameIsNotOverwritten() {
        _web.Profiles["SQA85"] = new Profile { Labels = ["EQMod Mount"] };
        await Ok(_svc.AddAsync("ZWO CCD"));
        Assert.That(Rig.IndiProfile, Is.EqualTo("SQA85 2"));
        Assert.That(_web.Profiles["SQA85"].Labels, Is.EqualTo(new[] { "EQMod Mount" }));
    }

    // Rig A up with its camera, rig B wanting the mount.
    private async Task<(string A, string B)> TwoRigsAsync() {
        await Ok(_svc.AddAsync("ZWO CCD"));
        await Ok(_svc.StartRigAsync());
        var a = Rig.Id;
        var b = _profiles.CloneActiveRigAs("SV503/teste");
        Assert.That(b.IndiProfile, Is.Null, "a clone makes its own profile");
        Assert.That(b.IndiDrivers, Is.EqualTo(new[] { "ZWO CCD" }));
        b.IndiDrivers!.Add("EQMod Mount");
        return (a, b.Id);
    }

    private async Task SwitchAsync(string id) {
        _profiles.ActivateEquipmentProfile(id);
        _svc.FollowActiveRig();
        for (int i = 0; i < 200 && !(await _svc.GetStatusAsync()).RigRunning; i++) await Task.Delay(20);
    }

    [Test]
    public async Task SwitchingTheRigSwitchesTheDriversAndTheOneThatStartsAtBoot() {
        var (a, b) = await TwoRigsAsync();
        await SwitchAsync(b);
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO CCD", "EQMod Mount" }));
        Assert.That(Rig.IndiProfile, Is.EqualTo("SV503-teste"));
        Assert.That((_web.Profiles["SV503-teste"].Autostart, _web.Profiles["SQA85"].Autostart), Is.EqualTo((1, 0)));
        await SwitchAsync(a);
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO CCD" }));
        Assert.That((_web.Profiles["SV503-teste"].Autostart, _web.Profiles["SQA85"].Autostart), Is.EqualTo((0, 1)));
    }

    [Test]
    public async Task ASwitchThatChangesTheDriversWaitsForTheSession() {
        var (a, b) = await TwoRigsAsync();
        _busy.Add("live stacking");
        Assert.That(await _svc.SwitchBlockedByAsync(b), Is.EqualTo(new[] { "live stacking" }));
        Assert.That(await _svc.SwitchBlockedByAsync(a), Is.Null, "already the active rig");
        _profiles.UpdateEquipmentProfile(b, r => r.IndiDrivers = ["ZWO CCD"]);
        Assert.That(await _svc.SwitchBlockedByAsync(b), Is.Null, "the same drivers stay up");
        _profiles.UpdateEquipmentProfile(b, r => r.IndiDrivers = null);
        Assert.That(await _svc.SwitchBlockedByAsync(b), Is.Null, "a rig without a list doesn't touch them");
        Assert.That((await _svc.StartRigAsync()).Busy, Is.EqualTo(new[] { "live stacking" }));
        Assert.That((await _svc.StopAllAsync()).Ok, Is.False);
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO CCD" }));
    }

    [Test]
    public async Task ARunningDriverIsOnlyCutFromASessionOnPurpose() {
        await Ok(_svc.AddAsync("ZWO CCD"));
        await Ok(_svc.StartRigAsync());
        _busy.Add("guiding");
        foreach (var t in new[] { _svc.DriverActionAsync("ZWO CCD", "stop", false), _svc.DriverActionAsync("ZWO CCD", "restart", false),
                                  _svc.RemoveAsync("ZWO CCD", false) })
            Assert.That((await t).Busy, Is.EqualTo(new[] { "guiding" }));
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO CCD" }));
        await Ok(_svc.AddAsync("ZWO EAF"));   // adding one doesn't disturb the others
        await Ok(_svc.DriverActionAsync("ZWO CCD", "stop", true));
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO EAF" }));
        await Ok(_svc.DriverActionAsync("ZWO CCD", "stop", true));
        await Ok(_svc.DriverActionAsync("ZWO CCD", "restart", false));
        Assert.That(_web.Running, Is.EqualTo(new[] { "ZWO EAF", "ZWO CCD" }));
    }

    [Test]
    public async Task WithoutAServerADriverCommandIsRefusedInsteadOfHangingIndiWeb() {
        await Ok(_svc.AddAsync("ZWO CCD"));
        var r = await _svc.DriverActionAsync("ZWO CCD", "start", false);
        Assert.That((r.Ok, r.Error), Is.EqualTo((false, "the INDI server is not running")));
        Assert.That(_web.Calls, Has.None.StartsWith("POST drivers/"));
    }

    [Test]
    public async Task AProfileUsedByAnotherRigIsCopiedAndTheAssistantLeavesTheOtherRigItsList() {
        var (a, b) = await TwoRigsAsync();
        _profiles.ActivateEquipmentProfile(b);
        await Ok(_svc.AdoptAsync("SQA85"));
        Assert.That(Rig.IndiProfile, Is.EqualTo("SV503-teste"));
        _svc.LinkActiveRig("SQA85", ["EQMod Mount"]);
        Assert.That(Rig.IndiProfile, Is.EqualTo("SQA85"));
        var other = _profiles.ListEquipmentProfiles().Single(r => r.Id == a);
        Assert.That(other.IndiProfile, Is.Null);
        Assert.That(other.IndiDrivers, Is.EqualTo(new[] { "ZWO CCD" }));
    }

    [Test]
    public async Task ADriverThatIsNotInstalledShowsAsMissingAndDoesNotHoldTheRigBack() {
        _web.Profiles["SQA85"] = new Profile { Labels = ["ZWO CCD", "SVBONY CCD"] };
        await Ok(_svc.AdoptAsync("SQA85"));
        await Ok(_svc.StartRigAsync());
        var s = await _svc.GetStatusAsync();
        Assert.That(s.Drivers.Select(d => d.State), Is.EqualTo(new[] { "running", "missing" }));
        Assert.That(s.RigRunning, Is.True);
        Assert.That((await _svc.AddAsync("QHY CCD")).Ok, Is.False);
    }

    [TestCase("localhost", true)]
    [TestCase("127.0.0.1", true)]
    [TestCase("::1", true)]
    [TestCase("203.0.113.7", false)]
    [TestCase("rig-do-jardim.local", false)]
    public void KnowsWhetherTheServerIsOnThisMachine(string host, bool here) =>
        Assert.That(RigIndiDriversService.IsThisHost(host), Is.EqualTo(here));

    [Test]
    public void RemoteDriversDoNotCountWhenComparingWithTheRig() {
        IndiRunningDriver cam = new("ZWO CCD", "indi_asi_ccd", null, "CCDs"), far = new("eq@10.0.0.9", "eq@10.0.0.9", null, "Remote");
        Assert.That(RigIndiDriversService.IsRunning(["ZWO CCD"], [cam, far], ["ZWO CCD"]), Is.True);
        Assert.That(RigIndiDriversService.IsRunning(["ZWO CCD", "ZWO EAF"], [cam], ["ZWO CCD", "ZWO EAF"]), Is.False);
        Assert.That(RigIndiDriversService.IsRunning([], [cam], ["ZWO CCD"]), Is.False);
    }
}
