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
using System.Net.NetworkInformation;
using NINA.INDI.Client;
using NINA.INDI.Protocol;

namespace NINA.Polaris.Services;

/// <summary>Outcome of a change to the drivers. <paramref name="Busy"/> names
/// what is running when that is the reason it was refused.</summary>
public sealed record RigIndiResult(bool Ok, string? Error = null, IReadOnlyList<string>? Busy = null) {
    public static readonly RigIndiResult Done = new(true);
}

/// <summary>
/// The INDI drivers of each rig: which ones it needs, whether they are running,
/// and the switch from one rig's set to another's.
///
/// <para>The rig keeps the list (<see cref="EquipmentProfile.IndiDrivers"/>)
/// and an indi-web profile carries it on this host, so that indi-web can start
/// it by itself at boot. When both exist the profile wins, because the operator
/// may have edited it in indi-web's own panel; the copy in the rig is what a
/// cloned rig, or one imported on another host, makes its profile from.</para>
///
/// <para>Adding or removing one driver never restarts the server. Changing the
/// whole set does, which drops every device, so that is refused while Polaris
/// is capturing or guiding.</para>
/// </summary>
public sealed class RigIndiDriversService {
    private readonly ProfileService _profiles;
    private readonly IIndiDriverHost _host;
    private readonly IndiClient _indi;
    private readonly NotificationService _notify;
    private readonly ILogger<RigIndiDriversService> _logger;
    private readonly Func<IReadOnlyList<string>> _busy;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RigIndiDriversService(ProfileService profiles, IndiWebManagerService host, IndiClient indi,
            NotificationService notify, HostActivityService activity, ActiveGuiderProvider guiders,
            ILogger<RigIndiDriversService> logger)
        : this(profiles, host, indi, notify, logger, () => WhatIsRunning(activity, guiders.Active)) { }

    internal RigIndiDriversService(ProfileService profiles, IIndiDriverHost host, IndiClient indi,
            NotificationService notify, ILogger<RigIndiDriversService> logger, Func<IReadOnlyList<string>> busy) {
        _profiles = profiles;
        _host = host;
        _indi = indi;
        _notify = notify;
        _logger = logger;
        _busy = busy;
    }

    /// <summary>True while a rig's drivers are being brought up.</summary>
    public bool Switching { get; private set; }

    // The camera stream is left out: it costs a click to start again.
    private static List<string> WhatIsRunning(HostActivityService activity, IGuider? guider) {
        var on = activity.Current().Where(a => a != HostActivityService.CameraStream).ToList();
        if (guider is { IsConnected: true } && (guider.IsGuiding || guider.IsCalibrating)) on.Add("guiding");
        return on;
    }

    // ---- reading ----

    public sealed record DeviceState(string Name, bool Connected);
    /// <param name="State">running, stopped or missing (not installed here).</param>
    public sealed record DriverRow(string Label, string? Manufacturer, string? Family, string State,
                                   bool InRig, bool Remote, List<DeviceState> Devices);
    public sealed record ProfileRow(string Name, List<string> Drivers, bool Active);
    public sealed record Status(bool Supported, bool Installed, bool Running, string RigId, string RigName,
        bool Configured, string? Profile, string SuggestedProfile, bool ServerRunning, bool RigRunning,
        bool Partial, bool Switching, IReadOnlyList<string> Busy, string? RemoteServer, List<DriverRow> Drivers, List<ProfileRow> Profiles);

    public async Task<Status> GetStatusAsync(CancellationToken ct = default) {
        var rig = _profiles.ActiveEquipmentProfile;
        var labels = await DriversOfAsync(rig, ct);
        var running = await _host.GetRunningDriversAsync(ct);
        var installed = (await _host.GetInstalledDriversAsync(ct))
            .GroupBy(d => d.Label).ToDictionary(g => g.Key, g => g.First());
        var active = await _host.GetActiveProfileAsync(ct);

        var rows = new List<DriverRow>();
        foreach (var label in labels) {
            var run = running.FirstOrDefault(r => r.Label == label);
            installed.TryGetValue(label, out var d);
            // An empty catalogue means indi-web didn't answer, which says
            // nothing about whether the driver is there.
            var state = run != null ? "running" : installed.Count > 0 && d == null ? "missing" : "stopped";
            rows.Add(new DriverRow(label, d?.Manufacturer, d?.Family, state, true, false, DevicesOf(run, running)));
        }
        foreach (var run in running.Where(r => !labels.Contains(r.Label))) {
            installed.TryGetValue(run.Label, out var d);
            rows.Add(new DriverRow(run.Label, d?.Manufacturer, d?.Family ?? run.Family, "running", false,
                                   IsRemote(run), DevicesOf(run, running)));
        }

        // Only asked for while the rig has to be set up: one call per profile.
        var profiles = new List<ProfileRow>();
        if (labels.Count == 0 && _host.Running) {
            foreach (var name in await _host.GetProfileNamesAsync(ct))
                profiles.Add(new ProfileRow(name, await _host.GetProfileDriverLabelsAsync(name, ct), name == active));
        }
        bool all = IsRunning(labels, running, installed.Keys);
        return new Status(_host.IsSupportedOs, _host.Installed, _host.Running, rig.Id, rig.Name,
            labels.Count > 0, rig.IndiProfile, SuggestProfileName(rig), active != null,
            all, !all && IsServing(rig, labels, active, running), Switching, _busy(),
            IsThisHost(_indi.Host) ? null : _indi.Host, rows, profiles);
    }

    public Task<List<IndiInstalledDriver>> GetInstalledAsync(CancellationToken ct = default) =>
        _host.GetInstalledDriversAsync(ct);

    private static bool IsRemote(IndiRunningDriver d) =>
        string.Equals(d.Family, "Remote", StringComparison.OrdinalIgnoreCase);

    // The devices a running driver published, matched by its executable. When
    // two running drivers share one, indiserver names the device after the label.
    private List<DeviceState> DevicesOf(IndiRunningDriver? run, List<IndiRunningDriver> running) {
        if (run?.Binary == null || !_indi.IsConnected) return [];
        bool shared = running.Count(r => r.Binary == run.Binary) > 1;
        return _indi.Devices.Keys
            .Where(d => _indi.GetProperty(d, "DRIVER_INFO") is IndiTextProperty info
                        && info.Values.TryGetValue("DRIVER_EXEC", out var exec) && exec == run.Binary
                        && (!shared || d == run.Label))
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .Select(d => new DeviceState(d, _indi.GetSwitch(d, "CONNECTION", "CONNECT"))).ToList();
    }

    /// <summary>Whether the server runs exactly this rig's drivers. A driver
    /// that isn't installed can't run, so it doesn't count against it, and
    /// neither does a remote one, which only indi-web's panel handles.</summary>
    internal static bool IsRunning(IEnumerable<string> rig, IEnumerable<IndiRunningDriver> running,
                                   IEnumerable<string> installed) {
        var here = installed.ToHashSet();
        var want = rig.Where(l => here.Count == 0 || here.Contains(l)).ToHashSet();
        return want.Count > 0 && want.SetEquals(running.Where(r => !IsRemote(r)).Select(r => r.Label));
    }

    /// <summary>Whether the server that is up is this rig's, even with some of
    /// its drivers stopped by hand.</summary>
    internal static bool IsServing(EquipmentProfile rig, List<string> labels, string? active,
                                   IEnumerable<IndiRunningDriver> running) {
        if (active == null || labels.Count == 0) return false;
        if (rig.IndiProfile != null && Same(rig.IndiProfile, active)) return true;
        var here = running.Where(r => !IsRemote(r)).Select(r => r.Label).ToList();
        return here.Count > 0 && here.All(labels.Contains);
    }

    /// <summary>The rig's drivers, refreshed from its indi-web profile.</summary>
    private async Task<List<string>> DriversOfAsync(EquipmentProfile rig, CancellationToken ct) {
        var saved = rig.IndiDrivers ?? [];
        if (rig.IndiProfile == null || !_host.Running) return saved;
        var labels = await _host.GetProfileDriverLabelsAsync(rig.IndiProfile, ct);
        // Empty also means "indi-web didn't answer", so it never wipes the rig's copy.
        if (labels.Count == 0 || labels.SequenceEqual(saved)) return saved;
        _profiles.UpdateEquipmentProfile(rig.Id, r => r.IndiDrivers = labels);
        return labels;
    }

    // ---- the rig's list ----

    /// <summary>Adds a driver to the active rig and, if its drivers are up,
    /// starts it without touching the others.</summary>
    public Task<RigIndiResult> AddAsync(string label, CancellationToken ct = default) => LockedAsync(async () => {
        if (string.IsNullOrWhiteSpace(label)) return new(false, "driver required");
        if (await EnsureHostAsync(ct) is { } fail) return fail;
        var installed = await _host.GetInstalledDriversAsync(ct);
        if (installed.Count > 0 && installed.All(d => d.Label != label))
            return new(false, $"{label} is not installed on this host");
        var rig = _profiles.ActiveEquipmentProfile;
        var labels = await DriversOfAsync(rig, ct);
        var running = await _host.GetRunningDriversAsync(ct);
        bool up = IsServing(rig, labels, await _host.GetActiveProfileAsync(ct), running);
        if (!labels.Contains(label) && !await SaveAsync(rig, [.. labels, label], ct)) return Failed();
        if (up && running.All(r => r.Label != label) && !await _host.StartDriverAsync(label, ct)) return Failed();
        return RigIndiResult.Done;
    }, ct);

    /// <summary>Takes a driver out of the active rig and stops it.</summary>
    public Task<RigIndiResult> RemoveAsync(string label, bool force, CancellationToken ct = default) => LockedAsync(async () => {
        if (await EnsureHostAsync(ct) is { } fail) return fail;
        bool running = (await _host.GetRunningDriversAsync(ct)).Any(r => r.Label == label);
        if (running && !force && _busy() is { Count: > 0 } busy) return new(false, null, busy);
        var rig = _profiles.ActiveEquipmentProfile;
        var labels = await DriversOfAsync(rig, ct);
        if (!await SaveAsync(rig, labels.Where(l => l != label).ToList(), ct)) return Failed();
        return !running || await _host.StopDriverAsync(label, ct) ? RigIndiResult.Done : Failed();
    }, ct);

    /// <summary>Gives the active rig the drivers of a profile made in indi-web.
    /// It becomes the rig's profile unless another rig uses it.</summary>
    public Task<RigIndiResult> AdoptAsync(string profile, CancellationToken ct = default) => LockedAsync(async () => {
        if (await EnsureHostAsync(ct) is { } fail) return fail;
        var labels = await _host.GetProfileDriverLabelsAsync(profile, ct);
        if (labels.Count == 0) return new(false, $"the profile {profile} doesn't have drivers");
        var rig = _profiles.ActiveEquipmentProfile;
        if (!UsedByAnother(profile, rig)) {
            Link(rig, profile, labels);
            await _host.SetAutostartAsync(profile, ct);
            return RigIndiResult.Done;
        }
        return await SaveAsync(rig, labels, ct) ? RigIndiResult.Done : Failed();
    }, ct);

    /// <summary>The setup assistants wrote <paramref name="profile"/> for the
    /// active rig. A rig that used that profile before keeps its own list.</summary>
    public void LinkActiveRig(string profile, IEnumerable<string> drivers) {
        var rig = _profiles.ActiveEquipmentProfile;
        foreach (var other in _profiles.ListEquipmentProfiles()
                     .Where(r => r.Id != rig.Id && Same(r.IndiProfile, profile)).Select(r => r.Id).ToList())
            _profiles.UpdateEquipmentProfile(other, r => r.IndiProfile = null);
        Link(rig, profile, drivers.Distinct().ToList());
    }

    private void Link(EquipmentProfile rig, string profile, List<string> labels) =>
        _profiles.UpdateEquipmentProfile(rig.Id, r => { r.IndiProfile = profile; r.IndiDrivers = labels; });

    private async Task<bool> SaveAsync(EquipmentProfile rig, List<string> labels, CancellationToken ct) {
        var names = await _host.GetProfileNamesAsync(ct);
        if (rig.IndiProfile is { } mine && names.Contains(mine)) {
            if (!await _host.SaveProfileDriversAsync(mine, labels, ct)) return false;
            Link(rig, mine, labels);
            return true;
        }
        var name = SuggestProfileName(rig);
        // Never over a profile somebody made by hand.
        for (int n = 2; names.Contains(name, StringComparer.OrdinalIgnoreCase); n++)
            name = $"{SuggestProfileName(rig)} {n}";
        if (!await _host.CreateProfileAsync(name, labels, ct)) return false;
        Link(rig, name, labels);
        return true;
    }

    private string SuggestProfileName(EquipmentProfile rig) {
        if (!string.IsNullOrWhiteSpace(rig.IndiProfile)) return rig.IndiProfile;
        // These end the path segment of indi-web's own URLs.
        var name = string.Join("-", rig.Name.Split(['/', '\\', '?', '#', '%'], StringSplitOptions.TrimEntries)).Trim();
        if (name.Length == 0 || name == "Default") name = "Polaris";
        var free = name;
        for (int n = 2; UsedByAnother(free, rig); n++) free = $"{name} {n}";
        return free;
    }

    private bool UsedByAnother(string profile, EquipmentProfile rig) =>
        _profiles.ListEquipmentProfiles().Any(r => r.Id != rig.Id && Same(r.IndiProfile, profile));

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ---- one driver ----

    public Task<RigIndiResult> DriverActionAsync(string label, string action, bool force,
                                                 CancellationToken ct = default) => LockedAsync(async () => {
        if (await EnsureHostAsync(ct) is { } fail) return fail;
        bool running = (await _host.GetRunningDriversAsync(ct)).Any(r => r.Label == label);
        if (action != "start" && running && !force && _busy() is { Count: > 0 } busy) return new(false, null, busy);
        // indi-web answers a stop for a driver that isn't running with an error,
        // and a start for one that is with a second copy of it.
        bool ok = (action, running) switch {
            ("start", false) or ("restart", false) => await _host.StartDriverAsync(label, ct),
            ("stop", true) => await _host.StopDriverAsync(label, ct),
            ("restart", true) => await _host.RestartDriverAsync(label, ct),
            ("start", true) or ("stop", false) => true,
            _ => false,
        };
        return ok ? RigIndiResult.Done : Failed();
    }, ct);

    // ---- the whole set ----

    /// <summary>Brings the server up on the active rig's drivers.</summary>
    public Task<RigIndiResult> StartRigAsync(CancellationToken ct = default) => LockedAsync(async () => {
        if (_busy() is { Count: > 0 } busy) return new(false, null, busy);
        return await BringUpAsync(_profiles.ActiveEquipmentProfile, ct);
    }, ct);

    public Task<RigIndiResult> StopAllAsync(CancellationToken ct = default) => LockedAsync(async () => {
        if (_busy() is { Count: > 0 } busy) return new(false, null, busy);
        return await _host.StopServerAsync(ct) ? RigIndiResult.Done : Failed();
    }, ct);

    /// <summary>What keeps Polaris from switching to this rig now, or null. Only
    /// a switch that has to change the drivers can be held back.</summary>
    public async Task<IReadOnlyList<string>?> SwitchBlockedByAsync(string rigId, CancellationToken ct = default) {
        var rig = _profiles.ListEquipmentProfiles().FirstOrDefault(r => r.Id == rigId);
        if (rig == null || rig.Id == _profiles.ActiveEquipmentProfile.Id || _busy() is not { Count: > 0 } busy) return null;
        return await NeedsSwitchAsync(rig, ct) ? busy : null;
    }

    /// <summary>Follows a rig switch: brings up the drivers of the rig that is
    /// active now, in the background, and says how it went.</summary>
    public void FollowActiveRig() {
        var rig = _profiles.ActiveEquipmentProfile;
        if (rig.IndiDrivers is not { Count: > 0 } || !_host.IsSupportedOs || !IsThisHost(_indi.Host)) return;
        _ = Task.Run(async () => {
            var r = await LockedAsync(async () => {
                // Somebody may have picked yet another rig while this one waited.
                if (_profiles.ActiveEquipmentProfile.Id != rig.Id || !await NeedsSwitchAsync(rig, default)) {
                    if (_profiles.ActiveEquipmentProfile.Id == rig.Id && rig.IndiProfile is { } p)
                        await _host.SetAutostartAsync(p);
                    return RigIndiResult.Done;
                }
                _notify.Push("info", $"Starting the INDI drivers of {rig.Name}", 6000);
                var up = await BringUpAsync(rig, default);
                if (up.Ok) _notify.Push("ok", $"INDI drivers of {rig.Name} started", 6000);
                return up;
            }, default);
            if (!r.Ok) _notify.Push("error", $"INDI drivers of {rig.Name}: {r.Error}", 12000);
        });
    }

    private async Task<bool> NeedsSwitchAsync(EquipmentProfile rig, CancellationToken ct) {
        if (rig.IndiDrivers is not { Count: > 0 } || !_host.IsSupportedOs || !IsThisHost(_indi.Host)) return false;
        var installed = (await _host.GetInstalledDriversAsync(ct)).Select(d => d.Label);
        return !IsRunning(await DriversOfAsync(rig, ct), await _host.GetRunningDriversAsync(ct), installed);
    }

    private async Task<RigIndiResult> BringUpAsync(EquipmentProfile rig, CancellationToken ct) {
        Switching = true;
        try {
            if (await EnsureHostAsync(ct) is { } fail) return fail;
            var labels = await DriversOfAsync(rig, ct);
            if (labels.Count == 0) return new(false, "this rig doesn't have drivers yet");
            var installed = (await _host.GetInstalledDriversAsync(ct)).Select(d => d.Label).ToHashSet();
            if (installed.Count > 0 && !labels.Any(installed.Contains))
                return new(false, "none of its drivers is installed on this host");
            if (rig.IndiProfile == null || !(await _host.GetProfileNamesAsync(ct)).Contains(rig.IndiProfile))
                if (!await SaveAsync(rig, labels, ct)) return Failed();
            await _host.SetAutostartAsync(rig.IndiProfile!, ct);
            if (!await _host.StartServerAsync(rig.IndiProfile!, ct)) return Failed();
            _logger.LogInformation("INDI drivers of rig '{Rig}' started: {Drivers}", rig.Name, string.Join(", ", labels));
            await ReconnectAsync();
            return RigIndiResult.Done;
        } finally { Switching = false; }
    }

    // The old server is gone, but its socket can still look open for a while,
    // and the devices on it are those of the previous rig.
    private async Task ReconnectAsync() {
        if (!IsThisHost(_indi.Host)) return;
        try {
            await _indi.DisconnectAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _indi.ConnectAsync(cts.Token);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "INDI drivers are up, but Polaris could not connect to the server");
        }
    }

    private async Task<RigIndiResult?> EnsureHostAsync(CancellationToken ct) {
        if (!_host.IsSupportedOs) return new(false, "INDI drivers need Linux or macOS");
        if (!_host.Installed) return new(false, "indi-web is not installed on this host");
        return _host.Running || await _host.StartAsync(ct) ? null : Failed();
    }

    private RigIndiResult Failed() => new(false, _host.LastError ?? "indi-web did not answer");

    private async Task<RigIndiResult> LockedAsync(Func<Task<RigIndiResult>> work, CancellationToken ct) {
        await _gate.WaitAsync(ct);
        try { return await work(); }
        catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.LogWarning(ex, "Changing the INDI drivers failed");
            return new(false, ex.Message);
        } finally { _gate.Release(); }
    }

    /// <summary>Whether that address is this machine. With INDI on another one,
    /// the drivers that matter to the session are not the ones managed here.</summary>
    internal static bool IsThisHost(string host) {
        if (string.IsNullOrWhiteSpace(host) || Same(host, "localhost") || Same(host, Environment.MachineName)
            || Same(host, Environment.MachineName + ".local")) return true;
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        try {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(ip));
        } catch (NetworkInformationException) { return false; }
    }
}
