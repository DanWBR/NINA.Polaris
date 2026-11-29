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

using System.Buffers.Binary;

namespace NINA.Image.FileFormat.TIFF;

/// <summary>
/// Minimal uncompressed TIFF writer: grayscale or RGB, 8-bit or 16-bit. The
/// STUDIO export pipeline relies on this for "preserve the linear
/// dynamic range" output that PixInsight, Siril and Photoshop can
/// re-process without our stretch baked in, and the editor writes its
/// .tif exports through it. SkiaSharp doesn't ship a TIFF encoder, and
/// pulling a full ImageSharp dependency just for this is overkill, the
/// spec'd subset we need is tiny.
///
/// Format: little-endian "II" baseline TIFF with these IFD tags:
///   ImageWidth (256), ImageLength (257), BitsPerSample (258),
///   Compression (259) = 1 (none), PhotometricInterpretation (262) =
///   1 (BlackIsZero) or 2 (RGB), StripOffsets (273), SamplesPerPixel
///   (277) = 1 or 3, RowsPerStrip (278), StripByteCounts (279),
///   XResolution (282) = 72, YResolution (283) = 72, PlanarConfiguration
///   (284) = 1 (interleaved), ResolutionUnit (296) = 2 (inch).
/// All pixel data is one strip; the byte order is little-endian to
/// match what SkiaSharp / .NET produce by default. RGB samples are
/// interleaved (R, G, B, R, G, B...).
/// </summary>
public static class TiffWriter {

    /// <summary>Write an 8-bit grayscale TIFF to disk.</summary>
    public static void Write8(byte[] pixels, int width, int height, string path)
        => Write8(pixels, width, height, 1, path);

    /// <summary>Write an 8-bit TIFF to disk: 1 sample per pixel (gray)
    /// or 3 interleaved samples (RGB).</summary>
    public static void Write8(byte[] pixels, int width, int height, int samplesPerPixel, string path) {
        using var fs = File.Create(path);
        Write(fs, pixels, width, height, bitsPerSample: 8, samplesPerPixel);
    }

    /// <summary>Write a 16-bit grayscale TIFF to disk. Pixel data is
    /// little-endian to match in-memory ushort[] layout.</summary>
    public static void Write16(ushort[] pixels, int width, int height, string path)
        => Write16(pixels, width, height, 1, path);

    /// <summary>Write a 16-bit TIFF to disk: 1 sample per pixel (gray) or 3
    /// interleaved samples (RGB). Pixel data is little-endian.</summary>
    public static void Write16(ushort[] pixels, int width, int height, int samplesPerPixel, string path) {
        // Reinterpret ushort[] as little-endian bytes. On every platform
        // we target (.NET 10 on x64/arm64) this is already LE.
        var bytes = System.Runtime.InteropServices.MemoryMarshal
            .AsBytes(pixels.AsSpan()).ToArray();
        using var fs = File.Create(path);
        Write(fs, bytes, width, height, bitsPerSample: 16, samplesPerPixel);
    }

    /// <summary>Write a TIFF to a stream, for callers that keep it in
    /// memory. Same layouts as the file overloads.</summary>
    public static void Write(Stream s, byte[] pixelBytes, int width, int height,
                             int bitsPerSample, int samplesPerPixel) {
        if (samplesPerPixel != 1 && samplesPerPixel != 3)
            throw new ArgumentOutOfRangeException(nameof(samplesPerPixel), "TIFF writer supports 1 or 3 samples per pixel");
        if (bitsPerSample != 8 && bitsPerSample != 16)
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample), "TIFF writer supports 8 or 16 bits per sample");
        long need = (long)width * height * samplesPerPixel * (bitsPerSample / 8);
        if (pixelBytes.LongLength != need)
            throw new ArgumentException($"Pixel buffer is {pixelBytes.LongLength} bytes, {need} expected", nameof(pixelBytes));

        // -- Header (8 bytes) ----------------------------------------
        Span<byte> hdr = stackalloc byte[8];
        hdr[0] = (byte)'I'; hdr[1] = (byte)'I';                  // little-endian
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..], 42);  // magic
        // IFD offset comes right after the pixel strip, word-aligned as the
        // spec asks.
        uint pad = (uint)(pixelBytes.Length & 1);
        uint ifdOffset = (uint)(8 + pixelBytes.Length) + pad;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..], ifdOffset);
        s.Write(hdr);

        // -- Strip (raw pixel bytes) ---------------------------------
        s.Write(pixelBytes, 0, pixelBytes.Length);
        if (pad != 0) s.WriteByte(0);

        // -- IFD -----------------------------------------------------
        // 13 entries. After the entries: 2-byte count + 12·N entries +
        // 4-byte "next IFD" pointer (= 0). XResolution + YResolution
        // need 8 bytes each of trailing rational data, stored after; an
        // RGB BitsPerSample is 3 SHORTs (6 bytes), too big for the entry,
        // so it goes after the rationals.
        const ushort EntryCount = 13;
        int ifdSize = 2 + EntryCount * 12 + 4;
        uint xResOffset = ifdOffset + (uint)ifdSize;
        uint yResOffset = xResOffset + 8;
        uint bpsOffset = yResOffset + 8;
        bool rgb = samplesPerPixel == 3;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(EntryCount);

        WriteEntry(bw, 256, 3, 1, (uint)width);                    // ImageWidth
        WriteEntry(bw, 257, 3, 1, (uint)height);                   // ImageLength
        if (rgb) WriteEntry(bw, 258, 3, 3, bpsOffset);             // BitsPerSample (offset to 3 SHORTs)
        else WriteEntry(bw, 258, 3, 1, (uint)bitsPerSample);       // BitsPerSample
        WriteEntry(bw, 259, 3, 1, 1);                              // Compression = none
        WriteEntry(bw, 262, 3, 1, rgb ? 2u : 1u);                  // PhotometricInterp = RGB / BlackIsZero
        WriteEntry(bw, 273, 4, 1, 8u);                             // StripOffsets = right after header
        WriteEntry(bw, 277, 3, 1, (uint)samplesPerPixel);          // SamplesPerPixel
        WriteEntry(bw, 278, 3, 1, (uint)height);                   // RowsPerStrip
        WriteEntry(bw, 279, 4, 1, (uint)pixelBytes.Length);        // StripByteCounts
        WriteEntry(bw, 282, 5, 1, xResOffset);                     // XResolution (rational, offset)
        WriteEntry(bw, 283, 5, 1, yResOffset);                     // YResolution (rational, offset)
        WriteEntry(bw, 284, 3, 1, 1);                              // PlanarConfiguration = interleaved
        WriteEntry(bw, 296, 3, 1, 2);                              // ResolutionUnit = inch

        bw.Write(0u);  // next IFD offset = 0 (no more)

        // -- Trailing rationals for XResolution / YResolution --------
        // 72/1 each, totally arbitrary, just present so apps like
        // Photoshop don't complain.
        bw.Write(72u); bw.Write(1u);
        bw.Write(72u); bw.Write(1u);
        if (rgb) {
            bw.Write((ushort)bitsPerSample);
            bw.Write((ushort)bitsPerSample);
            bw.Write((ushort)bitsPerSample);
        }

        var buf = ms.ToArray();
        s.Write(buf, 0, buf.Length);
    }

    /// <summary>
    /// Write a single 12-byte IFD entry. For SHORT (type=3) the value
    /// fits in the 4-byte value/offset field; the TIFF spec says shorter
    /// values are right-padded with zeros. For LONG (type=4), RATIONAL
    /// (type=5, uses offset-to-rational) and a SHORT array too long for the
    /// field we just write the value or offset as-is.
    /// </summary>
    private static void WriteEntry(BinaryWriter bw, ushort tag, ushort type, uint count, uint value) {
        bw.Write(tag);
        bw.Write(type);
        bw.Write(count);
        if (type == 3 /* SHORT */ && count == 1) {
            bw.Write((ushort)value);
            bw.Write((ushort)0);  // padding to 4 bytes
        } else {
            bw.Write(value);
        }
    }
}
