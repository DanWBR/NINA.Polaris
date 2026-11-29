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

using NUnit.Framework;
using NINA.Image.FileFormat.TIFF;
using System.Buffers.Binary;

namespace NINA.Polaris.Test;

/// <summary>
/// Pins the on-disk layout the STUDIO 16-bit linear TIFF export
/// produces. The downstream consumers (PixInsight, Siril, Photoshop)
/// expect baseline TIFF with the specific tag set we write; if any of
/// these values shift the round-trip breaks silently.
/// </summary>
[TestFixture]
public class TiffWriterTests {

    private string _tmpDir = null!;

    [SetUp]
    public void SetUp() {
        _tmpDir = Path.Combine(Path.GetTempPath(), "polaris-tiff-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
    }

    [TearDown]
    public void TearDown() {
        try { Directory.Delete(_tmpDir, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public void Write16_StartsWithLittleEndianHeader() {
        var path = Path.Combine(_tmpDir, "test.tif");
        TiffWriter.Write16(new ushort[] { 1, 2, 3, 4 }, 2, 2, path);
        var bytes = File.ReadAllBytes(path);
        Assert.That(bytes[0], Is.EqualTo((byte)'I'));
        Assert.That(bytes[1], Is.EqualTo((byte)'I'));
        Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2)), Is.EqualTo(42),
            "TIFF magic should be 42");
    }

    [Test]
    public void Write16_PixelDataMatchesInput() {
        // Pixels go directly after the 8-byte header.
        var path = Path.Combine(_tmpDir, "pixels.tif");
        var input = new ushort[] { 0x0000, 0xFFFF, 0xABCD, 0x1234 };
        TiffWriter.Write16(input, 2, 2, path);
        var bytes = File.ReadAllBytes(path);
        for (int i = 0; i < input.Length; i++) {
            var v = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8 + i * 2));
            Assert.That(v, Is.EqualTo(input[i]), $"pixel {i} mismatch");
        }
    }

    [Test]
    public void Write16_IfdHasBitsPerSample16() {
        // After header + pixel strip there should be an IFD with a
        // BitsPerSample (tag 258) entry whose value is 16.
        var path = Path.Combine(_tmpDir, "bits.tif");
        TiffWriter.Write16(new ushort[100], 10, 10, path);
        var bytes = File.ReadAllBytes(path);
        // Header points to IFD offset at bytes 4..7
        var ifdOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ifdOffset));
        Assert.That(entryCount, Is.EqualTo(13));
        bool foundBitsPerSample = false;
        for (int i = 0; i < entryCount; i++) {
            var entryOff = ifdOffset + 2 + i * 12;
            var tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(entryOff));
            if (tag == 258) {
                var value = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(entryOff + 8));
                Assert.That(value, Is.EqualTo(16));
                foundBitsPerSample = true;
                break;
            }
        }
        Assert.That(foundBitsPerSample, Is.True, "BitsPerSample (258) tag missing");
    }

    [Test]
    public void Write8_BitsPerSampleIs8() {
        var path = Path.Combine(_tmpDir, "8bit.tif");
        TiffWriter.Write8(new byte[100], 10, 10, path);
        var bytes = File.ReadAllBytes(path);
        var ifdOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        bool ok = false;
        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ifdOffset));
        for (int i = 0; i < entryCount; i++) {
            var entryOff = ifdOffset + 2 + i * 12;
            var tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(entryOff));
            if (tag == 258) {
                Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(entryOff + 8)),
                    Is.EqualTo(8));
                ok = true;
                break;
            }
        }
        Assert.That(ok, Is.True);
    }

    [Test]
    public void Write16_FileSizeIsHeaderPlusPixelsPlusIfd() {
        // 8 header + 100·2 pixels + (2 entryCount + 13·12 entries + 4 next + 16 rationals)
        var path = Path.Combine(_tmpDir, "size.tif");
        TiffWriter.Write16(new ushort[100], 10, 10, path);
        var size = new FileInfo(path).Length;
        Assert.That(size, Is.EqualTo(8 + 200 + 2 + 13 * 12 + 4 + 16));
    }

    /// <summary>Read the value of one IFD entry as the reader would see it.</summary>
    private static (ushort Type, uint Count, uint Value) Entry(byte[] bytes, ushort wanted) {
        var ifdOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ifdOffset));
        for (int i = 0; i < entryCount; i++) {
            var off = ifdOffset + 2 + i * 12;
            if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(off)) != wanted) continue;
            var type = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(off + 2));
            var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(off + 4));
            var value = type == 3 && count == 1
                ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(off + 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(off + 8));
            return (type, count, value);
        }
        throw new AssertionException($"tag {wanted} missing");
    }

    [Test]
    public void Write16_Rgb_IsAnInterleavedRgbTiff() {
        // 2x1 RGB: (R,G,B) = (1,2,3), (4,5,6), written interleaved.
        var path = Path.Combine(_tmpDir, "rgb16.tif");
        var input = new ushort[] { 1, 2, 3, 4, 5, 6 };
        TiffWriter.Write16(input, 2, 1, 3, path);
        var bytes = File.ReadAllBytes(path);

        Assert.That(Entry(bytes, 262).Value, Is.EqualTo(2), "PhotometricInterpretation = RGB");
        Assert.That(Entry(bytes, 277).Value, Is.EqualTo(3), "SamplesPerPixel");
        Assert.That(Entry(bytes, 284).Value, Is.EqualTo(1), "PlanarConfiguration = interleaved");
        Assert.That(Entry(bytes, 279).Value, Is.EqualTo(12), "StripByteCounts");

        var bps = Entry(bytes, 258);
        Assert.That(bps.Count, Is.EqualTo(3));
        for (int c = 0; c < 3; c++)
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((int)bps.Value + c * 2)), Is.EqualTo(16));

        for (int i = 0; i < input.Length; i++)
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8 + i * 2)), Is.EqualTo(input[i]));
    }

    [Test]
    public void Write8_Rgb_OddStrip_KeepsTheIfdOnAWordBoundary() {
        // 1x1 RGB at 8 bits is a 3-byte strip; the IFD must still start on
        // an even offset.
        var path = Path.Combine(_tmpDir, "rgb8.tif");
        TiffWriter.Write8(new byte[] { 10, 20, 30 }, 1, 1, 3, path);
        var bytes = File.ReadAllBytes(path);
        var ifdOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        Assert.That(ifdOffset % 2, Is.Zero);
        Assert.That(Entry(bytes, 277).Value, Is.EqualTo(3));
        Assert.That(bytes[8], Is.EqualTo(10));
        Assert.That(bytes[10], Is.EqualTo(30));
    }

    [Test]
    public void Write_WrongBufferSize_Throws() {
        var path = Path.Combine(_tmpDir, "bad.tif");
        Assert.Throws<ArgumentException>(() => TiffWriter.Write8(new byte[5], 2, 1, 3, path));
    }
}