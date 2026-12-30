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

namespace NINA.Polaris.Services;

/// <summary>
/// What is known about one browser on /ws/image-stream: how fast big frames
/// reach it, how long it takes to draw them, and how large a picture it wants.
/// The browser reports all of it; one that doesn't (a page from before this
/// existed) keeps the standard size.
///
/// <para>The clock starts when a frame starts to be sent and stops when the
/// browser says that it has all of it. The duration of the send itself says
/// little: it ends when the last bytes are in a buffer on this side.</para>
/// </summary>
public sealed class StreamClientLink {
    /// <summary>Smaller frames say more about latency than about speed.</summary>
    public const int MinSampleBytes = 500_000;

    private readonly object _gate = new();
    private readonly Queue<(long Bytes, long Started)> _inFlight = new();
    private long _lastArrival;
    private (long Bytes, double Seconds)? _draw, _drawBefore;
    private long _tooSlowToDraw = long.MaxValue;

    /// <summary>Bytes per second, from the mean time a byte took, so a network
    /// that gets slower shows at once and one that gets faster shows over a few
    /// frames. Null until the first report.</summary>
    public double? BytesPerSecond { get; private set; }
    /// <summary>"Preview quality" on that browser: longest side in pixels, 0
    /// for as large as the stack is.</summary>
    public int WantedMaxDim { get; set; }
    /// <summary>The largest side its graphics can hold, 0 when it didn't say.</summary>
    public int DeviceMaxDim { get; set; }
    /// <summary>How much the last stack frame was reduced for it, 0 before the
    /// first.</summary>
    public int Factor { get; set; }

    public void Sending(long bytes, long? now = null) {
        if (bytes < MinSampleBytes) return;
        lock (_gate) {
            while (_inFlight.Count >= 8) _inFlight.Dequeue();
            _inFlight.Enqueue((bytes, now ?? Stopwatch.GetTimestamp()));
        }
    }

    public void SendFailed() { lock (_gate) _inFlight.Clear(); }

    public void Received(long bytes, long? now = null) {
        long t = now ?? Stopwatch.GetTimestamp();
        lock (_gate) {
            // A report that matches nothing on the way is ignored.
            if (!_inFlight.Any(f => f.Bytes == bytes)) return;
            (long Bytes, long Started) frame;
            do { frame = _inFlight.Dequeue(); } while (frame.Bytes != bytes);
            // Two frames on the way at once share the link, so the second one
            // counts from the arrival of the first.
            long from = Math.Max(frame.Started, _lastArrival);
            _lastArrival = t;
            double seconds = Math.Max((t - from) / (double)Stopwatch.Frequency, 0.001);
            double perByte = seconds / bytes;
            BytesPerSecond = 1 / (BytesPerSecond is { } old ? (1 / old + perByte) / 2 : perByte);
        }
    }

    public void Drawn(long bytes, double milliseconds) {
        if (bytes < MinSampleBytes || !(milliseconds >= 0) || milliseconds > 600_000) return;
        lock (_gate) {
            (_drawBefore, _draw) = (_draw, (bytes, milliseconds / 1000));
            // Twice in a row at the same size: a page that was busy with something
            // else for a moment isn't a slow one.
            if (_draw.Value.Seconds > MaxDrawSeconds && _drawBefore is { } b && b.Seconds > MaxDrawSeconds && Same(b.Bytes, bytes))
                _tooSlowToDraw = Math.Min(_tooSlowToDraw, bytes);
        }
    }

    /// <summary>The longest a page may stay busy drawing a stack frame.</summary>
    internal const double MaxDrawSeconds = 2;

    /// <summary>Whether the browser can be given a picture of this size. A size
    /// that took it too long is out until it connects again. A larger one than it
    /// has drawn is worth a try up to twice the limit in proportion,
    /// because much of the work (the histogram, the stretch) doesn't grow with
    /// the picture.</summary>
    public bool DrawsInTime(long bytes) {
        lock (_gate) {
            if (bytes >= _tooSlowToDraw || Same(bytes, _tooSlowToDraw)) return false;
            if (_draw is not { } last || bytes <= last.Bytes || Same(bytes, last.Bytes)) return true;
            double seconds = _drawBefore is { } b && Same(b.Bytes, last.Bytes) ? Math.Min(b.Seconds, last.Seconds) : last.Seconds;
            return seconds * bytes / last.Bytes <= 2 * MaxDrawSeconds;
        }
    }

    private static bool Same(long a, long b) => Math.Abs((double)a / b - 1) < 0.05;
}

/// <summary>The size of the stack picture for one browser, and what kept it
/// from being larger: "none", "quality", "device", "memory", "network" or
/// "measuring" (the speed isn't known yet).</summary>
public readonly record struct StackViewChoice(int Factor, string Limit);

/// <summary>
/// Chooses how much the colour live stack is reduced for a browser. The stack
/// travels as 16-bit RGB, 6 bytes per pixel, so at 26 MP the whole picture is
/// 156 MB and one reduced by 4 is 10 MB.
/// </summary>
public static class StackViewSizing {
    /// <summary>The picture isn't reduced below about this longest side.</summary>
    internal const int SmallestMaxDim = 1000;

    /// <summary>What a picture of some size adds to the peak memory of Polaris,
    /// in times that size: the pixels, the packed copy, and what the ones before
    /// left for the collector. Measured on Linux with 26 MP frames (2026-12-30):
    /// 4.5 times for the whole stack, 3.7 for 1:2.</summary>
    internal const int MemoryPerByte = 5;

    public static long Bytes(int width, int height, int factor)
        => 6L * ((width + factor - 1) / factor) * ((height + factor - 1) / factor);

    /// <summary>How long a picture may take to arrive: a quarter of the time
    /// between two of them, from 1 to 5 seconds.</summary>
    public static double BudgetSeconds(double? secondsBetweenFrames)
        => Math.Clamp((secondsBetweenFrames ?? 0) / 4, 1, 5);

    /// <summary>Memory that sending may use: what is available less what the
    /// rest of the host needs, a quarter of the RAM within 512 MB and 1 GB.</summary>
    public static long MemoryToSpare(long total, long available) {
        const long mb = 1024 * 1024;
        return Math.Max(0, available - Math.Clamp(total / 4, 512 * mb, 1024 * mb));
    }

    /// <param name="standard">The reduction a browser gets when nothing is known
    /// about it. That copy is made for every frame anyway, so the memory rule
    /// never asks for a smaller one.</param>
    /// <param name="memoryToSpare">Null when unknown, which then doesn't
    /// limit.</param>
    public static StackViewChoice Choose(int width, int height, int standard, StreamClientLink link,
                                         double? secondsBetweenFrames, long? memoryToSpare) {
        if (link.BytesPerSecond is not { } speed) return new(standard, "measuring");
        int longest = Math.Max(width, height);
        int last = Math.Max(standard, Math.Max(1, longest / SmallestMaxDim));

        // Within 5% of the wanted size counts: 6248 / 3 is 2083 for "2048".
        int quality = link.WantedMaxDim > 0 ? Math.Max(1, (int)Math.Ceiling((double)longest / link.WantedMaxDim - 0.06)) : 1;
        int device = link.DeviceMaxDim > 0 ? Math.Max(1, (int)Math.Ceiling((double)longest / link.DeviceMaxDim)) : 1;

        int memory = 1;
        if (memoryToSpare is { } spare)
            // The size in use already has its memory: it only has to go on fitting.
            while (memory < standard && (memory == link.Factor ? 1 : MemoryPerByte) * Bytes(width, height, memory) > spare) memory++;

        while (device < last && !link.DrawsInTime(Bytes(width, height, device))) device++;

        double budget = BudgetSeconds(secondsBetweenFrames);
        int network = 1;
        while (network < last && Bytes(width, height, network) / speed > budget * Slack(network, link.Factor)) network++;

        int factor = Math.Max(Math.Max(quality, device), Math.Max(memory, network));
        string limit = factor == 1 ? "none"
            : factor == quality ? "quality"
            : factor == device ? "device"
            : factor == memory ? "memory" : "network";
        return new(factor, limit);
    }

    // A larger picture than the current one has to fit with room to spare, and
    // the current one may run over a little: otherwise a speed right at a limit
    // would change the size on every frame.
    private static double Slack(int factor, int current)
        => current <= 0 || factor > current ? 1 : factor == current ? 1.25 : 0.8;
}
