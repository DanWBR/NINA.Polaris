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
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Makaretu.Dns;
using NINA.Polaris.Endpoints;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Storage;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>Finding SMB servers on the network, and the list of their shares.</summary>
[TestFixture]
public class SmbDiscoveryTests {

    private static byte[] Answer(string instance, string? target, ushort port = 445, string type = "_smb._tcp.local",
                                 bool response = true) {
        var full = instance + "." + type;
        var m = new Message { Id = 7, QR = response };
        m.Answers.Add(new PTRRecord { Name = type, DomainName = full });
        if (target != null)
            m.AdditionalRecords.Add(new SRVRecord { Name = full, Target = target, Port = port });
        return m.ToByteArray();
    }

    [Test]
    public void TheQuestionAsksForSmbServices() {
        var m = new Message();
        m.Read(SmbDiscovery.BuildQuestion());
        Assert.Multiple(() => {
            Assert.That(m.IsQuery, Is.True);
            Assert.That(m.Questions, Has.Count.EqualTo(1));
            Assert.That(m.Questions[0].Name.ToString(), Is.EqualTo("_smb._tcp.local"));
            Assert.That(m.Questions[0].Type, Is.EqualTo(DnsType.PTR));
        });
    }

    [Test]
    public void TheMachineNameComesFromTheSrvRecord() =>
        Assert.That(SmbDiscovery.ServerName(Answer("Files of the house", "JUPITER.local")), Is.EqualTo("JUPITER"));

    [Test]
    public void WithoutAnSrvRecordTheServiceNameIsUsed() =>
        Assert.That(SmbDiscovery.ServerName(Answer("NAS01", null)), Is.EqualTo("NAS01"));

    [Test]
    public void AnswersThatCannotBeUsedAreIgnored() {
        Assert.Multiple(() => {
            Assert.That(SmbDiscovery.ServerName(Answer("TV", "tv.local", type: "_googlecast._tcp.local")), Is.Null, "another service");
            Assert.That(SmbDiscovery.ServerName(Answer("NAS", "nas.local", port: 1445)), Is.Null, "a port Polaris can't use");
            Assert.That(SmbDiscovery.ServerName(Answer("NAS", "nas.local", response: false)), Is.Null, "a question");
            Assert.That(SmbDiscovery.ServerName(new byte[] { 1, 2, 3 }), Is.Null, "too short");
            Assert.That(SmbDiscovery.ServerName(Answer("NAS", "nas.local")[..40]), Is.Null, "cut in the middle");
        });
    }

    [TestCase("192.168.3.170", 24, 253, "192.168.3.1", "192.168.3.254")]
    [TestCase("10.0.5.7", 8, 253, "10.0.5.1", "10.0.5.254")]     // a large network: only the part around the host
    [TestCase("192.168.1.130", 25, 125, "192.168.1.129", "192.168.1.254")]
    [TestCase("200.255.255.9", 24, 253, "200.255.255.1", "200.255.255.254")]
    public void TheSearchCoversTheNetworkAroundTheHost(string own, int prefix, int count, string first, string last) {
        var hosts = SmbDiscovery.HostsToTry(IPAddress.Parse(own), prefix).Select(a => a.ToString()).ToList();
        Assert.Multiple(() => {
            Assert.That(hosts, Has.Count.EqualTo(count));
            Assert.That(hosts[0], Is.EqualTo(first));
            Assert.That(hosts[^1], Is.EqualTo(last));
            Assert.That(hosts, Has.No.Member(own));
        });
    }

    [Test]
    public void APointToPointLinkIsNotSearched() =>
        Assert.That(SmbDiscovery.HostsToTry(IPAddress.Parse("100.64.0.1"), 32), Is.Empty);

    [Test]
    public void NamedServersComeFirst_ThenByAddress() {
        var sorted = SmbDiscovery.Sort(new[] {
            new SmbServerFound("192.168.3.100", ""), new SmbServerFound("192.168.3.20", ""),
            new SmbServerFound("192.168.3.9", "nas"), new SmbServerFound("192.168.3.50", "JUPITER"),
        });
        Assert.That(sorted.Select(s => s.Address),
            Is.EqualTo(new[] { "192.168.3.50", "192.168.3.9", "192.168.3.20", "192.168.3.100" }));
    }

    [TestCase(0, 445)]
    [TestCase(1445, 1445)]
    [TestCase(22, 445)]      // left over from SFTP
    [TestCase(139, 445)]     // the NetBIOS transport
    [TestCase(70000, 445)]
    public void ThePortInTheSettingsIsTheOneUsed(int configured, int used) =>
        Assert.That(SmbStorageTarget.PortToUse(configured), Is.EqualTo(used));

    [Test]
    public async Task TheConnectionGoesToTheConfiguredPort() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = Task.Run(async () => { using var c = await listener.AcceptTcpClientAsync(); });
        var cfg = new StorageConfig("smb", "127.0.0.1", port, "Astro", "", "", "", "");
        _ = Task.Run(() => new SmbStorageTarget().TestAsync(cfg, default));
        Assert.That(await Task.WhenAny(accepted, Task.Delay(5000)), Is.SameAs(accepted));
    }

    [Test]
    public void WorkLeftBehindThatFailsLater_IsNotReportedAsACrash() {
        var mine = 0;
        void Count(object? s, UnobservedTaskExceptionEventArgs e) {
            if (e.Exception.InnerExceptions.Any(x => x.Message == "left behind")) mine++;
        }
        TaskScheduler.UnobservedTaskException += Count;
        try {
            LeaveAFailingTask();
            for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            Assert.That(mine, Is.Zero);
        } finally {
            TaskScheduler.UnobservedTaskException -= Count;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeaveAFailingTask() {
        var work = new TaskCompletionSource<int>();
        using var cts = new CancellationTokenSource();
        var waiting = SmbServerMemory.WaitOrLeaveAsync(work.Task, cts.Token);
        cts.Cancel();
        Assert.That(async () => await waiting, Throws.InstanceOf<OperationCanceledException>());
        work.SetException(new InvalidOperationException("left behind"));
    }

    [Test]
    public void HiddenSharesAreLeftOut() =>
        Assert.That(SmbStorageTarget.VisibleShares(new[] { "SSD", "print$", "IPC$", "Astro", "astro", "" }),
            Is.EqualTo(new[] { "Astro", "SSD" }));

    [Test]
    public void TheStoredPasswordOnlyGoesToItsOwnServerAndUser() {
        var p = new UserProfile { StorageKind = "smb", StorageHost = "jupiter", StorageUsername = "polaris", StoragePassword = "x" };
        Assert.Multiple(() => {
            Assert.That(StorageEndpoints.UsesStoredPassword(p, "JUPITER", "polaris"), Is.True);
            Assert.That(StorageEndpoints.UsesStoredPassword(p, "192.168.3.9", "polaris"), Is.False);
            Assert.That(StorageEndpoints.UsesStoredPassword(p, "jupiter", "admin"), Is.False);
            p.StorageKind = "sftp";
            Assert.That(StorageEndpoints.UsesStoredPassword(p, "jupiter", "polaris"), Is.False);
        });
    }
}
