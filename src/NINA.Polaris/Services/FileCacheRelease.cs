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

namespace NINA.Polaris.Services;

/// <summary>
/// Gives back the memory in which Linux keeps a copy of a large file that
/// Polaris has just written or sent.
///
/// <para>Linux keeps what it writes in otherwise free RAM, which is right for a
/// file that will be read again. A sub won't be, and a night of them fills all
/// the RAM: 1.4 GB of the 3.9 GB of an Orange Pi 5 Pro held subs of an
/// ASI2600MC Pro. That memory can be reclaimed, but it comes back in 4 KB pieces, and
/// the vendor kernel of that board is built without memory compaction, so it
/// can't join them. A USB camera driver then asked for 16 KB in one piece,
/// there wasn't one, and the kernel killed Polaris in the middle of a session
/// with 1.5 GB of cache and all of the swap to spare (2026-12-28).</para>
///
/// <para>Does nothing outside 64-bit Linux, and never throws: it is a
/// favour to the system, and the file is already saved.</para>
/// </summary>
public static class FileCacheRelease {
    /// <summary>Smaller files aren't worth a flush to the disk.</summary>
    internal const long MinBytes = 4L * 1024 * 1024;

    // One file at a time: flushing several at once would only make them wait
    // for each other on an SD card.
    private static readonly SemaphoreSlim One = new(1, 1);

    /// <summary>Release <paramref name="path"/> on a background thread. The
    /// flush to the disk that has to come first takes seconds on an SD card, and
    /// the capture doesn't wait for it.</summary>
    public static void InBackground(string path, ILogger? logger = null) {
        if (!Supported) return;
        _ = Task.Run(async () => {
            await One.WaitAsync();
            try { Release(path); }
            catch (Exception ex) { logger?.LogDebug(ex, "Could not release the file cache of {Path}", path); }
            finally { One.Release(); }
        });
    }

    internal static bool Supported => OperatingSystem.IsLinux() && Environment.Is64BitProcess;

    /// <summary>Flush the file to the disk and drop its pages from the cache.
    /// Returns whether it did.</summary>
    internal static bool Release(string path) {
        if (!Supported || !File.Exists(path) || new FileInfo(path).Length < MinBytes) return false;
        // Shared in every way, so it is never in the way of an upload, a rename
        // or a delete.
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        int fd = (int)file.DangerousGetHandle();
        // Only pages that are on the disk can be dropped.
        if (fsync(fd) != 0) return false;
        const int POSIX_FADV_DONTNEED = 4;
        return posix_fadvise(fd, 0, 0, POSIX_FADV_DONTNEED) == 0;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);

    [DllImport("libc")]
    private static extern int posix_fadvise(int fd, long offset, long length, int advice);
}
