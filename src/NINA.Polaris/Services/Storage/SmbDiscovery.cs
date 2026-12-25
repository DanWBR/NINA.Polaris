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

using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Makaretu.Dns;

namespace NINA.Polaris.Services.Storage;

/// <summary>A file server found on the network. The name is empty when the
/// server doesn't tell it.</summary>
public sealed record SmbServerFound(string Address, string Name);

/// <summary>
/// Looks for SMB servers on the networks this host is on, so that the operator
/// can pick one instead of typing its address.
///
/// <para>Two searches run at the same time, because one alone misses servers.
/// The mDNS question finds the ones that announce themselves (Samba with
/// Avahi, macOS, most NAS boxes) together with their names. Windows doesn't
/// announce shares over mDNS, so Polaris also tries port 445 on each address
/// of the local network. Both only open connections: a login is never
/// attempted here.</para>
/// </summary>
public static class SmbDiscovery {
    internal const string ServiceType = "_smb._tcp.local";
    private const int SmbPort = SmbStorageTarget.DefaultPort;
    private static readonly IPEndPoint MdnsGroup = new(IPAddress.Parse("224.0.0.251"), 5353);

    /// <summary>How long mDNS answers are collected. The question is repeated
    /// in this time, because Wi-Fi drops multicast now and then.</summary>
    private static readonly TimeSpan MdnsWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MdnsRepeat = TimeSpan.FromSeconds(1);
    /// <summary>Longer than one second, so that a lost first packet still gets
    /// its retransmission.</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan NameTimeout = TimeSpan.FromSeconds(3);
    private const int ParallelConnects = 128;

    private static readonly ConcurrentDictionary<string, string> Announced = new();

    /// <summary>The name the server at this address gave over mDNS in an
    /// earlier search, or null.</summary>
    internal static string? AnnouncedName(string address) =>
        Announced.TryGetValue(address, out var n) ? n : null;

    public static async Task<IReadOnlyList<SmbServerFound>> FindAsync(CancellationToken ct) {
        var local = LocalAddresses();
        var own = local.Select(l => l.Address).ToHashSet();

        var mdns = AskMdnsAsync(own, ct);
        var open = SweepAsync(local.SelectMany(l => HostsToTry(l.Address, l.PrefixLength))
            .Where(a => !own.Contains(a)).Distinct().ToList(), ct);
        await Task.WhenAll(mdns, open);

        var names = await mdns;
        foreach (var (address, name) in names) Announced[address.ToString()] = name;

        var addresses = names.Keys.Union(await open).Where(a => !own.Contains(a));
        var found = await Task.WhenAll(addresses.Select(async a => {
            if (names.TryGetValue(a, out var name)) return new SmbServerFound(a.ToString(), name);
            return new SmbServerFound(a.ToString(), await NameAsync(a, ct) ?? "");
        }));
        ct.ThrowIfCancellationRequested();
        return Sort(found);
    }

    /// <summary>Servers with a name first, by name, then the others by address.</summary>
    internal static IReadOnlyList<SmbServerFound> Sort(IEnumerable<SmbServerFound> found) => found
        .OrderBy(f => f.Name.Length == 0)
        .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(f => BitConverter.ToUInt32(IPAddress.Parse(f.Address).GetAddressBytes().Reverse().ToArray()))
        .ToList();

    private static async Task<string?> NameAsync(IPAddress address, CancellationToken ct) {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(NameTimeout);
        try {
            var name = await SmbServerMemory.LearnNameAsync(address.ToString(), cts.Token);
            return name == null ? null : SmbServerMemory.ShortName(name);
        } catch (OperationCanceledException) {
            return null;
        }
    }

    // ---- networks ----

    private static List<(IPAddress Address, int PrefixLength)> LocalAddresses() {
        var list = new List<(IPAddress, int)>();
        try {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (MdnsService.IsVirtualAdapter(nic.Name, nic.Description)) continue;
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address))
                        list.Add((u.Address, u.PrefixLength));
            }
        } catch (NetworkInformationException) {
            // Without the list of networks there isn't anything to search.
        }
        return list;
    }

    /// <summary>The other addresses of the network <paramref name="own"/> is
    /// on. A network larger than 254 addresses is cut to the 254 around this
    /// host, so that the search always ends in seconds.</summary>
    internal static IEnumerable<IPAddress> HostsToTry(IPAddress own, int prefixLength) {
        int prefix = Math.Max(prefixLength, 24);
        if (prefix > 30) yield break;   // a point-to-point link
        var b = own.GetAddressBytes();
        uint me = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        uint mask = uint.MaxValue << (32 - prefix);
        uint first = (me & mask) + 1, last = (me | ~mask) - 1;
        for (uint a = first; a <= last; a++)
            if (a != me)
                yield return new IPAddress(new[] { (byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a });
    }

    private static async Task<IReadOnlyCollection<IPAddress>> SweepAsync(List<IPAddress> addresses, CancellationToken ct) {
        var open = new ConcurrentBag<IPAddress>();
        await Parallel.ForEachAsync(addresses,
            new ParallelOptions { MaxDegreeOfParallelism = ParallelConnects, CancellationToken = ct },
            async (address, token) => {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(ConnectTimeout);
                try {
                    using var tcp = new TcpClient(AddressFamily.InterNetwork);
                    await tcp.ConnectAsync(address, SmbPort, cts.Token);
                    open.Add(address);
                } catch (Exception ex) when (ex is SocketException or OperationCanceledException) {
                    // Closed, or the address isn't in use.
                }
            });
        return open;
    }

    // ---- mDNS ----

    /// <summary>Ask each network who offers SMB. The question goes out from an
    /// ordinary port, so each server answers straight to it (RFC 6762, section
    /// 6.7) and this doesn't compete for port 5353 with Avahi or with the
    /// Polaris announcement.</summary>
    private static async Task<Dictionary<IPAddress, string>> AskMdnsAsync(IEnumerable<IPAddress> own, CancellationToken ct) {
        var answers = await Task.WhenAll(own.Select(a => AskMdnsFromAsync(a, ct)));
        var all = new Dictionary<IPAddress, string>();
        foreach (var (address, name) in answers.SelectMany(a => a)) all.TryAdd(address, name);
        return all;
    }

    private static async Task<Dictionary<IPAddress, string>> AskMdnsFromAsync(IPAddress own, CancellationToken ct) {
        var found = new Dictionary<IPAddress, string>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(MdnsWindow);
        try {
            using var udp = new UdpClient(new IPEndPoint(own, 0));
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, own.GetAddressBytes());
            var question = BuildQuestion();
            var asking = Task.Run(async () => {
                while (true) {
                    await udp.SendAsync(question, MdnsGroup, window.Token);
                    await Task.Delay(MdnsRepeat, window.Token);
                }
            }, window.Token);
            try {
                while (true) {
                    var r = await udp.ReceiveAsync(window.Token);
                    var name = ServerName(r.Buffer);
                    if (name != null) found.TryAdd(r.RemoteEndPoint.Address, name);
                }
            } finally {
                try { await asking; } catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
            }
        } catch (Exception ex) when (ex is OperationCanceledException or SocketException) {
            // The window closed, or this network doesn't carry multicast.
        }
        return found;
    }

    internal static byte[] BuildQuestion() {
        var m = new Message { Id = (ushort)Random.Shared.Next(1, 0xFFFF) };
        m.Questions.Add(new Question { Name = ServiceType, Type = DnsType.PTR });
        return m.ToByteArray();
    }

    /// <summary>The name of the server out of its answer: the machine name in
    /// the SRV record, else the name of the service. Null when the packet isn't
    /// an SMB answer, or when the server uses a port other than 445, because the
    /// list only holds servers on the default port.</summary>
    internal static string? ServerName(byte[] packet) {
        try {
            var m = new Message();
            m.Read(packet);
            if (!m.IsResponse) return null;
            var ptr = m.Answers.OfType<PTRRecord>().FirstOrDefault(p => p.Name == new DomainName(ServiceType));
            if (ptr == null) return null;
            var srv = m.Answers.Concat(m.AdditionalRecords).OfType<SRVRecord>()
                .FirstOrDefault(s => s.Name == ptr.DomainName);
            if (srv != null && srv.Port != SmbPort) return null;
            var labels = (srv?.Target ?? ptr.DomainName).Labels;
            return labels.Count == 0 || labels[0].Length == 0 ? null : labels[0];
        } catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or FormatException
                                        or ArgumentException or NotSupportedException or IndexOutOfRangeException) {
            return null;   // a malformed packet
        }
    }
}
