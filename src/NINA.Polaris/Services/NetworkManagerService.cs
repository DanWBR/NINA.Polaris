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

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace NINA.Polaris.Services;

/// <summary>
/// Manages the host WiFi via NetworkManager / <c>nmcli</c>, so users
/// can switch the Pi between Hotspot ("AP mode") and Station ("client
/// mode") right from the Polaris UI, the same as ASIAIR PRO.
///
/// Linux-only. On Windows / macOS this service short-circuits to
/// <c>IsSupportedOs = false</c> and every mutator returns "not
/// supported on this OS". Targets Pi OS Bookworm + (NetworkManager
/// default since Pi OS 12 / 2023). Older Pi OS Bullseye + Buster used
/// <c>dhcpcd</c> + <c>wpa_supplicant</c>, which this service does
/// not touch.
///
/// Connection naming convention:
/// - <c>polaris-hotspot</c>  pre-seeded by the .deb (postinst +
///                           polaris-wifi-bootstrap.sh), so the Pi
///                           comes up as an AP on first boot even
///                           without Polaris running.
/// - <c>polaris-wifi-&lt;ssid&gt;</c>  one per network the user joins from
///                           the UI, kept with its password so it can be
///                           rejoined without it. Older installs have a
///                           single <c>polaris-station</c>; it is treated
///                           like any other saved network.
///
/// PolicyKit: the daemon runs as user <c>polaris</c>; the .deb ships
/// <c>/etc/polkit-1/rules.d/50-polaris-nm.rules</c> granting that user
/// unrestricted NetworkManager access without password prompts.
/// </summary>
public class NetworkManagerService : BackgroundService {
    private readonly IConfiguration _config;
    private readonly ILogger<NetworkManagerService> _logger;
    private readonly ProfileService _profiles;

    public bool IsSupportedOs => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    public bool NmcliInstalled { get; private set; }
    public string? NmcliVersion { get; private set; }
    public bool HasWifiInterface { get; private set; }
    public string? WifiInterface { get; private set; }

    /// <summary>A wireless adapter that exists but that NetworkManager has
    /// been told not to touch. Null when there is none, which is the normal
    /// case. Named rather than counted, because the operator needs the
    /// interface name to put it right.</summary>
    public string? UnmanagedWifiInterface { get; private set; }

    public WifiMode CurrentMode { get; private set; } = WifiMode.Unknown;
    public string? CurrentSsid { get; private set; }
    public string? CurrentIp { get; private set; }
    public int SignalStrength { get; private set; }
    public string HotspotSsid { get; private set; } = "Polaris-Hotspot";
    public string? LastError { get; private set; }
    public DateTime? LastRefreshAt { get; private set; }

    /// <summary>When true, the snapshot loop watches for a prolonged
    /// "no WiFi connected" state and automatically brings the
    /// <c>polaris-hotspot</c> AP up so the rig stays reachable after it
    /// is moved out of range of every saved station network (e.g. taken
    /// to a different house). Configurable via
    /// <c>Network:AutoHotspotFallback</c>, default on.</summary>
    public bool AutoHotspotFallback { get; private set; }

    /// <summary>True once the watchdog has brought the AP up as a
    /// fallback (cleared again as soon as a station link reconnects).
    /// Surfaced in the snapshot so the UI can explain why the Pi is in
    /// hotspot mode without the user having asked for it.</summary>
    public bool HotspotFallbackEngaged { get; private set; }

    // ----- wired preference (WiFi off while the cable is in) -----

    /// <summary>User setting: park the WiFi radio while the wired link
    /// carries an address. Lives on the profile, so it is host-wide and
    /// survives a restart rather than being per browser.</summary>
    public bool WifiOffWhenWired => _profiles.Active.WifiOffWhenWired;

    /// <summary>The radio state nmcli reports, not our intent. Read every
    /// tick so a radio that was already off (we parked it before a
    /// restart, or the operator switched it off) is handled the same
    /// way.</summary>
    public bool WifiRadioOff { get; private set; }

    /// <summary>A wired interface NetworkManager calls connected.</summary>
    public bool WiredConnected { get; private set; }
    public string? WiredInterface { get; private set; }
    public string? WiredIp { get; private set; }

    /// <summary>First tick of the current "wired link has an IPv4"
    /// episode. The radio is only parked once the cable has held that
    /// address for the grace window, so plugging in does not knock the
    /// rig off the air mid-DHCP. Null while there is no wired IP.</summary>
    private DateTime? _wiredUpSince;
    private readonly TimeSpan _wiredGrace;
    // The "AP still has clients" hold is logged once per episode, not on
    // every 5 s tick.
    private bool _wiredHoldLogged;

    // ----- auto hotspot fallback watchdog state -----
    private readonly TimeSpan _fallbackGrace;
    private readonly string _hotspotPsk;
    // First time we observed "no WiFi" in the current disconnected
    // episode. Null while connected (station or AP).
    private DateTime? _disconnectedSince;
    // Suppress the watchdog while a manual switch is mid-flight (those
    // calls can block ~35s and transiently report Disconnected).
    private DateTime _suppressFallbackUntil = DateTime.MinValue;

    // ----- auto station reconnect watchdog state -----
    // Symmetric partner to the hotspot fallback: when the AP is up ONLY
    // because a saved station was unreachable (e.g. the router booted after
    // the rig), keep trying to hand the rig back to that station as soon as
    // it returns. NetworkManager will not preempt a running AP on its own.
    private readonly bool _stationAutoReconnect;
    private readonly TimeSpan _stationRetryGrace;
    private DateTime _lastStationRetryAt = DateTime.MinValue;
    // Consecutive retries that found none of the saved networks in the scan.
    // A single-radio adapter often refuses to scan while it runs the AP and
    // hands back an empty or stale list, so after a few of these the saved
    // network used last is tried blind.
    private int _noMatchStreak;
    // Retries made while somebody was on the hotspot. Those read the cached
    // scan only, and force a real one every few rounds.
    private int _clientHoldRounds;

    private bool UserChoseHotspot => _profiles.Active.WifiUserChoseHotspot;

    private void SetUserChoseHotspot(bool chose) {
        if (_profiles.Active.WifiUserChoseHotspot != chose)
            _profiles.UpdateSettings(p => p.WifiUserChoseHotspot = chose);
    }

    /// <summary>One-line, human-readable reason WiFi management is
    /// unavailable on this host. Null when everything is in order. The
    /// UI surfaces this directly in the Settings → Network banner so
    /// the user does not see a generic "click Switch" button on a
    /// platform that physically cannot drive nmcli.</summary>
    /// <summary>
    /// Why WiFi cannot be used although the hardware is there, with the
    /// commands that fix it. Null when nothing is wrong.
    ///
    /// <para>Polaris does not edit /etc/network/interfaces by itself. That
    /// file is the operator's, it can carry the configuration keeping the
    /// machine reachable, and a controller rewriting it unasked is how a
    /// remote host stops answering.</para>
    /// </summary>
    public string? WifiUnmanagedReason {
        get {
            var iface = UnmanagedWifiInterface;
            if (iface == null || HasWifiInterface) return null;
            return $"{iface} is a wireless adapter, but NetworkManager has been told not to manage it, "
                 + "so the hotspot and the network switcher cannot use it. On a Debian install this is "
                 + $"usually a static stanza for {iface} in /etc/network/interfaces. "
                 + $"To hand it over for now: sudo nmcli device set {iface} managed yes. "
                 + $"To make that survive a reboot, remove the {iface} stanza from "
                 + "/etc/network/interfaces and run: sudo systemctl restart NetworkManager";
        }
    }

    public string? UnsupportedReason {
        get {
            if (!IsSupportedOs)
                return $"WiFi management requires Linux + NetworkManager. {RuntimeInformation.OSDescription} is not supported. Manage WiFi via the OS settings.";
            if (!NmcliInstalled)
                return "nmcli not installed. Install with: sudo apt install network-manager";
            if (!HasWifiInterface)
                return "No WiFi interface detected. Ethernet-only mini PCs are managed via the OS.";
            return null;
        }
    }

    public NetworkManagerService(IConfiguration config,
                                  ILogger<NetworkManagerService> logger,
                                  ProfileService profiles) {
        _config = config;
        _logger = logger;
        _profiles = profiles;
        HotspotSsid = _config.GetValue("Network:HotspotSsid", "Polaris-Hotspot") ?? "Polaris-Hotspot";
        _hotspotPsk = _config.GetValue("Network:HotspotPsk", "polaris1234") ?? "polaris1234";
        AutoHotspotFallback = _config.GetValue("Network:AutoHotspotFallback", true);
        // Clamp the grace period to a sane floor so a misconfigured tiny
        // value cannot make the watchdog yank the link away mid-DHCP.
        var graceSec = Math.Max(20, _config.GetValue("Network:HotspotFallbackSeconds", 45));
        _fallbackGrace = TimeSpan.FromSeconds(graceSec);
        // Auto station reconnect: on by default; retry cadence floored to 30s
        // so a tiny misconfig cannot blip the radio every few seconds.
        _stationAutoReconnect = _config.GetValue("Network:StationAutoReconnect", true);
        var retrySec = Math.Max(30, _config.GetValue("Network:StationRetrySeconds", 60));
        _stationRetryGrace = TimeSpan.FromSeconds(retrySec);
        // Wired grace floored at 10 s: long enough for the cable's DHCP to
        // settle, short enough that the operator sees the radio go down
        // while still looking at the Settings card.
        var wiredSec = Math.Max(10, _config.GetValue("Network:WifiOffWhenWiredSeconds", 20));
        _wiredGrace = TimeSpan.FromSeconds(wiredSec);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!IsSupportedOs) {
            _logger.LogInformation("NetworkManagerService: OS {Os} not supported (Linux only), service idle",
                RuntimeInformation.OSDescription);
            LastError = UnsupportedReason;
            return;
        }

        await DetectNmcliAsync(stoppingToken);
        if (!NmcliInstalled) {
            _logger.LogInformation("NetworkManagerService: nmcli not found. WiFi management disabled.");
            return;
        }
        await DetectWifiInterfaceAsync(stoppingToken);
        if (!HasWifiInterface) {
            _logger.LogInformation("NetworkManagerService: no WiFi interface detected. Service idle.");
            return;
        }
        try { await AdoptHotspotSsidAsync(stoppingToken); }
        catch (Exception ex) { _logger.LogDebug(ex, "hotspot SSID adoption failed"); }

        // 5s snapshot loop. Cheap (3 nmcli calls), keeps the UI WS
        // payload accurate without endpoint polling.
        while (!stoppingToken.IsCancellationRequested) {
            try { await RefreshSnapshotAsync(stoppingToken); }
            catch (Exception ex) { _logger.LogDebug(ex, "Network snapshot refresh failed"); }
            // Before the two AP watchdogs: while the radio is parked for
            // the cable, neither of them should be trying to put it back
            // on the air.
            try { await EvaluateWiredPreferenceAsync(stoppingToken); }
            catch (Exception ex) { _logger.LogDebug(ex, "Wired preference evaluation failed"); }
            try { await EvaluateHotspotFallbackAsync(stoppingToken); }
            catch (Exception ex) { _logger.LogDebug(ex, "Hotspot fallback evaluation failed"); }
            try { await EvaluateStationReconnectAsync(stoppingToken); }
            catch (Exception ex) { _logger.LogDebug(ex, "Station reconnect evaluation failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (TaskCanceledException) { break; }
        }
    }

    // ----- detection -----

    private async Task DetectNmcliAsync(CancellationToken ct) {
        try {
            var which = await RunCommandAsync("which", "nmcli", ct);
            if (string.IsNullOrWhiteSpace(which.stdout)) return;
            var ver = await RunCommandAsync("nmcli", "--version", ct);
            // "nmcli tool, version 1.42.4-2"
            var line = (ver.stdout + " " + ver.stderr).Trim();
            var idx = line.IndexOf("version", StringComparison.OrdinalIgnoreCase);
            NmcliVersion = idx >= 0
                ? line[(idx + 8)..].Split(new[] { ' ', '\n', '\r', '-' })[0]
                : "unknown";
            NmcliInstalled = true;
            _logger.LogInformation("NetworkManagerService: detected nmcli v{Ver}", NmcliVersion);
        } catch (Exception ex) {
            _logger.LogDebug(ex, "nmcli detection failed");
            NmcliInstalled = false;
        }
    }

    private async Task DetectWifiInterfaceAsync(CancellationToken ct) {
        try {
            var devices = await ListWifiDevicesAsync(ct);
            var wifis = new List<string>();
            string? unmanaged = null;
            foreach (var d in devices) {
                if (d.IsUnmanaged) unmanaged ??= d.Name;
                else wifis.Add(d.Name);
            }
            UnmanagedWifiInterface = unmanaged;
            if (unmanaged != null && wifis.Count == 0) {
                // Worth a log line at warning level: every hotspot attempt
                // from here on fails, and the reason is nowhere near the
                // error nmcli prints.
                _logger.LogWarning(
                    "NetworkManagerService: {Iface} is wireless but unmanaged, so NetworkManager "
                    + "cannot use it. Usually a static stanza in /etc/network/interfaces.", unmanaged);
            }
            if (wifis.Count == 0) { HasWifiInterface = false; WifiInterface = null; return; }
            // Honour the user's chosen adapter (e.g. an external USB antenna)
            // when it is present; otherwise fall back to the first wifi device.
            var preferred = _profiles.Active.HotspotWifiInterface;
            WifiInterface = (!string.IsNullOrWhiteSpace(preferred)
                && wifis.Contains(preferred!, StringComparer.OrdinalIgnoreCase))
                ? wifis.First(w => string.Equals(w, preferred, StringComparison.OrdinalIgnoreCase))
                : wifis[0];
            HasWifiInterface = true;
            _logger.LogInformation("NetworkManagerService: WiFi interface = {Iface}{Src}",
                WifiInterface, !string.IsNullOrWhiteSpace(preferred) ? " (user-selected)" : " (auto)");
            await RepinConnectionsAsync(WifiInterface!, ct);
        } catch (Exception ex) {
            _logger.LogDebug(ex, "wifi interface detection failed");
            HasWifiInterface = false;
        }
    }

    /// <summary>The bare name every image shipped with. A hotspot still called
    /// exactly this gets the per-adapter suffix on the next start; a name the
    /// operator chose is left alone.</summary>
    public const string LegacyHotspotSsid = "Polaris-Hotspot";

    /// <summary>"Polaris-Hotspot-3F2A": the base name plus the last four hex
    /// digits of the adapter's MAC. Three rigs at one site used to bring up
    /// three networks all called Polaris-Hotspot, and a phone joined whichever
    /// answered first. The MAC is stable for the adapter and unique enough
    /// across the handful of rigs anyone stands next to; falling back to the
    /// base name when there is no MAC keeps a host without one working.</summary>
    internal static string SuffixedSsid(string baseSsid, string? mac) {
        var hex = new string((mac ?? "").Where(Uri.IsHexDigit).ToArray());
        if (hex.Length < 4) return baseSsid;
        var ssid = baseSsid + "-" + hex[^4..].ToUpperInvariant();
        return ssid.Length <= 32 ? ssid : ssid[..32];
    }

    private async Task<string?> ReadMacAsync(string iface, CancellationToken ct) {
        try {
            var path = "/sys/class/net/" + iface + "/address";
            if (!File.Exists(path)) return null;
            return (await File.ReadAllTextAsync(path, ct)).Trim();
        } catch { return null; }
    }

    /// <summary>What the hotspot is actually called, from NetworkManager, and
    /// the one-time rename of the shared default. The config default only says
    /// what to create when nothing exists; once a connection does, its SSID is
    /// the truth, or the status card and the scan filter would show a name the
    /// radio is not beaconing.</summary>
    private async Task AdoptHotspotSsidAsync(CancellationToken ct) {
        var det = await RunCommandAsync("nmcli",
            "-t -f 802-11-wireless.ssid connection show polaris-hotspot", ct, timeoutMs: 5000);
        if (det.exitCode != 0) return;                       // no hotspot connection yet
        string? current = null;
        foreach (var l in det.stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            var kv = SplitNmcliTerse(l);
            if (kv.Length >= 2 && kv[0].EndsWith("ssid", StringComparison.OrdinalIgnoreCase)) current = kv[1];
        }
        if (string.IsNullOrEmpty(current)) return;

        if (!current.Equals(LegacyHotspotSsid, StringComparison.Ordinal)) {
            HotspotSsid = current;
            return;
        }
        var unique = SuffixedSsid(LegacyHotspotSsid, await ReadMacAsync(WifiInterface!, ct));
        if (unique == current) { HotspotSsid = current; return; }

        var mod = await RunCommandAsync("nmcli",
            $"connection modify polaris-hotspot 802-11-wireless.ssid {Shell(unique)}", ct, timeoutMs: 8000);
        if (mod.exitCode != 0) {
            _logger.LogWarning("NetworkManagerService: could not rename the hotspot to {Ssid}: {Err}",
                unique, mod.stderr.Trim());
            HotspotSsid = current;
            return;
        }
        HotspotSsid = unique;
        _logger.LogInformation(
            "NetworkManagerService: hotspot renamed from {Old} to {New} so rigs side by side stay apart",
            current, unique);
        // A modify does not touch the running AP; re-activate so the radio
        // beacons the new name now rather than after the next reboot.
        await RefreshSnapshotAsync(ct);
        if (CurrentMode == WifiMode.Hotspot)
            await RunCommandAsync("nmcli", "connection up polaris-hotspot", ct, timeoutMs: 15000);
    }

    /// <summary>All wireless devices NetworkManager sees (DEVICE names, in the
    /// order nmcli reports them). Empty on a non-Linux / no-nmcli host.</summary>
    /// <summary>
    /// The wireless adapters Polaris can actually drive.
    ///
    /// <para>An unmanaged device is left out. It is present, it is wireless,
    /// and NetworkManager will refuse every command aimed at it, so counting
    /// it as available produces a rig that believes it has WiFi, fails every
    /// hotspot attempt with "no suitable device", and reports itself as wired.
    /// That is a field report from a clean Debian install, where a static
    /// stanza in /etc/network/interfaces hands the adapter to ifupdown and
    /// NetworkManager steps aside.</para>
    /// </summary>
    public async Task<List<string>> ListWifiInterfacesAsync(CancellationToken ct = default) {
        var devices = await ListWifiDevicesAsync(ct);
        var list = new List<string>();
        foreach (var d in devices) if (!d.IsUnmanaged) list.Add(d.Name);
        return list;
    }

    /// <summary>One wireless device as <c>nmcli device status</c> reports it.</summary>
    public readonly record struct WifiDevice(string Name, string State) {
        /// <summary>NetworkManager has been told to keep its hands off this
        /// device, so every nmcli command aimed at it will be refused.</summary>
        public bool IsUnmanaged =>
            State.StartsWith("unmanaged", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parse <c>nmcli -t -f DEVICE,TYPE,STATE device status</c>.
    ///
    /// <para>Pure so the shapes nmcli actually emits are pinned by tests: the
    /// terse format escapes colons inside a field, and the state can carry a
    /// reason in parentheses ("unmanaged (explicitly unmanaged)").</para>
    /// </summary>
    public static List<WifiDevice> ParseWifiDevices(string? nmcliOutput) {
        var list = new List<WifiDevice>();
        if (string.IsNullOrWhiteSpace(nmcliOutput)) return list;
        foreach (var line in nmcliOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            var parts = SplitNmcliTerse(line);
            if (parts.Length < 2) continue;
            if (!parts[1].Equals("wifi", StringComparison.OrdinalIgnoreCase)) continue;
            var name = parts[0].Trim();
            if (name.Length == 0) continue;
            var state = parts.Length >= 3 ? parts[2].Trim() : "";
            if (list.Exists(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(new WifiDevice(name, state));
        }
        return list;
    }

    /// <summary>Every wireless device and the state nmcli reports for it.</summary>
    public async Task<List<WifiDevice>> ListWifiDevicesAsync(CancellationToken ct = default) {
        if (!IsSupportedOs || !NmcliInstalled) return new List<WifiDevice>();
        try {
            var res = await RunCommandAsync("nmcli", "-t -f DEVICE,TYPE,STATE device status", ct);
            return ParseWifiDevices(res.stdout);
        } catch (Exception ex) {
            _logger.LogDebug(ex, "wifi device enumeration failed");
            return new List<WifiDevice>();
        }
    }

    /// <summary>Bind the hotspot/station to a specific wireless adapter (e.g. an
    /// external USB antenna). Persists the choice, tears down the connections
    /// pinned to the old interface so they get recreated on the new one, and
    /// brings the hotspot back up on the chosen adapter.</summary>
    public async Task<SwitchResult> SetPreferredInterfaceAsync(string iface, CancellationToken ct = default) {
        if (!IsSupportedOs)  return SwitchResult.Fail("OS not supported");
        if (!NmcliInstalled) return SwitchResult.Fail("nmcli not installed");
        iface = (iface ?? "").Trim();
        if (iface.Length == 0) return SwitchResult.Fail("No interface given");
        var wifis = await ListWifiInterfacesAsync(ct);
        if (!wifis.Contains(iface, StringComparer.OrdinalIgnoreCase))
            return SwitchResult.Fail($"'{iface}' is not a WiFi interface");

        // Persist first so a mid-switch restart still comes up on the choice.
        _profiles.UpdateSettings(p => p.HotspotWifiInterface = iface);
        WifiInterface = wifis.First(w => string.Equals(w, iface, StringComparison.OrdinalIgnoreCase));
        HasWifiInterface = true;

        // The connections are pinned to an ifname at creation. The AP is
        // dropped and recreated on the new interface by
        // EnsureHotspotConnectionAsync; the saved networks are moved over
        // rather than deleted, so their passwords come along. Keep the
        // watchdog out while the radio cycles.
        _suppressFallbackUntil = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        await RunCommandAsync("nmcli", "connection delete polaris-hotspot", ct, timeoutMs: 5000);
        foreach (var s in await SavedStationConnectionsAsync(ct)) {
            await RunCommandAsync("nmcli",
                $"connection modify {Shell(s.Name)} connection.interface-name {Shell(WifiInterface!)}",
                ct, timeoutMs: 5000);
        }
        await EnsureHotspotConnectionAsync(ct);
        var up = await RunCommandAsync("nmcli", "connection up polaris-hotspot", ct, timeoutMs: 15000);
        if (up.exitCode != 0) {
            LastError = $"hotspot start on {iface} failed: {up.stderr.Trim()}";
            return SwitchResult.Fail(LastError);
        }
        await RefreshSnapshotAsync(ct);
        LastError = null;
        return SwitchResult.Success(CurrentIp);
    }

    // ----- snapshot -----

    public async Task<NetworkSnapshot> GetSnapshotAsync(CancellationToken ct = default) {
        if (HasWifiInterface) {
            await RefreshSnapshotAsync(ct);
            // The card shows the wired link whether or not the policy is on,
            // so the operator can see what ticking the box would do.
            await RefreshWiredStateAsync(ct);
        }
        return new NetworkSnapshot(
            SupportedOs: IsSupportedOs,
            NmcliInstalled: NmcliInstalled,
            HasWifi: HasWifiInterface,
            WifiInterface: WifiInterface,
            Mode: CurrentMode,
            Ssid: CurrentSsid,
            Ip: CurrentIp,
            Signal: SignalStrength,
            HotspotSsid: HotspotSsid,
            LastError: LastError,
            UnsupportedReason: UnsupportedReason,
            AutoHotspotFallback: AutoHotspotFallback,
            HotspotFallbackEngaged: HotspotFallbackEngaged,
            WifiOffWhenWired: WifiOffWhenWired,
            WifiRadioOff: WifiRadioOff,
            WifiParkedForWired: WifiParkedForWired,
            Wired: WiredConnected,
            WiredInterface: WiredInterface,
            WiredIp: WiredIp);
    }

    private async Task RefreshSnapshotAsync(CancellationToken ct) {
        if (!NmcliInstalled || !HasWifiInterface) return;

        // 1. Active connection on the wifi iface, gives us (name, type, mode hint).
        // nmcli -t -f NAME,DEVICE,TYPE connection show --active
        var conn = await RunCommandAsync("nmcli",
            "-t -f NAME,DEVICE,TYPE connection show --active", ct);
        string? activeName = null;
        foreach (var line in conn.stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            var parts = SplitNmcliTerse(line);
            if (parts.Length >= 3
                && string.Equals(parts[1], WifiInterface, StringComparison.OrdinalIgnoreCase)
                && parts[2].Equals("802-11-wireless", StringComparison.OrdinalIgnoreCase)) {
                activeName = parts[0];
                break;
            }
        }

        // 2. Iface state + IP + (in station mode) signal.
        // nmcli -t -f IP4.ADDRESS,GENERAL.STATE,WIFI-PROPERTIES.MODE device show wlan0
        // Simpler: ip from `device show`, ssid + mode from `device wifi`.
        var ipRes = await RunCommandAsync("nmcli",
            $"-t -f IP4.ADDRESS device show {Shell(WifiInterface!)}", ct);
        CurrentIp = ParseFirstIp4(ipRes.stdout);

        // 3. SSID currently in use + signal. Even in AP mode nmcli
        // reports the SSID we hand it (via wifi-sec).
        // nmcli -t -f IN-USE,SSID,SIGNAL,MODE device wifi list ifname wlan0
        //
        // --rescan no is load-bearing: without it nmcli defaults to
        // --rescan auto and triggers a REAL off-channel scan whenever NM's
        // cache is older than ~30s. This snapshot runs every 5s, so the AP
        // radio was leaving its channel roughly twice a minute and every
        // hotspot client saw a stall + brief disconnect + reconnect (field
        // reports on tablet and laptop). The in-use row never needs a scan:
        // NM always knows its own AP, and in station mode the associated
        // BSS stays in the cache with a live signal reading.
        var wifi = await RunCommandAsync("nmcli",
            $"-t -f IN-USE,SSID,SIGNAL,MODE device wifi list ifname {Shell(WifiInterface!)} --rescan no",
            ct, timeoutMs: 8000);
        string? activeSsid = null;
        int signal = 0;
        string? activeMode = null;
        foreach (var line in wifi.stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            var parts = SplitNmcliTerse(line);
            if (parts.Length < 4) continue;
            if (parts[0] == "*") {
                activeSsid = parts[1];
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out signal);
                activeMode = parts[3];
                break;
            }
        }

        // 4. What the active connection is CONFIGURED as (ap / infrastructure)
        // and its SSID. The cached scan list above is not authoritative for
        // our own AP: on a Raspberry Pi serving the hotspot it reported the
        // in-use row as "Infra", so the panel said Station on the hotspot's
        // own SSID and 10.42.0.1, and a list that came back without the
        // in-use row read as Disconnected, which after the grace window has
        // the fallback re-up the very AP the clients are on.
        var (configuredMode, configuredSsid) = activeName != null
            ? await ActiveConnectionWifiAsync(activeName, ct)
            : (null, null);

        CurrentSsid = activeSsid ?? configuredSsid;
        SignalStrength = signal;
        CurrentMode = ResolveMode(activeName, activeMode, CurrentSsid, configuredMode);
        LastRefreshAt = DateTime.UtcNow;
    }

    // The configured mode and SSID of a connection profile do not change while
    // it is active, so they are read once per profile name, not every 5 s.
    private string? _connInfoName;
    private (string? Mode, string? Ssid) _connInfo;

    private async Task<(string? Mode, string? Ssid)> ActiveConnectionWifiAsync(string name, CancellationToken ct) {
        if (name == _connInfoName) return _connInfo;
        var res = await RunCommandAsync("nmcli",
            $"-g 802-11-wireless.mode,802-11-wireless.ssid connection show {Shell(name)}", ct);
        if (res.exitCode != 0) return (null, null);
        var lines = res.stdout.Split('\n');
        string? mode = lines.Length > 0 ? lines[0].Trim() : null;
        string? ssid = lines.Length > 1 ? lines[1].Trim() : null;
        _connInfo = (string.IsNullOrEmpty(mode) ? null : mode, string.IsNullOrEmpty(ssid) ? null : ssid);
        _connInfoName = name;
        return _connInfo;
    }

    /// <summary>Hotspot, Station or Disconnected. What the active connection
    /// is configured as wins (nmcli 802-11-wireless.mode "ap" or
    /// "infrastructure"); then our own hotspot profile's name; the scan
    /// list's MODE column ("Ap" / "Infra") only when neither says.</summary>
    internal static WifiMode ResolveMode(string? activeName, string? mode, string? ssid, string? configuredMode = null) {
        if (string.IsNullOrEmpty(ssid)) return WifiMode.Disconnected;
        if (configuredMode != null) {
            if (configuredMode.Equals("ap", StringComparison.OrdinalIgnoreCase)) return WifiMode.Hotspot;
            if (configuredMode.Equals("infrastructure", StringComparison.OrdinalIgnoreCase)) return WifiMode.Station;
        }
        if (activeName?.Equals("polaris-hotspot", StringComparison.OrdinalIgnoreCase) == true)
            return WifiMode.Hotspot;
        if (!string.IsNullOrEmpty(mode)) {
            if (mode.Equals("Ap", StringComparison.OrdinalIgnoreCase)) return WifiMode.Hotspot;
            if (mode.Equals("Infra", StringComparison.OrdinalIgnoreCase)) return WifiMode.Station;
        }
        return WifiMode.Station;
    }

    // ----- scan -----

    /// <summary>Neighbouring WiFi networks, strongest first.</summary>
    /// <remarks>
    /// Forces a fresh scan with <c>--rescan yes</c>. With <c>auto</c> nmcli
    /// answers from its cache and only rescans if that cache is older than
    /// ~30s, and the cache right after a connect holds little beyond the
    /// network the adapter is ON: the field report was a picker that listed
    /// the device's own network and nothing else.
    ///
    /// Some drivers refuse an explicit scan while the interface is running an
    /// AP ("Scanning not allowed while ..."), which is exactly the state a
    /// first-time user is in when they open this picker on the hotspot. So a
    /// refused rescan falls back to the cached list instead of failing: a
    /// stale list beats an empty one.
    ///
    /// The host's own hotspot SSID is dropped from the result. It is not a
    /// network anyone can join from here, and offering it as a target invites
    /// exactly the "connect the adapter to itself" confusion that was
    /// reported.
    /// </remarks>
    public async Task<List<WifiNetwork>> ScanAsync(CancellationToken ct = default)
        => await ScanAsync(pauseHotspot: false, ct);

    /// <summary>
    /// With <paramref name="pauseHotspot"/>, and only while this host IS the
    /// hotspot, the AP is taken down for the scan and brought back right after.
    /// A single radio cannot listen for other networks while it is beaconing
    /// its own, so on most adapters the ordinary scan from hotspot mode returns
    /// the cached list, which holds nothing but the hotspot itself. The client
    /// on the hotspot loses the link for about ten seconds; phones rejoin a
    /// known network on their own, and the fresh list is then also in
    /// NetworkManager's cache, so reopening the picker shows it even if this
    /// response never made it back.
    /// </summary>
    /// <param name="cachedOnly">Read what NetworkManager already knows and do
    /// not scan: a scan takes the radio off-channel, which a client on the
    /// hotspot feels.</param>
    public async Task<List<WifiNetwork>> ScanAsync(bool pauseHotspot, CancellationToken ct = default,
            bool cachedOnly = false) {
        if (!NmcliInstalled || !HasWifiInterface) return new();
        string ListArgs(string rescan) =>
            $"-t -f SSID,SIGNAL,SECURITY,IN-USE device wifi list ifname {Shell(WifiInterface!)} --rescan {rescan}";

        (int exitCode, string stdout, string stderr) res;
        if (pauseHotspot && CurrentMode == WifiMode.Hotspot) {
            _logger.LogInformation("NetworkManagerService: pausing the hotspot to scan for networks");
            // The fallback watchdog would otherwise see "hotspot gone, nothing
            // connected" and race us to bring it back mid-scan.
            _suppressFallbackUntil = DateTime.UtcNow.AddSeconds(60);
            try {
                await RunCommandAsync("nmcli", "connection down polaris-hotspot", ct, timeoutMs: 8000);
                await RunCommandAsync("nmcli", $"device wifi rescan ifname {Shell(WifiInterface!)}", ct, timeoutMs: 10000);
                try { await Task.Delay(TimeSpan.FromSeconds(6), ct); } catch (OperationCanceledException) { }
                res = await RunCommandAsync("nmcli", ListArgs("no"), ct, timeoutMs: 15000);
            } finally {
                try { await RunCommandAsync("nmcli", "connection up polaris-hotspot", CancellationToken.None, timeoutMs: 15000); }
                catch (Exception ex) { _logger.LogWarning(ex, "hotspot did not come back after the scan"); }
                try { await RefreshSnapshotAsync(CancellationToken.None); } catch { }
            }
        } else if (cachedOnly) {
            res = await RunCommandAsync("nmcli", ListArgs("no"), ct, timeoutMs: 15000);
        } else {
            res = await RunCommandAsync("nmcli", ListArgs("yes"), ct, timeoutMs: 25000);
            if (res.exitCode != 0) {
                _logger.LogDebug("wifi rescan refused ({Err}); falling back to the cached list",
                    res.stderr.Trim());
                res = await RunCommandAsync("nmcli", ListArgs("auto"), ct, timeoutMs: 15000);
            }
        }

        var byBest = new Dictionary<string, WifiNetwork>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in res.stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            var parts = SplitNmcliTerse(line);
            if (parts.Length < 4) continue;
            var ssid = parts[0];
            if (string.IsNullOrEmpty(ssid)) continue; // hidden networks (--) — skip
            if (CurrentMode == WifiMode.Hotspot
                && ssid.Equals(HotspotSsid, StringComparison.OrdinalIgnoreCase)) {
                continue;   // our own AP, beaconing at us
            }
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sig);
            var sec = parts[2];
            var inUse = parts[3] == "*";
            if (byBest.TryGetValue(ssid, out var prev) && prev.Signal >= sig) continue;
            byBest[ssid] = new WifiNetwork(ssid, sig, sec, inUse);
        }
        return byBest.Values.OrderByDescending(n => n.Signal).ToList();
    }

    // ----- switch (try-and-revert) -----

    /// <summary>Switch the WiFi interface from whatever it is doing
    /// now into Station mode on the named SSID. Try-and-revert: if the
    /// connection does not get a DHCP lease + reachable gateway within
    /// 30 s the previous mode (hotspot if we were one, otherwise no-op)
    /// is restored so the user does not lose access to the Pi when the
    /// password is wrong or the AP is out of range.</summary>
    ///
    /// <para>Every network joined keeps its own NetworkManager profile, with the
    /// password, so it can be joined again without typing it: an empty
    /// <paramref name="password"/> reuses the saved one. A new password replaces
    /// that network's profile and leaves the others alone.</para>
    public async Task<SwitchResult> SwitchToStationAsync(string ssid, string? password, CancellationToken ct = default) {
        if (!IsSupportedOs)      return SwitchResult.Fail("OS not supported");
        if (!NmcliInstalled)     return SwitchResult.Fail("nmcli not installed");
        if (!HasWifiInterface)   return SwitchResult.Fail("No WiFi interface");
        if (string.IsNullOrEmpty(ssid)) return SwitchResult.Fail("SSID is required");

        var saved = await SavedStationConnectionsAsync(ct);
        var known = saved.FirstOrDefault(c => string.Equals(c.Ssid, ssid, StringComparison.Ordinal));
        var reuseSaved = string.IsNullOrEmpty(password);
        if (reuseSaved && string.IsNullOrEmpty(known.Name))
            return SwitchResult.Fail($"'{ssid}' is not a saved network; enter its password.");
        if (!reuseSaved) {
            var v = ValidateSsidPsk(ssid, password!);
            if (v != null) return SwitchResult.Fail(v);
        }

        // Keep the fallback watchdog out of the way: this call can block
        // ~65s (up to 35s connect + 30s lease wait) during which the link
        // legitimately reports Disconnected. The user explicitly asked
        // for station, so do not race them onto the AP.
        _suppressFallbackUntil = DateTime.UtcNow + TimeSpan.FromSeconds(80);
        _disconnectedSince = null;
        HotspotFallbackEngaged = false;
        SetUserChoseHotspot(false);

        var hotspotWasUp = (CurrentMode == WifiMode.Hotspot);

        string conName;
        if (reuseSaved) {
            conName = known.Name;
        } else {
            // One profile per network: replace this network's old one (the
            // password may have changed), keep every other saved network.
            foreach (var c in saved.Where(c => string.Equals(c.Ssid, ssid, StringComparison.Ordinal)))
                await RunCommandAsync("nmcli", $"connection delete {Shell(c.Name)}", ct, timeoutMs: 5000);
            conName = StationProfileName(ssid);

            // autoconnect-priority 10 (vs the hotspot's -10) makes NM prefer
            // this station network whenever it is in range, leaving the AP as
            // the natural fallback when it is not.
            var add = await RunCommandAsync("nmcli",
                $"connection add type wifi ifname {Shell(WifiInterface!)} con-name {Shell(conName)} " +
                $"connection.autoconnect-priority 10 " +
                $"ssid {Shell(ssid)} wifi-sec.key-mgmt wpa-psk wifi-sec.psk {Shell(password!)}",
                ct, timeoutMs: 8000);
            if (add.exitCode != 0) {
                LastError = $"nmcli add failed: {add.stderr.Trim()}";
                return SwitchResult.Fail(LastError);
            }
        }

        // Take the AP down FIRST. One radio cannot beacon its own network and
        // associate with another at the same time, so while polaris-hotspot
        // owns the interface the station activation simply sits there until the
        // timeout below, and that timeout was then reported as a bad password.
        // Field report on an OPi 4 Pro: Medeiros_Plus at 100 percent signal,
        // the right password, every attempt ending in "likely bad password / AP
        // out of range"; with the AP down the same profile associated and had a
        // lease in under two seconds.
        //
        // ScanAsync already knew this (it pauses the AP to see anything at all)
        // and the join path did not. Dropping the AP does disconnect whoever is
        // on it, which includes the operator driving this from the hotspot, but
        // that is what switching to station mode means and the card says so.
        if (hotspotWasUp) {
            _logger.LogInformation(
                "NetworkManagerService: taking the hotspot down so the radio can join '{Ssid}'", ssid);
            await RunCommandAsync("nmcli", "connection down polaris-hotspot", ct, timeoutMs: 10000);
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { }
        }

        var up = await RunCommandAsync("nmcli",
            $"connection up {Shell(conName)}", ct, timeoutMs: 35000);
        if (up.exitCode != 0) {
            var err = up.stderr.Trim();
            // A timeout and a refusal are different failures and the operator
            // acts on them differently: one is "the radio never got anywhere",
            // the other is "the access point said no".
            LastError = err.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                ? $"'{ssid}' did not finish associating within 35s. The network may be out "
                  + "of range, on a band this adapter cannot use, or the password may be wrong."
                : $"nmcli up failed (likely bad password / AP out of range): {err}";
            await RevertToHotspotAsync(hotspotWasUp, conName, ct);
            return SwitchResult.Fail(LastError);
        }

        var leaseOk = await WaitForLeaseAsync(WifiInterface!, TimeSpan.FromSeconds(30), ct);
        if (!leaseOk) {
            LastError = "No DHCP lease within 30s, reverting to hotspot";
            await RevertToHotspotAsync(hotspotWasUp, conName, ct);
            return SwitchResult.Fail(LastError);
        }

        await RefreshSnapshotAsync(ct);
        LastError = null;
        return SwitchResult.Success(CurrentIp);
    }

    /// <summary>Switch the WiFi interface back into Hotspot mode using
    /// the pre-seeded <c>polaris-hotspot</c> connection. No try-and-revert
    /// since AP mode does not need a DHCP lease, the failure mode here is
    /// just "AP failed to start" which we surface to the user.</summary>
    public async Task<SwitchResult> SwitchToHotspotAsync(CancellationToken ct = default) {
        if (!IsSupportedOs)    return SwitchResult.Fail("OS not supported");
        if (!NmcliInstalled)   return SwitchResult.Fail("nmcli not installed");
        if (!HasWifiInterface) return SwitchResult.Fail("No WiFi interface");

        // User asked for the AP explicitly; this is not a fallback, and the
        // rig stays on it until they pick a network again.
        _suppressFallbackUntil = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        _disconnectedSince = null;
        HotspotFallbackEngaged = false;
        SetUserChoseHotspot(true);

        await EnsureHotspotConnectionAsync(ct);
        var up = await RunCommandAsync("nmcli",
            "connection up polaris-hotspot", ct, timeoutMs: 20000);
        if (up.exitCode != 0) {
            LastError = $"nmcli up polaris-hotspot failed: {up.stderr.Trim()}. " +
                $"If the connection does not exist, run /opt/polaris/bin/polaris-wifi-bootstrap.sh as root.";
            return SwitchResult.Fail(LastError);
        }
        await RefreshSnapshotAsync(ct);
        LastError = null;
        return SwitchResult.Success(CurrentIp);
    }

    /// <summary>Update the SSID + password on the polaris-hotspot
    /// connection. Bringing it back up applies the change. Caller is
    /// responsible for warning the user that any device connected to
    /// the old SSID will be disconnected.</summary>
    public async Task<SwitchResult> SetHotspotCredentialsAsync(string ssid, string password, CancellationToken ct = default) {
        if (!IsSupportedOs)    return SwitchResult.Fail("OS not supported");
        if (!NmcliInstalled)   return SwitchResult.Fail("nmcli not installed");
        if (!HasWifiInterface) return SwitchResult.Fail("No WiFi interface");
        var v = ValidateSsidPsk(ssid, password);
        if (v != null) return SwitchResult.Fail(v);

        // Rebouncing the AP drops clients briefly; keep the watchdog out.
        _suppressFallbackUntil = DateTime.UtcNow + TimeSpan.FromSeconds(30);

        var mod = await RunCommandAsync("nmcli",
            $"connection modify polaris-hotspot 802-11-wireless.ssid {Shell(ssid)} " +
            $"wifi-sec.psk {Shell(password)}", ct, timeoutMs: 8000);
        if (mod.exitCode != 0) {
            LastError = $"nmcli modify failed: {mod.stderr.Trim()}";
            return SwitchResult.Fail(LastError);
        }
        HotspotSsid = ssid;

        // Rebounce the connection so the change actually takes effect.
        // Ignore exit code, "Connection successfully activated" sometimes
        // returns non-zero on the first attempt while NM cycles wpa.
        await RunCommandAsync("nmcli", "connection down polaris-hotspot", ct, timeoutMs: 8000);
        await Task.Delay(500, ct);
        var up = await RunCommandAsync("nmcli", "connection up polaris-hotspot", ct, timeoutMs: 15000);
        if (up.exitCode != 0) {
            LastError = $"hotspot restart failed: {up.stderr.Trim()}";
            return SwitchResult.Fail(LastError);
        }
        await RefreshSnapshotAsync(ct);
        LastError = null;
        return SwitchResult.Success(CurrentIp);
    }

    // ----- wired preference: WiFi off while the cable is in -----

    /// <summary>True when the radio is down and it is this policy holding
    /// it down, which is what silences the two AP watchdogs and what the
    /// Settings card explains to the operator.</summary>
    public bool WifiParkedForWired => WifiRadioOff && WifiOffWhenWired && WiredConnected;

    /// <summary>Turn the policy on or off. Acts at once instead of waiting
    /// for the next tick, and turning it off always puts the radio back on
    /// air: the operator ticking the box off wants their WiFi back, and
    /// after that the watchdog stops touching the radio at all.</summary>
    public async Task<SwitchResult> SetWifiOffWhenWiredAsync(bool enabled, CancellationToken ct = default) {
        if (!IsSupportedOs)  return SwitchResult.Fail("OS not supported");
        if (!NmcliInstalled) return SwitchResult.Fail("nmcli not installed");
        _profiles.UpdateSettings(p => p.WifiOffWhenWired = enabled);
        _wiredUpSince = null;
        _wiredHoldLogged = false;
        if (!enabled) {
            await RefreshWiredStateAsync(ct);
            if (WifiRadioOff) {
                var res = await SetWifiRadioAsync(true, ct);
                if (!res) return SwitchResult.Fail(LastError ?? "could not turn the WiFi radio back on");
            }
            await RefreshSnapshotAsync(ct);
            return SwitchResult.Success(CurrentIp);
        }
        await EvaluateWiredPreferenceAsync(ct);
        return SwitchResult.Success(WifiParkedForWired ? WiredIp : CurrentIp);
    }

    /// <summary>Once per snapshot tick: park the radio when the cable has
    /// carried an address for the grace window, and bring it back the
    /// moment the cable stops carrying one. Only ever runs the radio while
    /// the policy is on, so a radio the operator switched off themselves is
    /// left alone.</summary>
    private async Task EvaluateWiredPreferenceAsync(CancellationToken ct) {
        if (!NmcliInstalled || !HasWifiInterface) return;
        if (!WifiOffWhenWired && !WifiRadioOff) {
            // Nothing to watch and nothing parked: skip the two nmcli
            // calls on the overwhelmingly common path.
            _wiredUpSince = null;
            return;
        }
        await RefreshWiredStateAsync(ct);
        var now = DateTime.UtcNow;
        var wiredWithIp = WiredConnected && !string.IsNullOrWhiteSpace(WiredIp);
        if (wiredWithIp) _wiredUpSince ??= now;
        else { _wiredUpSince = null; _wiredHoldLogged = false; }

        if (ShouldUnparkWifi(WifiOffWhenWired, WifiRadioOff, wiredWithIp)) {
            // No grace on the way back: with the cable gone the radio is
            // the only way anyone reaches this host.
            _logger.LogInformation(
                "NetworkManagerService: wired link is gone, turning the WiFi radio back on.");
            if (await SetWifiRadioAsync(true, ct)) await RefreshSnapshotAsync(ct);
            return;
        }

        if (!ShouldParkWifiForWired(WifiOffWhenWired, WifiRadioOff, wiredWithIp,
                _wiredUpSince, now, _wiredGrace, _suppressFallbackUntil))
            return;

        // Never cut the people who are on the AP right now. The cable is a
        // path for the host, not for the tablet associated with our hotspot.
        if (CurrentMode == WifiMode.Hotspot && await ApHasAssociatedClientsAsync(ct)) {
            if (!_wiredHoldLogged) {
                _logger.LogInformation(
                    "NetworkManagerService: wired link is up but the hotspot still has clients, " +
                    "keeping the radio on.");
                _wiredHoldLogged = true;
            }
            return;
        }

        _logger.LogInformation(
            "NetworkManagerService: wired link {Iface} has carried {Ip} for {Sec:n0}s, " +
            "turning the WiFi radio off (WifiOffWhenWired).",
            WiredInterface, WiredIp, (now - _wiredUpSince!.Value).TotalSeconds);
        if (await SetWifiRadioAsync(false, ct)) {
            HotspotFallbackEngaged = false;
            _disconnectedSince = null;
            await RefreshSnapshotAsync(ct);
        }
    }

    /// <summary>nmcli radio on/off, with the result folded into
    /// <see cref="WifiRadioOff"/> so the next decision reads the state we
    /// actually achieved rather than the one we asked for.</summary>
    private async Task<bool> SetWifiRadioAsync(bool on, CancellationToken ct) {
        var res = await RunCommandAsync("nmcli", on ? "radio wifi on" : "radio wifi off",
            ct, timeoutMs: 10000);
        if (res.exitCode != 0) {
            LastError = $"nmcli radio wifi {(on ? "on" : "off")} failed: {res.stderr.Trim()}";
            _logger.LogWarning("NetworkManagerService: {Err}", LastError);
            return false;
        }
        WifiRadioOff = !on;
        if (on) LastError = null;
        return true;
    }

    /// <summary>Read the radio switch and the wired link. Two cheap nmcli
    /// calls plus one for the address, run only when the policy is on or
    /// something is parked.</summary>
    private async Task RefreshWiredStateAsync(CancellationToken ct) {
        try {
            var radio = await RunCommandAsync("nmcli", "radio wifi", ct, timeoutMs: 5000);
            WifiRadioOff = ParseRadioDisabled(radio.stdout);
        } catch (Exception ex) {
            _logger.LogDebug(ex, "wifi radio state read failed");
        }
        try {
            var dev = await RunCommandAsync("nmcli", "-t -f DEVICE,TYPE,STATE device status", ct);
            WiredInterface = ParseConnectedWiredInterface(dev.stdout);
            WiredConnected = WiredInterface != null;
            if (!WiredConnected) { WiredIp = null; return; }
            var ip = await RunCommandAsync("nmcli",
                $"-t -f IP4.ADDRESS device show {Shell(WiredInterface!)}", ct);
            WiredIp = ParseFirstIp4(ip.stdout);
        } catch (Exception ex) {
            _logger.LogDebug(ex, "wired link state read failed");
        }
    }

    /// <summary>"enabled" / "disabled" from <c>nmcli radio wifi</c>. Anything
    /// unrecognised counts as enabled: never report a radio as off on a
    /// parse miss, or the watchdog would keep switching a live radio on.</summary>
    internal static bool ParseRadioDisabled(string nmcliStdout)
        => nmcliStdout.Trim().StartsWith("disabled", StringComparison.OrdinalIgnoreCase);

    /// <summary>First wired device NetworkManager calls connected, from
    /// <c>nmcli -t -f DEVICE,TYPE,STATE device status</c>. Types beyond plain
    /// ethernet ("gsm", "wifi", "loopback", bridges) are ignored; a cable
    /// that is merely plugged in but never got past "connecting" does not
    /// count, because it is not a path to anywhere yet.</summary>
    internal static string? ParseConnectedWiredInterface(string nmcliStdout) {
        foreach (var line in nmcliStdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            var parts = SplitNmcliTerse(line);
            if (parts.Length < 3) continue;
            if (!parts[1].Equals("ethernet", StringComparison.OrdinalIgnoreCase)) continue;
            if (!parts[2].Equals("connected", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(parts[0])) continue;
            return parts[0];
        }
        return null;
    }

    /// <summary>Pure gate for parking the radio, so the timing rule is
    /// testable without nmcli. Park only when the policy is on, the radio is
    /// still up, the cable holds an address, no manual switch is in flight,
    /// and that address has held for the grace window.</summary>
    internal static bool ShouldParkWifiForWired(
            bool enabled, bool radioOff, bool wiredWithIp,
            DateTime? wiredUpSince, DateTime now, TimeSpan grace, DateTime suppressUntil) {
        if (!enabled) return false;
        if (radioOff) return false;
        if (!wiredWithIp) return false;
        if (now < suppressUntil) return false;
        if (wiredUpSince == null) return false;
        return now - wiredUpSince.Value >= grace;
    }

    /// <summary>Pure gate for the way back. Only unpark a radio while the
    /// policy owns it: a radio the operator switched off with the policy
    /// disabled is theirs, not ours.</summary>
    internal static bool ShouldUnparkWifi(bool enabled, bool radioOff, bool wiredWithIp)
        => enabled && radioOff && !wiredWithIp;

    // ----- auto hotspot fallback watchdog -----

    /// <summary>Called once per snapshot tick. When WiFi has been
    /// disconnected (no station associated, AP not up) for longer than
    /// the grace window, brings the <c>polaris-hotspot</c> AP up so the
    /// rig stays reachable without an ethernet cable. This is the path
    /// that recovers a Pi configured for the user's home network after
    /// it is carried somewhere that network is out of range: the saved
    /// station profile never associates, and nothing else would bring
    /// the AP up on its own.</summary>
    private async Task EvaluateHotspotFallbackAsync(CancellationToken ct) {
        if (!AutoHotspotFallback || !NmcliInstalled || !HasWifiInterface) return;
        // The radio is off on purpose while the cable is in. "No WiFi" is
        // the intended state then, not an outage to rescue.
        if (WifiParkedForWired) { _disconnectedSince = null; return; }
        var now = DateTime.UtcNow;

        // Connected (station link or AP serving clients) => healthy.
        if (CurrentMode == WifiMode.Station || CurrentMode == WifiMode.Hotspot) {
            _disconnectedSince = null;
            // A real station reconnect means the fallback is no longer in
            // effect; if WE put the AP up, leave the flag set so the UI
            // can still explain it until the user reconnects to a network.
            if (CurrentMode == WifiMode.Station) HotspotFallbackEngaged = false;
            return;
        }

        // Disconnected / Unknown: open (or continue) the grace timer.
        _disconnectedSince ??= now;

        if (!ShouldEngageHotspotFallback(CurrentMode, _disconnectedSince, now,
                _fallbackGrace, AutoHotspotFallback, _suppressFallbackUntil))
            return;

        _logger.LogWarning(
            "NetworkManagerService: no WiFi for {Sec:n0}s (no saved network in range). " +
            "Starting polaris-hotspot so the rig stays reachable.",
            (now - _disconnectedSince.Value).TotalSeconds);

        var ok = await EnsureAndStartHotspotAsync(ct);
        if (ok) {
            HotspotFallbackEngaged = true;
            _disconnectedSince = null;
            await RefreshSnapshotAsync(ct);
        } else {
            // Bringing the AP up failed; back off a full grace window
            // instead of hammering nmcli every 5 s.
            _disconnectedSince = now;
        }
    }

    /// <summary>Pure decision for the watchdog, factored out so it can be
    /// unit-tested without nmcli. Engage the AP fallback only when it is
    /// enabled, not suppressed by an in-flight manual switch, the link is
    /// genuinely down, and it has stayed down past the grace window.</summary>
    internal static bool ShouldEngageHotspotFallback(
            WifiMode mode, DateTime? disconnectedSince, DateTime now,
            TimeSpan grace, bool enabled, DateTime suppressUntil) {
        if (!enabled) return false;
        if (now < suppressUntil) return false;
        if (mode == WifiMode.Station || mode == WifiMode.Hotspot) return false;
        if (disconnectedSince == null) return false;
        return now - disconnectedSince.Value >= grace;
    }

    /// <summary>Ensures the <c>polaris-hotspot</c> connection exists
    /// (recreating it if the .deb bootstrap never ran), then brings it
    /// up. Returns true only when nmcli reports the AP activated.</summary>
    private async Task<bool> EnsureAndStartHotspotAsync(CancellationToken ct) {
        // The adapter chosen for the hotspot may have gone since startup (a USB
        // antenna unplugged, or never powered at boot): find the radio that is
        // there and move the hotspot onto it before bringing it up.
        await DetectWifiInterfaceAsync(ct);
        await EnsureHotspotConnectionAsync(ct);
        var up = await RunCommandAsync("nmcli", "connection up polaris-hotspot", ct, timeoutMs: 20000);
        if (up.exitCode != 0) {
            LastError = $"auto hotspot fallback failed: {up.stderr.Trim()}";
            _logger.LogWarning("NetworkManagerService: {Err}", LastError);
            return false;
        }
        return true;
    }

    /// <summary>Points the hotspot and the saved networks at <paramref name="iface"/>
    /// when they are pinned to a different adapter. Choosing an external USB
    /// adapter pins them all to it; when that adapter was missing at boot (on
    /// an SV241-powered rig it came up late), the home network could not
    /// autoconnect and the fallback failed with "No suitable device found ...
    /// mismatching interface name", leaving the rig with no network although
    /// the onboard radio was free. The saved adapter choice is not touched, so
    /// once the adapter is back the next detection moves them back to it.</summary>
    private async Task RepinConnectionsAsync(string iface, CancellationToken ct) {
        try {
            var names = new List<string> { "polaris-hotspot" };
            names.AddRange((await SavedStationConnectionsAsync(ct)).Select(s => s.Name));
            foreach (var name in names) {
                var cur = await RunCommandAsync("nmcli",
                    $"-g connection.interface-name connection show {Shell(name)}", ct, timeoutMs: 5000);
                if (cur.exitCode != 0 || !NeedsRepin(cur.stdout.Trim(), iface)) continue;
                var mod = await RunCommandAsync("nmcli",
                    $"connection modify {Shell(name)} connection.interface-name {Shell(iface)}", ct, timeoutMs: 5000);
                if (mod.exitCode == 0)
                    _logger.LogInformation("NetworkManagerService: {Conn} moved from {Old} to {New}",
                        name, cur.stdout.Trim(), iface);
                else
                    _logger.LogWarning("NetworkManagerService: moving {Conn} to {New} failed: {Err}",
                        name, iface, mod.stderr.Trim());
            }
        } catch (Exception ex) {
            _logger.LogDebug(ex, "RepinConnectionsAsync failed");
        }
    }

    /// <summary>A connection pinned to an adapter other than the one in use.
    /// An unpinned connection already follows whichever radio there is.</summary>
    internal static bool NeedsRepin(string pinned, string iface)
        => !string.IsNullOrWhiteSpace(pinned) && !string.Equals(pinned.Trim(), iface, StringComparison.OrdinalIgnoreCase);

    /// <summary>Creates the <c>polaris-hotspot</c> AP connection if it is
    /// missing, mirroring the .deb bootstrap (2.4 GHz b/g, shared IPv4 so
    /// NM hands clients DHCP+DNS+NAT). No-op when the connection already
    /// exists. Makes the in-app fallback self-sufficient even on a Pi
    /// where the first-boot bootstrap service never ran.</summary>
    private async Task EnsureHotspotConnectionAsync(CancellationToken ct) {
        try {
            var show = await RunCommandAsync("nmcli", "-t -f NAME connection show", ct, timeoutMs: 5000);
            var exists = show.stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => SplitNmcliTerse(l).FirstOrDefault())
                .Any(n => string.Equals(n, "polaris-hotspot", StringComparison.OrdinalIgnoreCase));
            if (exists) return;

            var ssid = HotspotSsid;
            var psk = _hotspotPsk;
            if (ValidateSsidPsk(ssid, psk) != null) { ssid = LegacyHotspotSsid; psk = "polaris1234"; }
            if (ssid == LegacyHotspotSsid)
                ssid = SuffixedSsid(LegacyHotspotSsid, await ReadMacAsync(WifiInterface!, ct));
            HotspotSsid = ssid;

            _logger.LogInformation(
                "NetworkManagerService: polaris-hotspot connection missing, recreating it (SSID {Ssid})", ssid);
            var add = await RunCommandAsync("nmcli",
                $"connection add type wifi ifname {Shell(WifiInterface!)} con-name polaris-hotspot " +
                $"autoconnect no ssid {Shell(ssid)} " +
                $"802-11-wireless.mode ap 802-11-wireless.band bg " +
                $"ipv4.method shared ipv6.method ignore " +
                $"wifi-sec.key-mgmt wpa-psk wifi-sec.psk {Shell(psk)}",
                ct, timeoutMs: 8000);
            if (add.exitCode != 0)
                _logger.LogWarning("NetworkManagerService: failed to recreate polaris-hotspot: {Err}", add.stderr.Trim());
        } catch (Exception ex) {
            _logger.LogDebug(ex, "EnsureHotspotConnectionAsync failed");
        }
    }

    private async Task RevertToHotspotAsync(bool hotspotWasUp, string stationConn, CancellationToken ct) {
        try {
            await RunCommandAsync("nmcli", $"connection down {Shell(stationConn)}", ct, timeoutMs: 5000);
        } catch { }
        if (hotspotWasUp) {
            try {
                await RunCommandAsync("nmcli", "connection up polaris-hotspot", ct, timeoutMs: 15000);
            } catch { }
        }
        await RefreshSnapshotAsync(ct);
    }

    /// <summary>True when at least one client is associated with our AP.
    /// Uses <c>iw dev &lt;iface&gt; station dump</c>, which prints one
    /// "Station &lt;mac&gt; (on wlanX)" block per associated peer and nothing
    /// on an idle AP. Returns false when iw is unavailable or errors, so
    /// hosts without iw keep the pre-guard behaviour.</summary>
    private async Task<bool> ApHasAssociatedClientsAsync(CancellationToken ct) {
        try {
            var res = await RunCommandAsync("iw",
                $"dev {Shell(WifiInterface!)} station dump", ct, timeoutMs: 4000);
            if (res.exitCode != 0) return false;
            return HasAssociatedStation(res.stdout);
        } catch {
            return false;
        }
    }

    /// <summary>Pure parser for <c>iw ... station dump</c> output, factored
    /// out so the client-detection rule is unit-testable without iw.</summary>
    internal static bool HasAssociatedStation(string iwStationDump) {
        if (string.IsNullOrWhiteSpace(iwStationDump)) return false;
        foreach (var line in iwStationDump.Split('\n')) {
            if (line.TrimStart().StartsWith("Station ", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Pure gate for the station-reconnect watchdog, factored out so
    /// the timing/state decision is unit-testable without nmcli. Attempt a
    /// reconnect only when the feature is enabled, the AP is up as an auto
    /// fallback (not a user choice), no manual switch is mid-flight, and the
    /// retry cadence has elapsed.</summary>
    internal static bool ShouldAttemptStationReconnect(
            bool enabled, bool hotspotFallbackEngaged, WifiMode mode,
            DateTime now, DateTime lastRetryAt, TimeSpan retryGrace, DateTime suppressUntil) {
        if (!enabled) return false;
        if (!hotspotFallbackEngaged) return false;
        if (mode != WifiMode.Hotspot) return false;
        if (now < suppressUntil) return false;
        return now - lastRetryAt >= retryGrace;
    }

    /// <summary>Is the running hotspot a fallback, to be left as soon as a saved
    /// network returns? Yes unless the operator chose it. The watchdog's own
    /// flag is not enough: NetworkManager brings the AP up by itself (the
    /// bootstrap profile autoconnects at a lower priority than any saved
    /// network), usually seconds after the router goes away and long before
    /// the watchdog would, and a rig whose router lost power stayed on its
    /// hotspot for good once the router was back (field, 2026-10-10).</summary>
    internal static bool HotspotIsFallback(bool fallbackEngaged, bool userChoseHotspot)
        => fallbackEngaged || !userChoseHotspot;

    /// <summary>The NetworkManager profile name for a joined network: one per
    /// SSID, so joining another network keeps this one's password.</summary>
    internal static string StationProfileName(string ssid) => "polaris-wifi-" + ssid;

    // ----- auto station reconnect watchdog (hotspot -> station) -----

    /// <summary>Symmetric partner to <see cref="EvaluateHotspotFallbackAsync"/>.
    /// The hotspot watchdog only ever drives Disconnected -&gt; AP; once the AP
    /// is up, NetworkManager treats the device as connected and will not
    /// preempt it to join a station that reappears later. So when the AP is up
    /// ONLY as an auto-fallback (<see cref="HotspotFallbackEngaged"/>), keep
    /// watching for a saved station network to come back into range and hand
    /// the rig back to it. Gated to auto-fallback so it never fights a user who
    /// deliberately chose the hotspot. Single-radio safe: only blips the AP
    /// when a saved SSID is actually visible, and restores the AP on failure
    /// via the same try-and-revert as the manual switch.</summary>
    private async Task EvaluateStationReconnectAsync(CancellationToken ct) {
        if (!NmcliInstalled || !HasWifiInterface) return;
        if (WifiParkedForWired) return;   // radio is off for the cable
        var now = DateTime.UtcNow;
        if (!ShouldAttemptStationReconnect(_stationAutoReconnect,
                HotspotIsFallback(HotspotFallbackEngaged, UserChoseHotspot),
                CurrentMode, now, _lastStationRetryAt, _stationRetryGrace, _suppressFallbackUntil))
            return;
        _lastStationRetryAt = now;

        // Networks we could return to: any saved wifi connection that is not
        // our own AP, most recently used first. Covers the networks the UI
        // joined and a home network NetworkManager saved on its own.
        var candidates = await SavedStationConnectionsAsync(ct);
        if (candidates.Count == 0) return;   // a hotspot-only rig: nothing to go back to

        // A hotspot nobody chose, with a network to go back to, is a fallback
        // whoever started it; say so on the card.
        if (!HotspotFallbackEngaged) {
            HotspotFallbackEngaged = true;
            _logger.LogInformation(
                "NetworkManagerService: on the hotspot without having chosen it; watching for a saved network to return.");
        }

        // Somebody on the hotspot (often the operator's own tablet, which joins
        // it as soon as the router goes) must not be knocked off just so the
        // rig can look around: read the cached scan, and force a real one only
        // every fifth round. When a saved network IS back, leaving is right
        // even with clients: they go back to the router too. This used to skip
        // the whole check while a client was attached, so a tablet on the
        // hotspot kept the rig there indefinitely.
        var clients = await ApHasAssociatedClientsAsync(ct);
        List<WifiNetwork> visible;
        if (clients) {
            visible = ++_clientHoldRounds % 5 == 0
                ? await ScanAsync(ct)
                : await ScanAsync(false, ct, cachedOnly: true);
        } else {
            _clientHoldRounds = 0;
            visible = await ScanAsync(ct);
        }

        var visibleSsids = new HashSet<string>(visible.Select(n => n.Ssid), StringComparer.Ordinal);
        var match = candidates.FirstOrDefault(c => visibleSsids.Contains(c.Ssid));
        if (!string.IsNullOrEmpty(match.Name)) {
            _noMatchStreak = 0;
            _logger.LogInformation(
                "NetworkManagerService: saved station '{Ssid}' back in range, handing the rig back from hotspot.",
                match.Ssid);
            await TryReactivateStationAsync(match.Name, ct);
            return;
        }

        // No saved network in sight. It may really be gone, or the adapter
        // would not scan while hosting the AP and gave back an empty or stale
        // list (a stale list used to block the blind try for good). Every few
        // rounds, try the network used last anyway; never under a client.
        if (clients) return;
        if (++_noMatchStreak >= (visible.Count == 0 ? 3 : 5)) {
            _noMatchStreak = 0;
            var target = candidates[0];
            _logger.LogInformation(
                "NetworkManagerService: saved station '{Ssid}' not in the scan; trying it blind in case the scan was stale.",
                target.Ssid);
            await TryReactivateStationAsync(target.Name, ct);
        }
    }

    /// <summary>Bring a saved station connection up with the same try-and-
    /// revert net as the manual switch: if it does not get a DHCP lease + a
    /// reachable gateway within 30 s, restore the hotspot so the rig never
    /// goes dark. On a single-radio adapter raising the station drops the AP,
    /// so treat the AP as "was up" and restore it on any failure.</summary>
    private async Task TryReactivateStationAsync(string connName, CancellationToken ct) {
        // Keep the hotspot fallback watchdog out while we blip the radio.
        _suppressFallbackUntil = DateTime.UtcNow + TimeSpan.FromSeconds(80);
        // The AP goes down FIRST, as in the manual switch: one radio cannot
        // beacon its own network and associate with another, so with the AP
        // still up the activation just sat there until it timed out.
        if (CurrentMode == WifiMode.Hotspot) {
            await RunCommandAsync("nmcli", "connection down polaris-hotspot", ct, timeoutMs: 10000);
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { }
        }
        var up = await RunCommandAsync("nmcli",
            $"connection up {Shell(connName)}", ct, timeoutMs: 35000);
        if (up.exitCode != 0) {
            _logger.LogDebug("station reactivate up failed ({Err}); restoring hotspot", up.stderr.Trim());
            await RevertToHotspotAsync(true, connName, ct);
            return;
        }
        if (!await WaitForLeaseAsync(WifiInterface!, TimeSpan.FromSeconds(30), ct)) {
            _logger.LogDebug("station reactivate got no lease in 30s; restoring hotspot");
            await RevertToHotspotAsync(true, connName, ct);
            return;
        }
        // Success: we're on the station now. The next snapshot sets
        // CurrentMode=Station and clears the fallback flag.
        HotspotFallbackEngaged = false;
        LastError = null;
        await RefreshSnapshotAsync(ct);
        _logger.LogInformation(
            "NetworkManagerService: reconnected to saved station '{Conn}' ({Ip}); hotspot stood down.",
            connName, CurrentIp);
    }

    /// <summary>Saved NetworkManager wifi connections the rig could return to,
    /// excluding our own AP (mode=ap) and any without an SSID. Each entry is
    /// the con-name plus the SSID it joins, so the reconnect watchdog can
    /// match a saved connection against what is currently in range.</summary>
    internal readonly record struct SavedStation(string Name, string Ssid, long LastUsed);

    private async Task<List<SavedStation>> SavedStationConnectionsAsync(CancellationToken ct) {
        var result = new List<SavedStation>();
        try {
            var show = await RunCommandAsync("nmcli", "-t -f NAME,TYPE,TIMESTAMP connection show", ct, timeoutMs: 5000);
            foreach (var line in show.stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
                var parts = SplitNmcliTerse(line);
                if (parts.Length < 2) continue;
                var name = parts[0];
                var type = parts[1];
                long.TryParse(parts.Length > 2 ? parts[2] : "0", NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var lastUsed);
                if (!type.Contains("wireless", StringComparison.OrdinalIgnoreCase)
                    && !type.Equals("wifi", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(name, "polaris-hotspot", StringComparison.OrdinalIgnoreCase)) continue;

                var det = await RunCommandAsync("nmcli",
                    $"-t -f 802-11-wireless.ssid,802-11-wireless.mode connection show {Shell(name)}",
                    ct, timeoutMs: 5000);
                string ssid = ""; var isAp = false;
                foreach (var dl in det.stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
                    var kv = SplitNmcliTerse(dl);
                    if (kv.Length < 1) continue;
                    var val = kv.Length > 1 ? kv[1] : "";
                    if (kv[0].EndsWith("ssid", StringComparison.OrdinalIgnoreCase)) ssid = val;
                    else if (kv[0].EndsWith("mode", StringComparison.OrdinalIgnoreCase)
                             && val.Equals("ap", StringComparison.OrdinalIgnoreCase)) isAp = true;
                }
                if (!isAp && !string.IsNullOrEmpty(ssid)) result.Add(new SavedStation(name, ssid, lastUsed));
            }
        } catch (Exception ex) {
            _logger.LogDebug(ex, "SavedStationConnectionsAsync failed");
        }
        return result.OrderByDescending(s => s.LastUsed).ToList();
    }

    /// <summary>A saved network, as the card lists it.</summary>
    public record SavedWifiNetwork(string Name, string Ssid, DateTime? LastUsedUtc, bool Active);

    /// <summary>The WiFi networks this host can rejoin without a password,
    /// most recently used first.</summary>
    public async Task<List<SavedWifiNetwork>> GetSavedNetworksAsync(CancellationToken ct = default) {
        if (!NmcliInstalled || !HasWifiInterface) return new();
        return (await SavedStationConnectionsAsync(ct)).Select(s => new SavedWifiNetwork(
            s.Name, s.Ssid,
            s.LastUsed > 0 ? DateTimeOffset.FromUnixTimeSeconds(s.LastUsed).UtcDateTime : null,
            CurrentMode == WifiMode.Station && string.Equals(CurrentSsid, s.Ssid, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>Forget a saved network (its profile and password). Only saved
    /// station networks qualify, never the hotspot.</summary>
    public async Task<SwitchResult> ForgetNetworkAsync(string name, CancellationToken ct = default) {
        if (!NmcliInstalled || !HasWifiInterface) return SwitchResult.Fail("WiFi management not available");
        var saved = await SavedStationConnectionsAsync(ct);
        if (!saved.Any(s => string.Equals(s.Name, name, StringComparison.Ordinal)))
            return SwitchResult.Fail("Not a saved WiFi network");
        var del = await RunCommandAsync("nmcli", $"connection delete {Shell(name)}", ct, timeoutMs: 8000);
        if (del.exitCode != 0) return SwitchResult.Fail($"nmcli delete failed: {del.stderr.Trim()}");
        await RefreshSnapshotAsync(ct);
        return SwitchResult.Success(CurrentIp);
    }

    /// <summary>Polls nmcli for an IPv4 address on the iface, plus a
    /// ping against the inferred default gateway. Both have to succeed
    /// for the switch to count as a success, an IP without a reachable
    /// gateway means we got a lease from a router that has not figured
    /// out it is now our default route yet, or the AP gave us a bogus
    /// lease.</summary>
    internal async Task<bool> WaitForLeaseAsync(string iface, TimeSpan timeout, CancellationToken ct) {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested) {
            try {
                var ip = await RunCommandAsync("nmcli",
                    $"-t -f IP4.ADDRESS,IP4.GATEWAY device show {Shell(iface)}", ct, timeoutMs: 3000);
                var addr = ParseFirstIp4(ip.stdout);
                var gw = ParseGateway(ip.stdout);
                if (addr != null && gw != null) {
                    (int exitCode, string stdout, string stderr) p;
                    try {
                        p = await RunCommandAsync("ping", $"-c 1 -W 2 {gw}", ct, timeoutMs: 4000);
                    } catch (Exception ex) when (ex is not OperationCanceledException) {
                        // ping is not installed: the lease and the gateway are all
                        // there is to go on.
                        p = (127, "", ex.Message);
                    }
                    var probe = ClassifyGatewayPing(p.exitCode, p.stderr);
                    if (probe == GatewayProbe.Reachable) return true;
                    if (probe == GatewayProbe.PingUnavailable) {
                        // An address and a gateway from DHCP are the lease. If ping
                        // cannot run as this user, waiting for a reply only undoes a
                        // working connection 30 s later: on an image whose ping had
                        // lost cap_net_raw, every return to a saved network was
                        // reverted to the hotspot, about every 85 s.
                        _logger.LogWarning(
                            "NetworkManagerService: ping cannot run here ({Err}); accepting the lease on {Iface} " +
                            "({Addr}, gateway {Gw}) without checking that the gateway answers.",
                            p.stderr.Trim(), iface, addr, gw);
                        return true;
                    }
                }
            } catch { }
            try { await Task.Delay(1500, ct); }
            catch (TaskCanceledException) { return false; }
        }
        return false;
    }

    internal enum GatewayProbe { Reachable, NoReply, PingUnavailable }

    /// <summary>What one <c>ping -c 1 -W 2 &lt;gateway&gt;</c> said. iputils exits
    /// 0 on a reply, 1 when none came, and 2 on any other error; an exit of 2
    /// whose message is about the socket or its permission means ping could not
    /// send at all (no cap_net_raw and unprivileged ICMP turned off), which says
    /// nothing about the gateway. 127 is "not installed". A timeout of the
    /// process (-1) counts as no reply.</summary>
    internal static GatewayProbe ClassifyGatewayPing(int exitCode, string? stderr) {
        if (exitCode == 0) return GatewayProbe.Reachable;
        if (exitCode == 127) return GatewayProbe.PingUnavailable;
        var err = stderr ?? "";
        if (exitCode == 2
            && (err.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)
                || err.Contains("cap_net_raw", StringComparison.OrdinalIgnoreCase)
                || err.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)))
            return GatewayProbe.PingUnavailable;
        return GatewayProbe.NoReply;
    }

    internal static string? ParseGateway(string nmcliStdout) {
        foreach (var line in nmcliStdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            // "IP4.GATEWAY:10.42.0.1" or "IP4.GATEWAY:--"
            if (!line.StartsWith("IP4.GATEWAY", StringComparison.OrdinalIgnoreCase)) continue;
            var idx = line.IndexOf(':');
            if (idx < 0) continue;
            var val = line[(idx + 1)..].Trim();
            if (val.Length == 0 || val == "--") return null;
            return val;
        }
        return null;
    }

    /// <summary>WPA2-PSK requires 8-63 ASCII chars. SSID per IEEE 802.11
    /// must be 1-32 octets. Reject early with a friendly message instead
    /// of letting nmcli fail mid-pipeline.</summary>
    internal static string? ValidateSsidPsk(string ssid, string psk) {
        if (string.IsNullOrEmpty(ssid)) return "SSID is required";
        if (ssid.Length > 32)            return "SSID must be 32 characters or fewer";
        if (psk == null || psk.Length < 8 || psk.Length > 63)
            return "WiFi password must be 8 to 63 characters (WPA2 requirement)";
        return null;
    }

    // ----- helpers -----

    /// <summary>Wraps an argument that may contain spaces in double
    /// quotes for inclusion in an nmcli command line. Throws on
    /// embedded quotes, never silently strips them, so a malicious
    /// SSID/PSK cannot smuggle extra args.</summary>
    private static string Shell(string s) {
        if (s.Contains('"') || s.Contains('\\') || s.Contains('`') || s.Contains('$'))
            throw new ArgumentException($"argument contains shell-significant character: {s}");
        return s.Contains(' ') ? "\"" + s + "\"" : s;
    }

    /// <summary>Splits an nmcli terse-mode line on unescaped ':'. nmcli
    /// terse output escapes literal ':' as '\:' inside field values, so
    /// a naive String.Split mis-aligns columns when an SSID contains a
    /// colon. Walks the string preserving backslash-escapes.</summary>
    internal static string[] SplitNmcliTerse(string line) {
        var fields = new List<string>();
        var sb = new StringBuilder();
        for (int i = 0; i < line.Length; i++) {
            var c = line[i];
            if (c == '\\' && i + 1 < line.Length) { sb.Append(line[i + 1]); i++; continue; }
            if (c == ':') { fields.Add(sb.ToString()); sb.Clear(); continue; }
            sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields.ToArray();
    }

    internal static string? ParseFirstIp4(string nmcliStdout) {
        foreach (var line in nmcliStdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            // "IP4.ADDRESS[1]:10.42.0.1/24"
            var idx = line.IndexOf(':');
            if (idx < 0) continue;
            var val = line[(idx + 1)..];
            var slash = val.IndexOf('/');
            if (slash > 0) val = val[..slash];
            val = val.Trim();
            if (val.Count(c => c == '.') == 3) return val;
        }
        return null;
    }

    internal static async Task<(int exitCode, string stdout, string stderr)>
        RunCommandAsync(string file, string args, CancellationToken ct, int timeoutMs = 5000) {
        var psi = new ProcessStartInfo {
            FileName = file,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = new Process { StartInfo = psi };
        p.Start();
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        var waitTask = p.WaitForExitAsync(ct);
        var winner = await Task.WhenAny(waitTask, Task.Delay(timeoutMs, ct));
        if (winner != waitTask) {
            try { p.Kill(true); } catch { }
            return (-1, "", "Process timed out");
        }
        return (p.ExitCode, await stdoutTask, await stderrTask);
    }
}

public enum WifiMode { Unknown, Disconnected, Hotspot, Station, Unsupported }

public record WifiNetwork(string Ssid, int Signal, string Security, bool InUse);

public record SwitchResult(bool Ok, string? Error, string? Ip) {
    public static SwitchResult Success(string? ip) => new(true, null, ip);
    public static SwitchResult Fail(string error) => new(false, error, null);
}

public record NetworkSnapshot(
    bool SupportedOs,
    bool NmcliInstalled,
    bool HasWifi,
    string? WifiInterface,
    WifiMode Mode,
    string? Ssid,
    string? Ip,
    int Signal,
    string HotspotSsid,
    string? LastError,
    string? UnsupportedReason,
    bool AutoHotspotFallback = true,
    bool HotspotFallbackEngaged = false,
    bool WifiOffWhenWired = false,
    bool WifiRadioOff = false,
    bool WifiParkedForWired = false,
    bool Wired = false,
    string? WiredInterface = null,
    string? WiredIp = null);