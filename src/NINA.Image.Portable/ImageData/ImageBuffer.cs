// Copyright (C) 2016-2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This file is derived from N.I.N.A. - Nighttime Imaging 'N' Astronomy.
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// As part of N.I.N.A. Polaris this file is additionally available under the
// GNU Affero General Public License v3.0 (see LICENSE.txt and NOTICE), at the
// recipient's option, pursuant to MPL-2.0 section 3.3.

// Copyright (C) 2016-2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This file is derived from N.I.N.A. - Nighttime Imaging 'N' Astronomy.
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// As part of N.I.N.A. Polaris this file is additionally available under the
// GNU Affero General Public License v3.0 (see LICENSE.txt and NOTICE), at the
// recipient's option, pursuant to MPL-2.0 section 3.3.

using K4os.Compression.LZ4;
using NINA.Core.Enum;
using NINA.Image.ImageAnalysis;
using NINA.Image.Interfaces;

namespace NINA.Image.ImageData;

public class ImageBuffer : IImageBuffer {
    private readonly ushort[] _pixels;

    public int Width { get; }
    public int Height { get; }
    public int BitDepth { get; }
    public BayerPatternEnum BayerPattern { get; }
    /// <summary>1 for a mono / Bayer-mosaic plane, 3 for a plane-sequential RGB
    /// buffer (R, then G, then B). Width and Height describe ONE plane, so the
    /// pixel count is Width * Height * Channels.</summary>
    public int Channels { get; }
    public ReadOnlyMemory<ushort> PixelData => _pixels;

    public ImageBuffer(ushort[] pixels, int width, int height, int bitDepth = 16,
        BayerPatternEnum bayerPattern = BayerPatternEnum.None, int channels = 1) {
        _pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
        Width = width;
        Height = height;
        BitDepth = bitDepth;
        BayerPattern = bayerPattern;
        Channels = channels < 1 ? 1 : channels;
    }

    public static ImageBuffer FromImageData(IImageData imageData) {
        return new ImageBuffer(
            imageData.Data,
            imageData.Properties.Width,
            imageData.Properties.Height,
            imageData.Properties.BitDepth,
            imageData.Properties.BayerPattern,
            imageData.Properties.Channels);
    }

    /// <summary>FIELD-2: same as <see cref="FromImageData(IImageData)"/>
    /// but lets the caller force a Bayer mosaic that overrides what the
    /// camera / FITS header reports. Used by ImageRelayService when the
    /// active rig has a BayerPatternOverride set, so the client-side
    /// debayer receives the right pattern even when the driver lies.
    /// Pass null to honour the source pattern (auto-detect).</summary>
    public static ImageBuffer FromImageData(IImageData imageData,
                                             BayerPatternEnum? bayerOverride) {
        return new ImageBuffer(
            imageData.Data,
            imageData.Properties.Width,
            imageData.Properties.Height,
            imageData.Properties.BitDepth,
            bayerOverride ?? imageData.Properties.BayerPattern,
            imageData.Properties.Channels);
    }

    /// <summary>Compress into a freshly allocated, exactly-sized array.
    /// Convenience wrapper over <see cref="RentLz4Compressed"/> for callers that
    /// want to own the buffer; the streaming path should use the pooled form.</summary>
    public byte[] ToLz4Compressed() {
        var pooled = RentLz4Compressed(out int length);
        try {
            var result = new byte[length];
            Array.Copy(pooled, result, length);
            return result;
        } finally {
            System.Buffers.ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    /// <summary>
    /// Compress into a buffer rented from <see cref="System.Buffers.ArrayPool{T}"/>.
    /// The returned array is OVERSIZED: only the first <paramref name="length"/>
    /// bytes are payload, and <b>the caller owns it and must return it to
    /// ArrayPool&lt;byte&gt;.Shared</b>.
    ///
    /// <para>MEMOPT: the scratch buffers were already pooled (PERF #365), but the
    /// result was still a fresh exactly-sized array — ~20 MB on a full-frame OSC,
    /// allocated on the Large Object Heap and thrown away every single frame. That
    /// churn is what fragments the LOH on a small-RAM SBC (a heap dump showed
    /// 517 MB live against 1133 MB RSS). Now that the relay sends the header and
    /// the payload as two WebSocket fragments, the payload no longer has to be
    /// exactly sized, so it can stay pooled and be reused frame after frame.</para>
    /// </summary>
    public byte[] RentLz4Compressed(out int length) {
        // The codec reads the pixels in place: a byte copy of them was a second
        // frame-sized buffer. The result comes from the shared ArrayPool
        // (PERF #365) instead of being allocated per frame.
        int srcLen = _pixels.Length * 2;
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        int maxLen = LZ4Codec.MaximumOutputSize(srcLen);
        var compressed = pool.Rent(maxLen);
        try {
            var source = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_pixels.AsSpan());
            // Rented arrays are oversized; slice to the exact length.
            length = Compresses(source, compressed)
                ? LZ4Codec.Encode(source, compressed.AsSpan(0, maxLen), LZ4Level.L00_FAST)
                : StoreAsLiterals(source, compressed);
        } catch {
            pool.Return(compressed);
            throw;
        }
        return compressed;   // ownership transfers to the caller
    }

    // The mean of many subs is noise down to the last bit, and LZ4 made a stack
    // 0.4% LARGER while cutting it into millions of short runs, which took the
    // browser ten times longer to put together than one long run. Samples from
    // all over the frame tell; one that saves less than 5% goes out as it is.
    private static bool Compresses(ReadOnlySpan<byte> source, byte[] scratch) {
        const int sample = 16 * 1024, count = 16;
        if (source.Length < 2 * count * sample) return true;
        int total = 0;
        for (int i = 0; i < count; i++) {
            int at = (int)((long)source.Length * (2 * i + 1) / (2 * count + 1));
            total += LZ4Codec.Encode(source.Slice(at, sample),
                                     scratch.AsSpan(0, LZ4Codec.MaximumOutputSize(sample)), LZ4Level.L00_FAST);
        }
        return total < count * sample * 0.95;
    }

    // A valid LZ4 block with a single run of literals: a token, the length in
    // steps of 255, the bytes.
    private static int StoreAsLiterals(ReadOnlySpan<byte> source, byte[] dest) {
        int at = 0, rest = source.Length - 15;
        dest[at++] = 0xF0;
        dest.AsSpan(at, rest / 255).Fill(255);
        at += rest / 255;
        dest[at++] = (byte)(rest % 255);
        source.CopyTo(dest.AsSpan(at));
        return at + source.Length;
    }

    /// <summary>
    /// Build the binary header that precedes the LZ4 payload on the
    /// /ws/image-stream raw channel. Layout (little-endian):
    ///   off 0   int Width
    ///   off 4   int Height
    ///   off 8   int BitDepth
    ///   off 12  int BayerPattern (enum int)
    ///   off 16  int Uncompressed pixel bytes
    ///   off 20  int FrameKind (0 = stackable LIVE frame, 1 = PREVIEW
    ///                          / one-off snap — client must skip the
    ///                          WASM stacker for these)
    ///   off 24  int Calibration (0 = light/unknown, 1 = calibration frame
    ///                          BIAS/DARK/FLAT — client must NOT apply the
    ///                          OSC per-channel sky-neutralising stretch, or
    ///                          a flat noise frame gets a false colour cast)
    ///   off 28  int Channels (1 = mono / Bayer mosaic, 3 = plane-sequential
    ///                          RGB. Width and Height are ONE plane's size, so
    ///                          the payload is Width * Height * Channels
    ///                          ushorts. A client that predates this field
    ///                          reads no channel count and must assume 1,
    ///                          which is why the colour stack only ever sends
    ///                          3 planes to a client that asked for them.)
    /// The header length is sent as a uint32 BEFORE this blob (in the
    /// relay envelope), so the client can extend / shrink the layout
    /// in future without breaking older builds — old clients that read
    /// fixed offsets 0..16 keep working as long as the prefix layout
    /// is preserved.
    /// </summary>
    public byte[] GetStreamHeader(int kind = 0, int calibration = 0) {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(Width);
        bw.Write(Height);
        bw.Write(BitDepth);
        bw.Write((int)BayerPattern);
        bw.Write(_pixels.Length * 2); // uncompressed size in bytes
        bw.Write(kind);
        bw.Write(calibration);
        bw.Write(Channels);
        return ms.ToArray();
    }

    /// <summary>Encode this buffer as a JPEG. ALWAYS GREYSCALE — an ImageBuffer
    /// holds a single plane, so there is nothing here to make colour from.
    ///
    /// Read that literally before using this as a "give me a preview of the
    /// current frame" helper. If the source was a colour (3-plane) stack, this
    /// silently returns a B&W rendering of plane 0: no error, no warning, just the
    /// wrong picture. That cost a long-lived field bug — the LIVE colour stack was
    /// relayed correctly over the WS and then painted over by a greyscale
    /// /api/livestack/preview that landed here (see ImageRelayService
    /// .RelayRgbJpegAsync, which now caches its own RGB JPEG instead of forcing a
    /// re-encode through this method).
    ///
    /// For colour data use FitsThumbnailer.RenderJpegFromRgbPlanes (stretches per
    /// plane, encodes via JpegHelper.EncodeRgb). This method is right for genuinely
    /// mono frames and for raw CFA frames the client will debayer itself.</summary>
    public byte[] ToJpeg(int quality = 85) {
        var stretched = AutoStretch.Apply(_pixels, Width, Height, BitDepth);
        return JpegHelper.EncodeGrayscale(stretched, Width, Height, quality);
    }
}