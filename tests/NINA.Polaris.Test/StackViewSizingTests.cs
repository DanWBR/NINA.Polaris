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
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using K4os.Compression.LZ4;
using Microsoft.Extensions.Logging.Abstractions;
using NINA.Core.Enum;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>
/// The size of the colour live stack on each browser: the largest picture that
/// its connection, its graphics and the memory of the host allow.
/// </summary>
[TestFixture]
public class StackViewSizingTests {
    private const int W = 6248, H = 4176, Standard = 4;   // 26 MP, 1562x1044
    private static readonly long Second = Stopwatch.Frequency;

    private static StreamClientLink Link(double mbps, int factor = 0, int wanted = 0, int device = 16384) {
        var link = new StreamClientLink { Factor = factor, WantedMaxDim = wanted, DeviceMaxDim = device };
        link.Sending(1_000_000, now: Second);
        link.Received(1_000_000, now: Second + (long)(Second * 8 / mbps));
        Assert.That(link.BytesPerSecond!.Value * 8 / 1e6, Is.EqualTo(mbps).Within(mbps * 0.01));
        return link;
    }

    private static StackViewChoice Choose(StreamClientLink link, double? between = 60, long? spare = null)
        => StackViewSizing.Choose(W, H, Standard, link, between, spare);

    // One sub a minute, so a picture may take 5 s to arrive.
    [TestCase(300, 1, "none")]
    [TestCase(100, 2, "network")]
    [TestCase(40, 3, "network")]
    [TestCase(20, 4, "network")]
    [TestCase(12, 5, "network")]
    [TestCase(1, 6, "network")]
    public void ASlowerNetwork_GetsASmallerPicture(double mbps, int factor, string limit)
        => Assert.That(Choose(Link(mbps)), Is.EqualTo(new StackViewChoice(factor, limit)));

    [Test]
    public void BeforeTheFirstReport_ItIsTheStandardPicture()
        => Assert.That(Choose(new StreamClientLink()), Is.EqualTo(new StackViewChoice(Standard, "measuring")));

    [Test]
    public void ShortSubs_LeaveLessTimeForThePicture() {
        Assert.That(Choose(Link(100), between: 60).Factor, Is.EqualTo(2));
        Assert.That(Choose(Link(100), between: 4).Factor, Is.EqualTo(4));
        Assert.That(StackViewSizing.BudgetSeconds(null), Is.EqualTo(1));
        Assert.That(StackViewSizing.BudgetSeconds(8), Is.EqualTo(2));
        Assert.That(StackViewSizing.BudgetSeconds(600), Is.EqualTo(5));
    }

    [TestCase(2048, 3)]
    [TestCase(4096, 2)]
    [TestCase(0, 1)]
    public void PreviewQuality_IsTheUpperLimit(int wanted, int factor)
        => Assert.That(Choose(Link(1000, wanted: wanted)).Factor, Is.EqualTo(factor));

    [Test]
    public void TheDeviceLimit_IsNeverExceeded() {
        Assert.That(Choose(Link(1000, device: 4096)), Is.EqualTo(new StackViewChoice(2, "device")));
        // 4144 is 1% over: fine for a wish, not for a graphics limit.
        Assert.That(StackViewSizing.Choose(4144, 2822, 2, Link(1000, device: 4096), 60, null).Factor, Is.EqualTo(2));
        Assert.That(StackViewSizing.Choose(4144, 2822, 2, Link(1000, wanted: 4096), 60, null).Factor, Is.EqualTo(1));
    }

    [Test]
    public void ABrowserThatDrawsSlowly_GetsASmallerPicture() {
        var link = Link(1000, factor: 2);
        long half = StackViewSizing.Bytes(W, H, 2);
        link.Drawn(half, 260);
        Assert.That(Choose(link).Factor, Is.EqualTo(1), "1 s in proportion, so it is worth a try");
        link.Drawn(half, 1200);
        link.Drawn(half, 1200);
        Assert.That(Choose(link), Is.EqualTo(new StackViewChoice(2, "device")), "4.8 s in proportion");
        link.Drawn(half, 4000);
        Assert.That(Choose(link).Factor, Is.EqualTo(2), "one slow draw may be a busy page");
        link.Drawn(half, 4000);
        Assert.That(Choose(link).Factor, Is.EqualTo(3));
        link.Drawn(StackViewSizing.Bytes(W, H, 3), 100);
        Assert.That(Choose(link).Factor, Is.EqualTo(3), "the size that was too slow isn't tried again");
    }

    [Test]
    public void TheMemoryRule() {
        const long gb = 1L << 30, mb = 1L << 20;
        // Orange Pi 5 Pro, 4 GB, with 1.3 GB available in a session.
        long small = StackViewSizing.MemoryToSpare((long)(3.9 * gb), (long)(1.3 * gb));
        Assert.That(Choose(Link(1000), spare: small), Is.EqualTo(new StackViewChoice(2, "memory")));
        // 12 GB, 8 available.
        long large = StackViewSizing.MemoryToSpare(12 * gb, 8 * gb);
        Assert.That(Choose(Link(1000), spare: large).Factor, Is.EqualTo(1));
        // Sending the whole stack takes about 700 MB, which then isn't free any
        // more: that alone doesn't send it back.
        Assert.That(Choose(Link(1000), spare: 900 * mb).Factor, Is.EqualTo(1));
        Assert.That(Choose(Link(1000, factor: 1), spare: 200 * mb).Factor, Is.EqualTo(1));
        Assert.That(Choose(Link(1000, factor: 1), spare: 100 * mb).Factor, Is.EqualTo(3));
        // The standard copy is made anyway, so memory alone never goes below it.
        Assert.That(Choose(Link(1000), spare: 0), Is.EqualTo(new StackViewChoice(Standard, "memory")));
        Assert.That(StackViewSizing.MemoryToSpare(2 * gb, 400 * mb), Is.Zero);
    }

    [Test]
    public void ASpeedRightAtALimit_DoesNotChangeTheSizeOnEveryFrame() {
        // 1:2 takes 39.1 MB, so 62.6 Mbps is exactly 5 s.
        foreach (var mbps in new[] { 55.0, 62, 63, 70 }) {
            Assert.That(Choose(Link(mbps, factor: 2)).Factor, Is.EqualTo(2), $"{mbps} stays at 1:2");
            Assert.That(Choose(Link(mbps, factor: 3)).Factor, Is.EqualTo(3), $"{mbps} stays at 1:3");
        }
        Assert.That(Choose(Link(45, factor: 2)).Factor, Is.EqualTo(3));
        Assert.That(Choose(Link(85, factor: 3)).Factor, Is.EqualTo(2));
    }

    // ---- measuring ----

    [Test]
    public void TwoFramesOnTheWay_ShareTheLink() {
        var link = new StreamClientLink();
        link.Sending(1_000_000, 1 * Second);
        link.Sending(2_000_000, 1 * Second);
        link.Received(1_000_000, 2 * Second);
        link.Received(2_000_000, 4 * Second);
        Assert.That(link.BytesPerSecond, Is.EqualTo(1_000_000).Within(1));
    }

    [Test]
    public void ASlowdownShowsAtOnce() {
        var link = Link(400);
        link.Sending(1_000_000, 100 * Second);
        link.Received(1_000_000, 101 * Second);     // 8 Mbps
        Assert.That(link.BytesPerSecond * 8 / 1e6, Is.LessThan(16));
    }

    /// <summary>Noise goes out as a single run, anything that compresses is
    /// compressed, and both decode to the same pixels.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public void ThePayloadDecodes_WhetherOrNotItCompresses(bool noise) {
        var px = new ushort[1000 * 701];
        var rnd = new Random(5);
        for (int i = 0; i < px.Length; i++) px[i] = noise ? (ushort)rnd.Next(65536) : (ushort)(1000 + rnd.Next(3) * 4);
        var packed = new ImageBuffer(px, 1000, 701, 16, BayerPatternEnum.None).ToLz4Compressed();
        if (noise) Assert.That(packed[0], Is.EqualTo(0xF0));
        else Assert.That(packed, Has.Length.LessThan(px.Length * 3 / 2));
        var bytes = new byte[px.Length * 2];
        Assert.That(LZ4Codec.Decode(packed.AsSpan(), bytes.AsSpan()), Is.EqualTo(bytes.Length));
        var back = new ushort[px.Length];
        Buffer.BlockCopy(bytes, 0, back, 0, bytes.Length);
        Assert.That(back, Is.EqualTo(px));
    }

    [Test]
    public void ReportsThatMatchNothing_AreIgnored() {
        var link = new StreamClientLink();
        link.Received(1_000_000);
        link.Sending(1000);              // too small to say anything about speed
        link.Received(1000);
        Assert.That(link.BytesPerSecond, Is.Null);
        link.Sending(1_000_000, Second);
        link.Received(999_999, 2 * Second);
        link.Received(1_000_000, 3 * Second);
        Assert.That(link.BytesPerSecond, Is.EqualTo(500_000).Within(1));
        Assert.DoesNotThrow(() => { link.Drawn(1_000_000, double.NaN); link.Drawn(1_000_000, -5); });
        Assert.That(link.DrawsInTime(long.MaxValue / 2), Is.True);
    }

    // ---- the relay ----

    private sealed class RecordingSocket : System.Net.WebSockets.WebSocket {
        public readonly List<(WebSocketMessageType Type, byte[] Data)> Messages = [];
        public int LargestSend;
        private readonly MemoryStream _open = new();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken ct)
            => Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Binary, true));
        public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType t, bool end, CancellationToken ct) {
            lock (Messages) {
                LargestSend = Math.Max(LargestSend, b.Count);
                _open.Write(b);
                if (end) { Messages.Add((t, _open.ToArray())); _open.SetLength(0); }
            }
            return Task.CompletedTask;
        }
        public async Task<List<(WebSocketMessageType Type, byte[] Data)>> WaitFor(int count) {
            for (int i = 0; i < 500; i++) {
                lock (Messages) if (Messages.Count >= count) return [.. Messages];
                await Task.Delay(10);
            }
            Assert.Fail($"{Messages.Count} of {count} messages arrived");
            return [];
        }
    }

    private const int SW = 2400, SH = 1600;
    private static BaseImageData Stack(int f) {
        int w = SW / f, h = SH / f, n = w * h;
        var px = new ushort[n * 3];
        var rnd = new Random(f);
        for (int i = 0; i < px.Length; i++) px[i] = (ushort)rnd.Next(65536);
        return new BaseImageData(px, new ImageProperties {
            Width = w, Height = h, BitDepth = 16, Channels = 3, IsBayered = false, BayerPattern = BayerPatternEnum.None });
    }

    private static (int W, int H, ushort[] Pixels) Decode(byte[] message) {
        int header = BitConverter.ToInt32(message, 0);
        int w = BitConverter.ToInt32(message, 4), h = BitConverter.ToInt32(message, 8);
        var bytes = new byte[BitConverter.ToInt32(message, 20)];
        Assert.That(LZ4Codec.Decode(message.AsSpan(4 + header), bytes.AsSpan()), Is.EqualTo(bytes.Length));
        var px = new ushort[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, px, 0, bytes.Length);
        return (w, h, px);
    }

    [Test]
    public async Task EachBrowserGetsItsOwnSize_AndIsToldWhichOne() {
        var relay = new ImageRelayService(NullLogger<ImageRelayService>.Instance);
        RecordingSocket fast = new(), old = new();
        relay.RegisterClient("fast", fast);
        relay.RegisterClient("old", old);      // a page that doesn't report anything
        var built = new List<int>();
        IImageData standard = Stack(4), whole = Stack(1);
        Task<bool> Relay() => relay.RelayColourStackAsync(standard, () => whole, SW, SH, 4,
            f => { built.Add(f); return f == 1 ? whole : Stack(f); });

        Assert.That(await Relay(), Is.True);
        var first = await fast.WaitFor(2);
        Assert.That(built, Is.Empty, "nothing is known yet, so both get the standard copy");
        var note = JsonDocument.Parse(first[0].Data).RootElement;
        Assert.That(note.GetProperty("type").GetString(), Is.EqualTo("stackView"));
        Assert.That(note.GetProperty("limit").GetString(), Is.EqualTo("measuring"));
        Assert.That(first[1].Type, Is.EqualTo(WebSocketMessageType.Binary));
        await old.WaitFor(2);

        relay.ReportFromClient("fast", first[1].Data.Length, null, null, 0, 16384);
        await Relay();
        var second = await fast.WaitFor(4);
        note = JsonDocument.Parse(second[2].Data).RootElement;
        Assert.That(note.GetProperty("width").GetInt32(), Is.EqualTo(SW));
        Assert.That(note.GetProperty("limit").GetString(), Is.EqualTo("none"));
        var got = Decode(second[3].Data);
        Assert.That((got.W, got.H), Is.EqualTo((SW, SH)));
        Assert.That(got.Pixels, Is.EqualTo(whole.Data), "the pieces make up the whole frame");
        Assert.That((second[3].Data.Length - whole.Data.Length * 2) % 2, Is.Zero, "the browser reads the pixels in place");
        Assert.That(fast.LargestSend, Is.LessThanOrEqualTo(256 * 1024));
        Assert.That(built, Is.EqualTo(new[] { 1 }));

        Assert.That(Decode((await old.WaitFor(4))[3].Data).W, Is.EqualTo(SW / 4));
        Assert.That(relay.LatestImage!.Width, Is.EqualTo(SW / 4), "only the standard copy is kept");
    }

    [Test]
    public async Task WithLittleMemory_TheHostSendsTheStandardCopy() {
        var relay = new ImageRelayService(NullLogger<ImageRelayService>.Instance) { HostMemory = () => (2L << 30, 1L << 28) };
        var socket = new RecordingSocket();
        relay.RegisterClient("a", socket);
        Task Relay() => relay.RelayColourStackAsync(Stack(2), () => null, SW, SH, 2, f => throw new AssertionException($"built 1:{f}"));
        await Relay();
        relay.ReportFromClient("a", (await socket.WaitFor(2))[1].Data.Length, null, null, 0, 16384);
        await Relay();
        var note = JsonDocument.Parse((await socket.WaitFor(4))[2].Data).RootElement;
        Assert.That(note.GetProperty("limit").GetString(), Is.EqualTo("memory"));
    }

    [Test]
    public async Task AStackThatWasResetMeanwhile_SendsNothing() {
        var relay = new ImageRelayService(NullLogger<ImageRelayService>.Instance);
        var socket = new RecordingSocket();
        relay.RegisterClient("a", socket);
        await relay.RelayColourStackAsync(Stack(4), () => null, SW, SH, 4, _ => null);
        relay.ReportFromClient("a", (await socket.WaitFor(2))[1].Data.Length, null, null, 0, 16384);
        await relay.RelayColourStackAsync(Stack(4), () => null, SW, SH, 4, _ => null);
        await Task.Delay(100);
        Assert.That(socket.Messages, Has.Count.EqualTo(2));
    }
}
