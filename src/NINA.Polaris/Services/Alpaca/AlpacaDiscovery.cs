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
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NINA.Polaris.Services.Alpaca;

/// <summary>
/// UDP-broadcast discovery for Alpaca servers on the local subnet.
/// Per the ASCOM Alpaca discovery protocol:
///   client sends "alpacadiscovery1" to UDP port 32227 (broadcast)
///   each server replies with JSON: {"AlpacaPort": 11111}
///
/// We also fetch each respondent's <c>/management/v1/configureddevices</c>
/// so the caller gets a flat list of (host, port, device-type, device-number,
/// device-name, unique-id) tuples ready to display.
/// </summary>
public class AlpacaDiscovery {
    private readonly ILogger<AlpacaDiscovery> _logger;
    private const int DiscoveryPort = 32227;
    private static readonly IPAddress LoopbackBroadcast = IPAddress.Parse("127.255.255.255");
    private const string DiscoveryMessage = "alpacadiscovery1";

    public AlpacaDiscovery(ILogger<AlpacaDiscovery> logger) {
        _logger = logger;
    }

    public async Task<List<AlpacaServer>> DiscoverServersAsync(TimeSpan? timeout = null) {
        var to = timeout ?? TimeSpan.FromSeconds(3);
        var found = new Dictionary<string, AlpacaServer>(); // key: "host:port"

        using var udp = new UdpClient();
        udp.EnableBroadcast = true;
        // Windows: by default a UDP socket that sent to a port nobody is
        // listening on receives an ICMP "port unreachable", which the
        // stack surfaces as WSAECONNRESET (10054) on the NEXT ReceiveAsync.
        // During broadcast discovery that's normal and expected, but it
        // would otherwise abort the receive with a spurious error and a
        // 500. Disable that behaviour (SIO_UDP_CONNRESET = false) so the
        // receive just keeps waiting for real replies.
        try {
            if (OperatingSystem.IsWindows()) {
                const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);
                udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }
        } catch (Exception ex) {
            _logger.LogDebug(ex, "Could not disable SIO_UDP_CONNRESET (non-fatal)");
        }
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        var bytes = Encoding.ASCII.GetBytes(DiscoveryMessage);

        // Send the discovery probe on EVERY usable target, not just
        // 255.255.255.255. The limited broadcast goes out the primary
        // interface only, which on Windows means:
        //   - it reaches LAN-bound Alpaca servers on the same subnet
        //   - it does NOT reach loopback, so an ASCOM Remote Server
        //     running on the SAME machine (very common dev setup) is
        //     invisible to discovery.
        // Fix: enumerate operational IPv4 interfaces + send the
        // directed broadcast to each one's subnet, plus an explicit
        // unicast to 127.0.0.1 so the local Alpaca server gets it
        // even when no real NIC is up (laptop in airplane mode, etc).
        var targets = BuildBroadcastTargets();
        int sent = 0;
        foreach (var ep in targets) {
            try {
                await udp.SendAsync(bytes, ep);
                sent++;
            } catch (Exception ex) {
                _logger.LogDebug(ex, "Alpaca discovery probe to {Ep} failed", ep);
            }
        }
        if (sent == 0) {
            _logger.LogWarning("Alpaca discovery: every broadcast target failed (firewall?)");
            return found.Values.ToList();
        }
        _logger.LogDebug("Alpaca discovery probe sent to {N} target(s)", sent);

        using var cts = new CancellationTokenSource(to);
        try {
            while (!cts.IsCancellationRequested) {
                UdpReceiveResult result;
                try {
                    result = await udp.ReceiveAsync(cts.Token);
                } catch (SocketException ex) {
                    // Defence in depth for platforms where the
                    // SIO_UDP_CONNRESET suppression above isn't available:
                    // a connection-reset from a prior probe is harmless,
                    // keep listening until the discovery timeout.
                    _logger.LogDebug(ex, "Alpaca discovery receive reset (ignored)");
                    continue;
                }
                try {
                    var json = Encoding.ASCII.GetString(result.Buffer);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("AlpacaPort", out var portEl)) {
                        var host = result.RemoteEndPoint.Address.ToString();
                        var port = portEl.GetInt32();
                        var key = $"{host}:{port}";
                        if (!found.ContainsKey(key)) {
                            found[key] = new AlpacaServer { Host = host, Port = port };
                        }
                    }
                } catch (Exception ex) {
                    _logger.LogDebug(ex, "Ignoring malformed Alpaca discovery reply");
                }
            }
        } catch (OperationCanceledException) { /* expected */ }

        // Enrich with /management/v1/configureddevices for each found server
        foreach (var server in found.Values) {
            try {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                var url = $"http://{server.Host}:{server.Port}/management/v1/configureddevices";
                var resp = await http.GetFromJsonAsync<AlpacaResponse<List<AlpacaConfiguredDevice>>>(url);
                if (resp?.Value != null) {
                    server.Devices = resp.Value;
                }
                // Also fetch description
                var descUrl = $"http://{server.Host}:{server.Port}/management/v1/description";
                var desc = await http.GetFromJsonAsync<AlpacaResponse<AlpacaServerDescription>>(descUrl);
                if (desc?.Value != null) {
                    server.ServerName = desc.Value.ServerName;
                    server.Manufacturer = desc.Value.Manufacturer;
                    server.ManufacturerVersion = desc.Value.ManufacturerVersion;
                    server.Location = desc.Value.Location;
                }
            } catch (Exception ex) {
                _logger.LogDebug(ex, "Failed to query {Host}:{Port} for devices", server.Host, server.Port);
            }
        }

        var servers = DeduplicateLocalServers(found.Values, GetOwnIPv4Addresses());
        if (servers.Count != found.Count) {
            _logger.LogDebug("Alpaca discovery merged {N} duplicate local reply(ies)", found.Count - servers.Count);
        }
        _logger.LogInformation("Alpaca discovery found {N} server(s)", servers.Count);
        return servers;
    }

    /// <summary>Collapse replies from the same local server seen on several
    /// interfaces. We probe 127.0.0.1 and every NIC's broadcast, so a server
    /// on this machine that answers every probe shows up once per interface
    /// (lo, eth0, wlan0, ...). The discovery reply carries no server ID, so:
    /// a reply from one of this machine's own addresses is dropped when a
    /// 127.0.0.1 reply on the same port exists, returned devices, and either
    /// reported the same device UniqueIDs or the interface entry returned none
    /// (HTTP failed there). The loopback entry is the one kept.
    ///
    /// Remote hosts are never merged: their UniqueIDs aren't guaranteed to be
    /// unique per unit (SV241's are compiled in), so two physical devices on
    /// different machines could look identical.</summary>
    internal static List<AlpacaServer> DeduplicateLocalServers(
            IEnumerable<AlpacaServer> servers, ISet<IPAddress> ownAddresses) {
        var list = servers.ToList();
        var loopbackByPort = list
            .Where(s => IPAddress.TryParse(s.Host, out var ip) && IPAddress.IsLoopback(ip) && s.Devices.Count > 0)
            .GroupBy(s => s.Port)
            .ToDictionary(g => g.Key, g => g.First());

        return list.Where(s => {
            if (!IPAddress.TryParse(s.Host, out var ip) || IPAddress.IsLoopback(ip)) return true;
            if (!ownAddresses.Contains(ip)) return true;
            if (!loopbackByPort.TryGetValue(s.Port, out var loopback)) return true;
            return s.Devices.Count > 0 && !DeviceIdKey(s).Equals(DeviceIdKey(loopback), StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    private static string DeviceIdKey(AlpacaServer s) =>
        string.Join("|", s.Devices.Select(d => d.UniqueID).OrderBy(id => id, StringComparer.OrdinalIgnoreCase));

    private static HashSet<IPAddress> GetOwnIPv4Addresses() {
        var set = new HashSet<IPAddress>();
        try {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                foreach (var ua in nic.GetIPProperties().UnicastAddresses) {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork) set.Add(ua.Address);
                }
            }
        } catch {
            // Enumeration failure just means no merging; duplicates are harmless.
        }
        return set;
    }

    /// <summary>Enumerate every IPv4 endpoint we should send the
    /// discovery probe to. Always includes:
    ///   - 255.255.255.255 (limited broadcast — main LAN sweep)
    ///   - 127.0.0.1 unicast (local-machine Alpaca server, since
    ///     limited broadcast on Windows doesn't deliver to loopback)
    ///   - 127.255.255.255 loopback broadcast. A unicast to 127.0.0.1
    ///     reaches only ONE of several local servers sharing port
    ///     32227 via SO_REUSEADDR; on Linux the loopback broadcast is
    ///     delivered to all of them, each replying from 127.0.0.1.
    /// Plus one directed broadcast per up + IPv4 interface
    ///   (e.g. 192.168.1.255 for a 192.168.1.0/24 NIC). This catches
    ///   Alpaca servers on the same /24 even when the host has
    ///   multiple NICs and the primary one isn't the right path.
    /// Loopback as a sender doesn't help — we already cover it with
    /// the explicit 127.0.0.1 entry.</summary>
    private static List<IPEndPoint> BuildBroadcastTargets() {
        var targets = new List<IPEndPoint> {
            new(IPAddress.Broadcast, DiscoveryPort),
            new(IPAddress.Loopback, DiscoveryPort),
            // Linux won't forward a datagram sent to a unicast address
            // (127.0.0.1) to multiple services listening on the same
            // port; only one gets it. Broadcasting to 127.255.255.255
            // reaches every local Alpaca server.
            new(LoopbackBroadcast, DiscoveryPort)
        };
        try {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                foreach (var ua in props.UnicastAddresses) {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (ua.IPv4Mask == null) continue;
                    // Compute directed broadcast: (addr | ~mask).
                    var addrBytes = ua.Address.GetAddressBytes();
                    var maskBytes = ua.IPv4Mask.GetAddressBytes();
                    var bcast = new byte[4];
                    for (int i = 0; i < 4; i++) bcast[i] = (byte)(addrBytes[i] | ~maskBytes[i]);
                    var bcastIp = new IPAddress(bcast);
                    // Skip duplicates of 255.255.255.255 (a /0 mask).
                    if (bcastIp.Equals(IPAddress.Broadcast)) continue;
                    targets.Add(new IPEndPoint(bcastIp, DiscoveryPort));
                }
            }
        } catch {
            // Iface enumeration can fail on locked-down systems; we
            // still have the 3 baseline targets above.
        }
        return targets;
    }
}

public class AlpacaServer {
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string? ServerName { get; set; }
    public string? Manufacturer { get; set; }
    public string? ManufacturerVersion { get; set; }
    public string? Location { get; set; }
    public List<AlpacaConfiguredDevice> Devices { get; set; } = new();
}

public class AlpacaConfiguredDevice {
    [JsonPropertyName("DeviceName")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("DeviceType")]
    public string DeviceType { get; set; } = "";

    [JsonPropertyName("DeviceNumber")]
    public int DeviceNumber { get; set; }

    [JsonPropertyName("UniqueID")]
    public string UniqueID { get; set; } = "";
}

public class AlpacaServerDescription {
    [JsonPropertyName("ServerName")]
    public string ServerName { get; set; } = "";

    [JsonPropertyName("Manufacturer")]
    public string Manufacturer { get; set; } = "";

    [JsonPropertyName("ManufacturerVersion")]
    public string ManufacturerVersion { get; set; } = "";

    [JsonPropertyName("Location")]
    public string Location { get; set; } = "";
}