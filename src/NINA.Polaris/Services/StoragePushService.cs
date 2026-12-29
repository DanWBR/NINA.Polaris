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

using System.Collections.Concurrent;
using System.Threading.Channels;
using NINA.Polaris.Services.Planetary;
using NINA.Polaris.Services.Storage;

namespace NINA.Polaris.Services;

/// <summary>
/// Provider-agnostic engine that auto-pushes every saved capture to network
/// storage (SMB / SFTP / mounted path). Subscribes to
/// <see cref="ImageWriterService.ImageSaved"/> and
/// <see cref="VideoRecordingService.RecordingSaved"/>, mirrors the local
/// capture tree onto the configured target, and keeps the local copy.
/// Failures retry with backoff and then park in a "failed" list the user can
/// re-push.
///
/// Two independent LANES, each with its own queue, connection and circuit
/// breaker: images and planetary recordings. A .ser is routinely several GB,
/// and behind a single consumer it held up every sub captured after it for as
/// long as the transfer took. They are separate transfers now, so a night of
/// FITS keeps flowing while a recording uploads next to it. Bandwidth is
/// still shared, which is the honest limit; head-of-line blocking is not.
/// </summary>
public sealed class StoragePushService : BackgroundService {
    private const int MaxAttempts = 3;
    private const int MaxFailedTracked = 500;

    private readonly ImageWriterService _writer;
    private readonly VideoRecordingService _video;
    private readonly ProfileService _profile;
    private readonly IStorageTargetFactory _factory;
    private readonly ILogger<StoragePushService> _logger;
    private readonly NotificationService? _notify;
    private readonly object _offloadGate = new();
    private DateTime? _lastOffloadUtc;
    /// <summary>How close two end-of-run signals have to be to count as one run.</summary>
    private static readonly TimeSpan OffloadDebounce = TimeSpan.FromMinutes(2);

    private readonly Lane _images;
    private readonly Lane _videos;

    // Status surface (read by endpoints + WebSocket). The unqualified names
    // aggregate both lanes so existing callers keep their meaning; the
    // video-* ones let the UI show a long recording upload separately, which
    // matters when the queue count would otherwise sit at 1 for an hour.
    public string Kind => (_profile.Active.StorageKind ?? "smb").Trim().ToLowerInvariant();
    public bool Enabled => _profile.Active.StoragePushEnabled;
    public bool Connected => _images.Connected || _videos.Connected;
    public int Queued => _images.Queued + _videos.Queued;
    public long Uploaded => _images.Uploaded + _videos.Uploaded;
    public long Failed => _images.Failed + _videos.Failed;
    public string? CurrentFile => _images.CurrentFile ?? _videos.CurrentFile;
    // SHARESYNC-2: byte progress of the active transfer, from whichever lane is
    // currently moving a file (images take precedence, matching CurrentFile).
    public long CurrentBytes => _images.CurrentFile != null ? _images.CurrentBytes : _videos.CurrentBytes;
    public long CurrentTotalBytes => _images.CurrentFile != null ? _images.CurrentTotalBytes : _videos.CurrentTotalBytes;
    public string? LastError => _images.LastError ?? _videos.LastError;
    public DateTime? LastUploadUtc =>
        _images.LastUploadUtc is { } a && _videos.LastUploadUtc is { } b
            ? (a > b ? a : b)
            : _images.LastUploadUtc ?? _videos.LastUploadUtc;

    public int VideoQueued => _videos.Queued;
    public long VideoUploaded => _videos.Uploaded;
    public string? VideoCurrentFile => _videos.CurrentFile;

    /// <summary>True while pushes are paused because the target tripped a
    /// breaker. Surfaced in status so the UI can show the target is down.</summary>
    public bool CircuitOpen => _images.CircuitOpen || _videos.CircuitOpen;

    private sealed record QueueItem(string LocalPath, string RelPath, int Attempts);

    public StoragePushService(ImageWriterService writer, VideoRecordingService video,
                              ProfileService profile, IStorageTargetFactory factory,
                              ILogger<StoragePushService> logger,
                              NotificationService? notify = null) {
        _writer = writer;
        _video = video;
        _profile = profile;
        _factory = factory;
        _logger = logger;
        _notify = notify;
        _images = new Lane(this, "images");
        _videos = new Lane(this, "video");
    }

    /// <summary>Enqueue a saved image for push. Public so it is unit-testable
    /// and so a future "backfill" feature can reuse it. No-op when disabled.</summary>
    public void Enqueue(string fullPath) => _images.Enqueue(fullPath);

    /// <summary>Enqueue a finished recording. Separate lane, see the class
    /// note: a multi-GB .ser must not sit in front of the night's subs.</summary>
    public void EnqueueVideo(string fullPath) => _videos.Enqueue(fullPath);

    /// <summary>Re-enqueue everything parked in the failed lists (the "Retry"
    /// button). Each item goes back to the lane it failed in.</summary>
    public int RetryFailed() => _images.RetryFailed() + _videos.RetryFailed();

    /// <summary>Abort the file currently transferring on either lane (Abort
    /// button). It's treated as a skip, not a failure; the queue keeps going.</summary>
    public void AbortCurrent() { _images.AbortCurrent(); _videos.AbortCurrent(); }

    /// <summary>Drop everything still queued on both lanes (Clear queue button),
    /// aborting the in-flight transfer so it empties promptly.</summary>
    public void ClearQueue() { _images.ClearQueue(); _videos.ClearQueue(); }

    /// <summary>One-way backfill (the "Sync past sessions" button): push anything
    /// captured while the share was disabled or unreachable. SHARESYNC-2: it
    /// scans the target ONCE up front and enqueues only files that are missing or
    /// a different size, so the queue no longer balloons with files already there
    /// (and we don't pay a per-file round-trip to discover each one). Falls back
    /// to enqueue-all when the backend can't list cheaply; the per-file upload
    /// skip is still the correctness backstop. Returns how many were queued.</summary>
    public Task<int> Backfill(CancellationToken ct = default) =>
        EnqueueTree(_profile.Active?.ImageOutputDir ?? "", null, ct);

    /// <summary>Queue every file under <paramref name="folder"/> that the target
    /// does not already have at the same size.
    ///
    /// <para>One walk behind three things: the "Sync past sessions" button, the
    /// end-of-run offload, and "Send to cloud" on a folder in FILES. They differ
    /// only in where they start and whether they filter by time.</para>
    ///
    /// <para><paramref name="modifiedAfterUtc"/> is what makes the end-of-run
    /// offload possible: a run touches lights, stacked, calibrated and snaps
    /// across several folders, the session date rolls at local noon, and the
    /// post-processing tools write into the tree without raising ImageSaved, so
    /// a time window catches what a single folder would miss.</para></summary>
    public async Task<int> EnqueueTree(string folder, DateTime? modifiedAfterUtc = null,
                                       CancellationToken ct = default) {
        if (!Enabled) return 0;
        var root = _profile.Active?.ImageOutputDir ?? "";
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return 0;
        if (string.IsNullOrWhiteSpace(folder)) folder = root;
        if (!Directory.Exists(folder)) return 0;
        if (!IsUnderRoot(root, folder)) {
            _logger.LogWarning("Refusing to push {Folder}: it is outside the capture folder", folder);
            return 0;
        }

        string relPrefix;
        try { relPrefix = Path.GetRelativePath(root, folder).Replace('\\', '/'); }
        catch { relPrefix = ""; }
        if (relPrefix == "." || relPrefix == "..") relPrefix = "";

        // One-shot pre-scan of the target (separate connection from the lanes),
        // scoped to the sub-tree so sending one night does not enumerate an
        // entire cloud account.
        IReadOnlyDictionary<string, long>? remote = null;
        try {
            var cfg = StorageConfig.FromProfile(_profile.Active!);
            using var probe = _factory.Create(cfg.Kind);
            await probe.ConnectAsync(cfg, ct);
            remote = await probe.ListAsync(relPrefix, ct);
            probe.Disconnect();
        } catch (Exception ex) {
            _logger.LogInformation(ex, "Push pre-scan unavailable; queueing all files");
            remote = null;
        }

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories); }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Push: could not enumerate {Folder}", folder);
            return 0;
        }

        int queued = 0, skipped = 0;
        foreach (var file in files) {
            ct.ThrowIfCancellationRequested();
            if (IsExcludedFromPush(root, file)) { skipped++; continue; }
            // The end-of-run offload leaves the run's log folder (the run log
            // and its guide logs) to SessionRunLogService, which sends it once
            // the last line is written. Two uploads of one file at once would race on the
            // target's sidecar. The other walks (backfill, folder send) carry it.
            if (modifiedAfterUtc != null && IsSessionLog(root, file)) { skipped++; continue; }
            if (modifiedAfterUtc is DateTime since) {
                DateTime written;
                try { written = new FileInfo(file).LastWriteTimeUtc; } catch { written = DateTime.MinValue; }
                if (written < since) { skipped++; continue; }
            }
            if (remote != null) {
                string rel;
                try { rel = Path.GetRelativePath(root, file).Replace('\\', '/'); }
                catch { rel = Path.GetFileName(file); }
                long size; try { size = new FileInfo(file).Length; } catch { size = -1; }
                if (remote.TryGetValue(rel, out var rsize) && rsize == size) { skipped++; continue; }
            }
            try {
                if (IsVideoFile(file)) _videos.Enqueue(file);
                else _images.Enqueue(file);
                queued++;
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Push: could not queue {File}", file);
            }
        }
        _logger.LogInformation("Push: queued {Q}, skipped {S} (from {Folder})",
            queued, skipped, folder);
        return queued;
    }

    /// <summary>Files a folder send should not carry: an interrupted transfer's
    /// sidecar, and anything the operator already threw away.</summary>
    internal static bool IsExcludedFromPush(string root, string fullPath) {
        if (fullPath.EndsWith(StoragePath.PartialSuffix, StringComparison.OrdinalIgnoreCase)) return true;
        string rel;
        try { rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/'); }
        catch { return false; }
        return rel.StartsWith("discarded/", StringComparison.OrdinalIgnoreCase)
            || rel.Contains("/discarded/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A file of a run's log folder, written by
    /// <see cref="Logging.SessionRunLogService"/>: the run log itself and the
    /// guide logs copied beside it, anything under a "logs" folder of the
    /// capture tree.</summary>
    internal static bool IsSessionLog(string root, string fullPath) {
        string rel;
        try { rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/'); }
        catch { return false; }
        return rel.Split('/').SkipLast(1).Any(s => s.Equals("logs", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Send one file now, on a connection of its own, and wait for it.
    /// For the run log: small, rewritten as it grows, and needed on the target
    /// before the host powers off, so it cannot wait in a lane behind the
    /// night's frames. Throws when the target fails; returns false when the
    /// push is off or the file is outside the capture folder.</summary>
    public async Task<bool> UploadNowAsync(string localPath, CancellationToken ct) =>
        await UploadNowAsync(new[] { localPath }, ct) > 0;

    /// <summary>The same for several files, over one connection. Returns how
    /// many were sent.</summary>
    public async Task<int> UploadNowAsync(IReadOnlyList<string> localPaths, CancellationToken ct) {
        if (!Enabled) return 0;
        var root = _profile.Active?.ImageOutputDir ?? "";
        var files = localPaths.Where(p => IsUnderRoot(root, p) && File.Exists(p)).ToList();
        if (files.Count == 0) return 0;
        var cfg = StorageConfig.FromProfile(_profile.Active!);
        using var target = _factory.Create(cfg.Kind);
        await target.ConnectAsync(cfg, ct);
        foreach (var f in files)
            await target.UploadAsync(f, Path.GetRelativePath(root, f), ct);
        target.Disconnect();
        return files.Count;
    }

    /// <summary>Is this folder inside the capture root? The remote mirrors paths
    /// relative to that root, so a folder outside it has no meaningful place on
    /// the target and must be refused rather than flattened somewhere.</summary>
    public static bool IsUnderRoot(string root, string candidate) {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(candidate)) return false;
        string r, c;
        try {
            r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            c = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        } catch { return false; }
        var cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(r, c, cmp)) return true;
        // The separator matters: /files2 is not inside /files.
        return c.StartsWith(r + Path.DirectorySeparatorChar, cmp)
            || c.StartsWith(r + Path.AltDirectorySeparatorChar, cmp);
    }

    /// <summary>Offload everything a finished run wrote, when the operator asked
    /// for that. Fire and forget, and deliberately unable to throw: this is
    /// called from an engine's teardown, where an exception would take the rest
    /// of the shutdown with it.</summary>
    public void OffloadSessionAsync(DateTime runStartedUtc) {
        if (!Enabled) return;
        if (_profile.Active?.StoragePushOnSessionEnd != true) return;
        // A PLAN run finishes twice: once for the main document and once for the
        // end-actions document it compiles, both through the same engine. Rather
        // than teach the engines about each other (which would need a reference
        // cycle to ask "is a plan active?"), swallow a second call that lands in
        // the same couple of minutes. The cost of being wrong is one skipped
        // offload of files the next one would pick up anyway.
        lock (_offloadGate) {
            if (_lastOffloadUtc is DateTime last && DateTime.UtcNow - last < OffloadDebounce) {
                _logger.LogDebug("Session offload already ran {S:F0}s ago, skipping this one",
                    (DateTime.UtcNow - last).TotalSeconds);
                return;
            }
            _lastOffloadUtc = DateTime.UtcNow;
        }
        // A couple of minutes of slack: clocks drift, and a frame written as the
        // run began belongs to the run.
        var since = runStartedUtc.AddMinutes(-2);
        _ = Task.Run(async () => {
            try {
                var n = await EnqueueTree(_profile.Active?.ImageOutputDir ?? "", since);
                if (n > 0) {
                    _logger.LogInformation("Session offload: queued {N} file(s)", n);
                    _notify?.Push("info", $"Uploading {n} file(s) from this session.", 8000);
                }
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Session offload failed");
            }
        });
    }

    /// <summary>Synchronous IProgress so per-chunk byte updates land on the field
    /// immediately (Progress&lt;T&gt; would marshal them through the thread pool).</summary>
    private sealed class SyncProgress<T> : IProgress<T> {
        private readonly Action<T> _on;
        public SyncProgress(Action<T> on) => _on = on;
        public void Report(T value) => _on(value);
    }

    /// <summary>Recordings go through the video lane so a multi-GB .ser can't sit
    /// in front of the night's subs; everything else is an image. Public + static
    /// so the routing decision is unit-testable without standing up the service.</summary>
    public static bool IsVideoFile(string path) {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".ser" or ".avi" or ".mp4" or ".mov";
    }

    public async Task<(bool ok, string message)> TestConnectionAsync(StorageConfig cfg, CancellationToken ct) {
        using var target = _factory.Create(cfg.Kind);
        return await target.TestAsync(cfg, ct);
    }

    /// <summary>The configuration pointed at the SMB server's current address,
    /// found by the name learned from it, or null when there is no name, it is
    /// not found, or it is still where it was.</summary>
    public async Task<StorageConfig?> RelocateSmbAsync(StorageConfig cfg, CancellationToken ct) {
        if (cfg.Kind != "smb") return null;
        var name = _profile.Active.StorageServerName;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var ip = await SmbServerMemory.FindByNameAsync(name, ct);
        if (ip == null || string.Equals(ip, cfg.Host, StringComparison.OrdinalIgnoreCase)) return null;
        _logger.LogWarning("Storage: SMB server {Name} is no longer at {Old}; it answers at {New}",
            name, cfg.Host, ip);
        return cfg with { Host = ip };
    }

    /// <summary>Keep the address a relocated server was reached at.</summary>
    public void CommitRelocation(StorageConfig from, StorageConfig moved) {
        _profile.UpdateSettings(p => {
            if (string.Equals(p.StorageHost, from.Host, StringComparison.OrdinalIgnoreCase))
                p.StorageHost = moved.Host;
        });
        _notify?.Push("info",
            $"The file server {_profile.Active.StorageServerName} moved to {moved.Host}; the address was updated.");
    }

    /// <summary>After a server worked: learn its name when it was given by IP,
    /// and put it at the top of the recents.</summary>
    public async Task LearnAndRememberAsync(StorageConfig cfg, CancellationToken ct) {
        try {
            string? name = cfg.Kind == "smb" ? await SmbServerMemory.LearnNameAsync(cfg.Host, ct) : null;
            _profile.UpdateSettings(p => {
                if (!string.Equals(p.StorageHost, cfg.Host, StringComparison.OrdinalIgnoreCase)) return;
                if (!string.IsNullOrWhiteSpace(name)) p.StorageServerName = name!;
                SmbServerMemory.Remember(p);
            });
        } catch (Exception ex) {
            _logger.LogDebug(ex, "Storage: could not remember the server");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        _writer.ImageSaved += Enqueue;
        // Planetary recordings never go through the image writer, so they need
        // their own subscription — otherwise the share got every FITS of the
        // night and not one .ser.
        _video.RecordingSaved += EnqueueVideo;
        try {
            // Both lanes drain concurrently; each owns its own connection to
            // the target, so a stalled transfer in one cannot block the other.
            await Task.WhenAll(_images.RunAsync(stoppingToken),
                               _videos.RunAsync(stoppingToken));
        } catch (OperationCanceledException) {
            // shutting down
        } finally {
            _writer.ImageSaved -= Enqueue;
            _video.RecordingSaved -= EnqueueVideo;
            _images.DropConnection();
            _videos.DropConnection();
        }
    }

    /// <summary>One independent transfer path: its own queue, its own
    /// connection to the target, its own retry/backoff and circuit breaker.
    /// Nothing here is shared between lanes, which is what keeps them from
    /// interfering (and keeps the breaker counters free of cross-thread
    /// races).</summary>
    private sealed class Lane {
        private readonly StoragePushService _svc;
        private readonly string _name;

        private readonly Channel<QueueItem> _queue =
            // SHARESYNC-2: NOT SingleReader — Clear queue drains it from the
            // request thread concurrently with the consumer's ReadAllAsync.
            Channel.CreateUnbounded<QueueItem>(new UnboundedChannelOptions { SingleReader = false });
        private readonly ConcurrentQueue<QueueItem> _failed = new();

        private IStorageTarget? _target;
        private StorageConfig? _activeConfig;
        private int _queued;

        // Circuit breaker: a dead/slow storage target must not keep stalling
        // this lane's consumer. Each failed SMB attempt blocks for the client
        // timeout (~15s, with SMB2 encryption burning CPU) and, with
        // reconnect-per-failure, steals CPU/network from the capture +
        // live-view pipeline — a failing NAS was starving the
        // /ws/image-stream frame send so the preview went blank. After
        // CircuitThreshold consecutive failures we stop attempting and park
        // new items for a growing cooldown; a single success closes it.
        private const int CircuitThreshold = 3;
        private static readonly TimeSpan InitialCooldown = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan MaxCooldown = TimeSpan.FromMinutes(5);
        private int _consecutiveFailures;
        private DateTime _circuitOpenUntil = DateTime.MinValue;
        private TimeSpan _circuitCooldown = InitialCooldown;

        public bool Connected { get; private set; }
        public int Queued => _queued;
        public long Uploaded { get; private set; }
        public long Failed { get; private set; }
        public string? CurrentFile { get; private set; }
        // SHARESYNC-2: byte progress of the file currently transferring, for the
        // sharing card's progress bar. Both 0 when nothing is in flight.
        public long CurrentBytes { get; private set; }
        public long CurrentTotalBytes { get; private set; }
        public string? LastError { get; private set; }
        public DateTime? LastUploadUtc { get; private set; }
        public bool CircuitOpen => DateTime.UtcNow < _circuitOpenUntil;

        // SHARESYNC-2: cancels the in-flight transfer only (Abort button).
        private CancellationTokenSource? _currentCts;

        public Lane(StoragePushService svc, string name) {
            _svc = svc;
            _name = name;
        }

        public void Enqueue(string fullPath) {
            if (!_svc._profile.Active.StoragePushEnabled) return;
            var root = _svc._profile.Active.ImageOutputDir;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(fullPath)) return;
            string rel;
            try { rel = Path.GetRelativePath(root, fullPath); }
            catch { rel = Path.GetFileName(fullPath); }
            if (string.IsNullOrEmpty(rel) || rel.StartsWith("..")) rel = Path.GetFileName(fullPath);
            if (_queue.Writer.TryWrite(new QueueItem(fullPath, rel, 0)))
                Interlocked.Increment(ref _queued);
        }

        public int RetryFailed() {
            // Explicit user action ("try now"): close the breaker so the retry
            // actually attempts instead of being parked again by the cooldown.
            _circuitOpenUntil = DateTime.MinValue;
            _consecutiveFailures = 0;
            _circuitCooldown = InitialCooldown;
            int n = 0;
            while (_failed.TryDequeue(out var item)) {
                if (_queue.Writer.TryWrite(item with { Attempts = 0 })) { Interlocked.Increment(ref _queued); n++; }
            }
            if (n > 0) { Failed = 0; LastError = null; }
            return n;
        }

        /// <summary>Abort the file currently transferring (Abort button). The
        /// consumer treats the cancellation as a skip, not a failure, and moves
        /// on to the next queued item.</summary>
        public void AbortCurrent() {
            try { _currentCts?.Cancel(); } catch { /* raced with completion */ }
        }

        /// <summary>Drop everything still queued (Clear queue button): drain the
        /// channel directly and abort the in-flight transfer so it empties
        /// promptly. Parked failures are cleared too. Safe from the request
        /// thread because the channel is multi-reader.</summary>
        public void ClearQueue() {
            AbortCurrent();
            while (_queue.Reader.TryRead(out _)) Interlocked.Decrement(ref _queued);
            while (_failed.TryDequeue(out _)) { }
            Failed = 0;
        }

        public async Task RunAsync(CancellationToken stoppingToken) {
            await foreach (var item in _queue.Reader.ReadAllAsync(stoppingToken)) {
                // Decrement AFTER the upload finishes, not on dequeue. The
                // in-flight file is still outstanding work; counting it only
                // while it sat in the channel made the activity badge read 0
                // for the whole duration of an active transfer.
                try { await ProcessAsync(item, stoppingToken); }
                finally { Interlocked.Decrement(ref _queued); }
            }
        }

        private async Task ProcessAsync(QueueItem item, CancellationToken ct) {
            if (!_svc._profile.Active.StoragePushEnabled) return;   // toggled off while queued
            if (!File.Exists(item.LocalPath)) return;               // local gone, nothing to push

            // Breaker open: the target is known-down. Park the item immediately
            // instead of blocking the consumer on another timeout — this is what
            // keeps a dead NAS from stealing CPU/network from the live view.
            if (CircuitOpen) {
                Failed++;
                if (_failed.Count < MaxFailedTracked) _failed.Enqueue(item with { Attempts = 0 });
                return;
            }

            CurrentFile = item.RelPath;
            CurrentBytes = 0;
            try { CurrentTotalBytes = new FileInfo(item.LocalPath).Length; } catch { CurrentTotalBytes = 0; }
            // Per-file cancellation: Abort cancels this without stopping the lane.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _currentCts = cts;
            var progress = new SyncProgress<long>(b => CurrentBytes = b);
            try {
                await EnsureConnectedAsync(cts.Token);
                await _target!.UploadAsync(item.LocalPath, item.RelPath, cts.Token, progress);
                // Sending it read the whole file back into memory.
                FileCacheRelease.InBackground(item.LocalPath, _svc._logger);
                Uploaded++;
                LastUploadUtc = DateTime.UtcNow;
                LastError = null;
                // Success closes the breaker and resets the backoff.
                _consecutiveFailures = 0;
                _circuitCooldown = InitialCooldown;
            } catch (OperationCanceledException) {
                // Host shutdown → propagate and let the lane stop. A single-file
                // Abort (the STOPPING token is not cancelled) is just a skip:
                // drop this file, keep the lane and the rest of the queue alive.
                if (ct.IsCancellationRequested) throw;
                _svc._logger.LogInformation("Storage push ({Lane}): aborted {Rel}", _name, item.RelPath);
            } catch (Exception ex) {
                LastError = ex.Message;
                DropConnection();   // force a fresh connect next time
                _consecutiveFailures++;
                _svc._logger.LogWarning(ex, "Storage push ({Lane}) failed for {Rel} (attempt {N})",
                    _name, item.RelPath, item.Attempts + 1);

                if (_consecutiveFailures >= CircuitThreshold) {
                    // Trip the breaker: stop hammering the dead target. Park this
                    // item and pause pushes for a growing cooldown (capped), so the
                    // capture/preview pipeline gets the CPU + network back.
                    _circuitOpenUntil = DateTime.UtcNow + _circuitCooldown;
                    _svc._logger.LogWarning(
                        "Storage target unreachable ({Lane}); pausing pushes for {Sec:n0}s after {N} consecutive failures",
                        _name, _circuitCooldown.TotalSeconds, _consecutiveFailures);
                    _circuitCooldown = TimeSpan.FromSeconds(
                        Math.Min(MaxCooldown.TotalSeconds, _circuitCooldown.TotalSeconds * 2));
                    Failed++;
                    if (_failed.Count < MaxFailedTracked) _failed.Enqueue(item with { Attempts = 0 });
                } else if (item.Attempts + 1 < MaxAttempts) {
                    // Backoff then requeue. Single consumer per lane, so an
                    // inline delay simply paces retries against a flaky share.
                    try { await Task.Delay(TimeSpan.FromSeconds(3 * (item.Attempts + 1)), ct); }
                    catch (OperationCanceledException) { throw; }
                    if (_queue.Writer.TryWrite(item with { Attempts = item.Attempts + 1 }))
                        Interlocked.Increment(ref _queued);
                } else {
                    Failed++;
                    if (_failed.Count < MaxFailedTracked) _failed.Enqueue(item);
                }
            } finally {
                _currentCts = null;
                CurrentFile = null;
                CurrentBytes = CurrentTotalBytes = 0;
            }
        }

        private async Task EnsureConnectedAsync(CancellationToken ct) {
            var cfg = StorageConfig.FromProfile(_svc._profile.Active);
            if (_target != null && Connected && cfg == _activeConfig) return;
            DropConnection();
            var target = _svc._factory.Create(cfg.Kind);
            try {
                await target.ConnectAsync(cfg, ct);
            } catch (Exception) when (cfg.Kind == "smb" && !ct.IsCancellationRequested) {
                // The server may only have moved: look it up by the name it
                // gave, and if it answers elsewhere, push there and keep the
                // new address. Otherwise the original failure stands.
                try { target.Dispose(); } catch { /* ignore */ }
                var moved = await _svc.RelocateSmbAsync(cfg, ct);
                if (moved == null) throw;
                target = _svc._factory.Create(moved.Kind);
                await target.ConnectAsync(moved, ct);
                _svc.CommitRelocation(cfg, moved);
                cfg = moved;
            }
            _target = target;
            _activeConfig = cfg;
            Connected = true;
            if (cfg != _remembered) {
                _remembered = cfg;
                _ = _svc.LearnAndRememberAsync(cfg, CancellationToken.None);
            }
        }

        // The last configuration remembered, so a reconnect to the same server
        // does not ask its name and rewrite the recents every time.
        private StorageConfig? _remembered;

        public void DropConnection() {
            try { _target?.Dispose(); } catch { /* ignore */ }
            _target = null;
            _activeConfig = null;
            Connected = false;
        }
    }
}
