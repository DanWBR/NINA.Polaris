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
using System.Threading;

namespace NINA.Image.Portable.Streaming;

/// <summary>
/// Waits for a still exposure in short polls, so the per-camera SDK lock is
/// free between them.
///
/// <para>Issue #101 (Player One on Windows): the still path called the SDK's
/// blocking "get frame" once, with a timeout of twice the exposure, while it
/// held the lock that every temperature and cooler read also takes. For a
/// 60 s exposure, <c>/api/camera/status</c> and <c>/api/system/status</c>
/// answered after 50 to 60 s, and the equipment snapshot went stale, so the
/// UI said the host was slow. The video pull loops already poll in steps of
/// at most <see cref="StreamStallPolicy.MaxPollWaitMs"/> and read a timeout as
/// "not yet"; the still paths now do the same.</para>
/// </summary>
public static class StillFramePoll {
    /// <summary>
    /// Calls <paramref name="grab"/> with a wait of at most
    /// <see cref="StreamStallPolicy.MaxPollWaitMs"/> until it returns something
    /// other than <paramref name="timeoutCode"/>, or until
    /// <paramref name="totalWaitMs"/> has passed. The caller takes its SDK lock
    /// inside <paramref name="grab"/>, around the one native call, so status
    /// reads get in between polls.
    /// </summary>
    /// <returns>The first result that is not a timeout, or the timeout code
    /// when the whole wait ran out. The caller checks it as before.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled,
    /// or <paramref name="aborted"/> said the exposure was aborted.</exception>
    public static TErr Wait<TErr>(Func<int, TErr> grab, TErr timeoutCode, int totalWaitMs,
                                  Func<bool>? aborted = null, CancellationToken ct = default)
        where TErr : struct {
        var cmp = EqualityComparer<TErr>.Default;
        var sw = Stopwatch.StartNew();
        while (true) {
            ct.ThrowIfCancellationRequested();
            if (aborted?.Invoke() == true)
                throw new OperationCanceledException("The exposure was aborted.");
            long remaining = totalWaitMs - sw.ElapsedMilliseconds;
            int wait = (int)Math.Clamp(remaining, 1, StreamStallPolicy.MaxPollWaitMs);
            var err = grab(wait);
            if (!cmp.Equals(err, timeoutCode)) return err;
            if (sw.ElapsedMilliseconds >= totalWaitMs) return err;
            // Monitor is not fair: if this thread took the lock straight back,
            // a status read waiting on it could lose that race on every poll.
            // A millisecond outside the lock lets the waiting reader in first.
            Thread.Sleep(1);
        }
    }
}
