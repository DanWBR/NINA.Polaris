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

using System.Text;

namespace NINA.Polaris.Services.Planetary;

/// <summary>
/// Writes a SER v3 file, the de-facto standard for planetary
/// astrophotography video recordings (AutoStakkert!, RegiStax, PIPP).
///
/// Layout:
///   [0..14)   FileID = "LUCAM-RECORDER" (14 ASCII)
///   [14..18)  LuID = 0 (uint32 LE, unused)
///   [18..22)  ColorID (uint32 LE), Mono / BayerRGGB / RGB / etc.
///   [22..26)  LittleEndian flag (uint32 LE). Written as 0 = little-endian,
///             the INVERTED de-facto convention (see WriteHeader).
///   [26..30)  Width (uint32 LE)
///   [30..34)  Height (uint32 LE)
///   [34..38)  PixelDepthPerPlane (uint32 LE, 8 or 16)
///   [38..42)  FrameCount (uint32 LE), patched on close
///   [42..82)  Observer (40 ASCII, null-padded)
///   [82..122) Instrument (40 ASCII)
///   [122..162) Telescope (40 ASCII)
///   [162..170) DateTimeUtc (int64 LE, .NET Ticks of UTC start)
///   [170..178) DateTimeUtcOffset (int64 LE, .NET Ticks of local start)
///   [178..)    Frame data, then optional timestamp trailer
///
/// Trailer (after all frames) is FrameCount × int64 LE of .NET Ticks
/// per frame. Polaris writes it on Dispose.
///
/// Spec: http://www.grischa-hahn.homepage.t-online.de/astro/ser/
/// </summary>
public sealed class SerFileWriter : IDisposable {
    public const int HeaderSize = 178;
    private const string FileId = "LUCAM-RECORDER";

    private readonly FileStream _fs;
    private readonly List<DateTime> _frameTimestamps = new();
    private readonly int _bytesPerFrame;
    private readonly DateTime _startUtc;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public int BitDepth { get; }
    public SerColorMode ColorMode { get; }
    public string Observer { get; }
    public string Instrument { get; }
    public string Telescope { get; }
    public int FrameCount => _frameTimestamps.Count;
    public long BytesWritten => _fs.Length;
    public string Path { get; }

    public SerFileWriter(string path, int width, int height, int bitDepth,
                          SerColorMode colorMode = SerColorMode.Mono,
                          string observer = "Polaris",
                          string instrument = "",
                          string telescope = "") {
        if (width <= 0 || height <= 0) throw new ArgumentException("width/height must be positive");
        if (bitDepth != 8 && bitDepth != 16) throw new ArgumentException("bitDepth must be 8 or 16");

        Path = path;
        Width = width;
        Height = height;
        BitDepth = bitDepth;
        ColorMode = colorMode;
        Observer = observer ?? "";
        Instrument = instrument ?? "";
        Telescope = telescope ?? "";

        int planes = colorMode is SerColorMode.Rgb or SerColorMode.Bgr ? 3 : 1;
        _bytesPerFrame = width * height * planes * (bitDepth / 8);
        _startUtc = DateTime.UtcNow;

        // Make sure the directory exists (caller may have just composed
        // the path off a target name).
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // Large write buffer (4 MB) batches the per-frame writes into big
        // sequential I/Os: at 40 fps the default 4 KB buffer issued thousands
        // of tiny write() syscalls/sec, and the writer thread fell behind
        // during GC pauses → the recorder's bounded queue overflowed and
        // dropped frames partway through a long capture. SequentialScan hints
        // the kernel for streaming writes.
        _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read,
            bufferSize: 4 * 1024 * 1024, FileOptions.SequentialScan);
        WriteHeader(frameCount: 0);    // patched on Dispose
    }

    /// <summary>Append a frame. <paramref name="frameBytes"/> length must
    /// equal Width × Height × planes × (BitDepth / 8). For 16-bit, bytes
    /// are little-endian per the SER spec we wrote in the header.</summary>
    public void WriteFrame(byte[] frameBytes, DateTime? utc = null)
        => WriteFrame(frameBytes, frameBytes.Length, utc);

    /// <summary>Append <paramref name="count"/> bytes from
    /// <paramref name="frameBytes"/> (which may be an oversized pooled /
    /// reused buffer). <paramref name="count"/> must equal the frame size.
    /// Lets the background recorder write from a single reused scratch
    /// buffer with no per-frame allocation.</summary>
    public void WriteFrame(byte[] frameBytes, int count, DateTime? utc = null) {
        if (_disposed) throw new ObjectDisposedException(nameof(SerFileWriter));
        if (count != _bytesPerFrame)
            throw new ArgumentException(
                $"Frame size mismatch: expected {_bytesPerFrame} bytes, got {count}");
        _fs.Write(frameBytes, 0, count);
        _frameTimestamps.Add(utc ?? DateTime.UtcNow);

        // FIELD8-3: keep the header's frame count roughly current instead of
        // writing it only on Dispose. A recording that never reaches Dispose
        // (process killed, power cut, an abort path that skips it) otherwise
        // leaves a file FULL of frames whose header still says zero, and every
        // reader treats it as empty. Two of the operator's clips did exactly
        // that on 2026-07-31: 4.1 GB and 175 MB on disk, header count 0, and
        // the stacker refused them.
        //
        // Every 100 frames, so the cost is a seek plus a 178-byte rewrite
        // about once a second even at 130 fps. The count can lag by up to 99
        // frames after a crash; the reader's own recovery covers the rest.
        if (_frameTimestamps.Count % HeaderRefreshFrames == 0) {
            try { WriteHeader(_frameTimestamps.Count); } catch { /* keep recording */ }
        }
    }

    /// <summary>How often WriteFrame refreshes the header's frame count.</summary>
    private const int HeaderRefreshFrames = 100;

    /// <summary>Expected size of one frame in bytes
    /// (Width × Height × planes × BitDepth/8).</summary>
    public int BytesPerFrame => _bytesPerFrame;

    /// <summary>Convenience overload for ushort[] payloads. Encodes
    /// little-endian to match the header flag.</summary>
    public void WriteFrame(ushort[] pixels, DateTime? utc = null) {
        if (BitDepth != 16) throw new InvalidOperationException("ushort overload requires BitDepth=16");
        var bytes = new byte[pixels.Length * 2];
        Buffer.BlockCopy(pixels, 0, bytes, 0, bytes.Length);
        WriteFrame(bytes, utc);
    }

    private void WriteHeader(int frameCount) {
        // Patching path: save current position so we can return to it
        // after rewriting the 178-byte header. On the very first call
        // (from the constructor) position is already 0, so we end up
        // sitting at byte 178 (= HeaderSize) which is exactly where
        // WriteFrame should start. No seek-back needed in that case.
        var pos = _fs.Position;
        if (pos != 0) _fs.Seek(0, SeekOrigin.Begin);
        using (var w = new BinaryWriter(_fs, Encoding.ASCII, leaveOpen: true)) {
            w.Write(Encoding.ASCII.GetBytes(FileId.PadRight(14)));
            w.Write((uint)0);                          // LuID
            w.Write((uint)ColorMode);
            // SERENDIAN: the spec says 1 = little-endian, but the first SER
            // implementations used the field the other way round (0 = LE,
            // 1 = BE) and later readers (Siril, GoQat, ser-player, ZWO
            // ASIVideoStack) deliberately follow that inverted convention.
            // Our samples are little-endian; with a 1 here those tools
            // byte-swapped every frame, which showed as colour noise in
            // the textured parts of a Moon clip. 0 is what SharpCap and
            // FireCapture write for little-endian data.
            w.Write((uint)0);                          // LittleEndian flag (inverted convention)
            w.Write((uint)Width);
            w.Write((uint)Height);
            w.Write((uint)BitDepth);
            w.Write((uint)frameCount);
            w.Write(PadAscii(Observer,   40));
            w.Write(PadAscii(Instrument, 40));
            w.Write(PadAscii(Telescope,  40));
            w.Write(_startUtc.Ticks);                  // DateTimeUtc
            w.Write(_startUtc.ToLocalTime().Ticks);    // DateTimeUtcOffset
        }
        // Restore only when patching (pos was beyond the header).
        if (pos != 0) _fs.Seek(pos, SeekOrigin.Begin);
    }

    private static byte[] PadAscii(string s, int len) {
        var bytes = new byte[len];
        var src = Encoding.ASCII.GetBytes(s ?? "");
        Array.Copy(src, bytes, Math.Min(src.Length, len));
        return bytes;
    }

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        try {
            // FIELD8-3: the frame count goes FIRST, before the trailer.
            //
            // The order used to be trailer then header, and on a full disk the
            // trailer write throws, so the header patch never ran: the file
            // ended up with gigabytes of frames and a count of zero. That is
            // exactly what the operator's 4.10 GB clip looked like on
            // 2026-07-31, after the recording filled the root filesystem.
            //
            // The count is what makes the file READABLE; the timestamp trailer
            // is a nicety. Write the thing that matters while there may still
            // be room for it, and let the trailer fail on its own.
            try { WriteHeader(_frameTimestamps.Count); } catch (Exception ex) {
                // Nothing left to do here but leave a trace; the reader
                // recovers the count from the file length.
                System.Diagnostics.Debug.WriteLine("SER header patch failed: " + ex.Message);
            }
            // Trailer: frame timestamps as int64 little-endian, per spec.
            // Position cursor at end-of-data (cursor may already be there
            // after the last WriteFrame, but be safe).
            _fs.Seek(HeaderSize + (long)_bytesPerFrame * _frameTimestamps.Count, SeekOrigin.Begin);
            using (var w = new BinaryWriter(_fs, Encoding.ASCII, leaveOpen: true)) {
                foreach (var t in _frameTimestamps) w.Write(t.Ticks);
            }
            _fs.Flush();
        } catch (IOException ex) {
            // Out of space while finishing: the frames and the count are on
            // disk, which is what a reader needs.
            System.Diagnostics.Debug.WriteLine("SER trailer write failed: " + ex.Message);
        } finally {
            _fs.Dispose();
            FileCacheRelease.InBackground(_fs.Name);
        }
    }
}

/// <summary>SER color modes per spec (values are wire-level, don't renumber).</summary>
public enum SerColorMode : uint {
    Mono       = 0,
    BayerRGGB  = 8,
    BayerGRBG  = 9,
    BayerGBRG  = 10,
    BayerBGGR  = 11,
    BayerCYYM  = 16,
    BayerYCMY  = 17,
    BayerYMCY  = 18,
    BayerMYYC  = 19,
    Rgb        = 100,
    Bgr        = 101
}