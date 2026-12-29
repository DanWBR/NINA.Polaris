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

using System.Runtime.InteropServices;
using NINA.Polaris.Services;
using NUnit.Framework;

namespace NINA.Polaris.Test;

/// <summary>A night of subs must not stay in the RAM of the host.</summary>
[TestFixture]
public class FileCacheReleaseTests {
    private string _path = null!;

    [SetUp]
    public void SetUp() => _path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"cache-{Guid.NewGuid():N}.bin");

    [TearDown]
    public void TearDown() { try { File.Delete(_path); } catch { } }

    private byte[] Write(int length) {
        var data = new byte[length];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(_path, data);
        return data;
    }

    [Test]
    public void TheFileLeavesTheMemoryAndStaysOnTheDisk() {
        if (!FileCacheRelease.Supported) Assert.Ignore("Linux only");
        var data = Write(32 << 20);
        Assert.That(ResidentShare(_path), Is.GreaterThan(0.9), "just written: it is all in memory");
        Assert.That(FileCacheRelease.Release(_path), Is.True);
        Assert.That(ResidentShare(_path), Is.LessThan(0.1));
        Assert.That(File.ReadAllBytes(_path), Is.EqualTo(data));
    }

    [Test]
    public void ItLeavesSmallAndMissingFilesAlone() {
        Write(1000);
        Assert.That(FileCacheRelease.Release(_path), Is.False);
        Assert.That(FileCacheRelease.Release(_path + ".gone"), Is.False);
    }

    /// <summary>The upload to the network share, and the rename or delete that
    /// may follow, happen while the file is being released.</summary>
    [Test]
    public void AFileInUseCanBeReleased() {
        var data = Write(8 << 20);
        using (var reader = File.OpenRead(_path)) {
            reader.ReadByte();
            Assert.DoesNotThrow(() => FileCacheRelease.Release(_path));
            var rest = new byte[data.Length - 1];
            reader.ReadExactly(rest);
            Assert.That(rest, Is.EqualTo(data[1..]));
        }
    }

    private static double ResidentShare(string path) {
        long n = new FileInfo(path).Length;
        using var f = File.OpenHandle(path);
        var map = mmap(0, (nuint)n, 1, 1, (int)f.DangerousGetHandle(), 0);
        try {
            var pages = new byte[(n + 4095) / 4096];
            Assert.That(mincore(map, (nuint)n, pages), Is.Zero);
            return pages.Count(p => (p & 1) != 0) / (double)pages.Length;
        } finally { munmap(map, (nuint)n); }
    }

    [DllImport("libc")] private static extern nint mmap(nint addr, nuint length, int prot, int flags, int fd, long offset);
    [DllImport("libc")] private static extern int munmap(nint addr, nuint length);
    [DllImport("libc")] private static extern int mincore(nint addr, nuint length, byte[] vec);
}
