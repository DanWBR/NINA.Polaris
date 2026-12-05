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
using System.Globalization;

namespace NINA.Polaris.Services;

/// <summary>
/// CLOCK-1: lets the browser nudge the server's wall clock when the
/// host is offline (no NTP) and the Pi has no RTC backup battery. The
/// client sends its own UTC; the server applies it via
/// <c>timedatectl set-time</c>.
///
/// The same call carries the browser's IANA timezone, applied with
/// <c>timedatectl set-timezone</c>. The SBC images ship as UTC and nothing
/// ever moved them, so on every rig outside UTC the saved FITS carried a
/// DATE-LOC identical to DATE-UTC and the astronomical session-date folder
/// rolled hours early or late. The browser is the only party that knows
/// where the operator actually is, and it is already telling us the time.
///
/// Linux only. The .deb postinst installs a polkit rule
/// (50-polaris-clock.rules) so the polaris service user can call
/// <c>org.freedesktop.timedate1.set-time</c> without a password
/// prompt. On Windows the service refuses + the UI tells the user to
/// use the OS clock settings or NTP instead.
///
/// Time changes are user-initiated only, never silent: jumping the
/// wall clock during a running sequence wrecks frame timestamps + can
/// confuse PHD2's settle / dither timing. The frontend surfaces a
/// chip when the skew crosses 30s and the user clicks Sync
/// explicitly.
/// </summary>
public class ClockSyncService {
    private readonly ILogger<ClockSyncService> _logger;

    /// <summary>One sync at a time.
    ///
    /// systemd-timedated serialises its own D-Bus calls and answers a second
    /// caller with "Failed to set time: Previous request is not finished,
    /// refusing", which reached the operator as a red error toast for what is
    /// really a harmless collision. The client already disables its button
    /// while a sync is in flight, but that flag lives in ONE browser tab:
    /// a phone and a laptop both watching the same rig each think they are
    /// the only one. The gate has to be here, where the host is.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>How long a second caller waits for the first to finish. The
    /// whole operation is capped at 3s (show) + 3s (set-ntp off) + 5s
    /// (set-time) + 3s (set-ntp back on), so this is long enough to swallow a
    /// real overlap and short enough that a wedged timedatectl does not hold
    /// the request open.</summary>
    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(16);

    public ClockSyncService(ILogger<ClockSyncService> logger) {
        _logger = logger;
    }

    /// <summary>Raised after the host clock was set from a client. Anything
    /// that read the clock before then (the mount's once-a-night prompt, the
    /// time already sent to a mount) may have used a wrong date.</summary>
    public event Action? ClockSet;

    /// <summary>True when the platform exposes a way to set the wall
    /// clock from a service. Linux + timedatectl only for v1.</summary>
    public bool IsSupported => OperatingSystem.IsLinux();

    /// <summary>Current server wall clock in UTC. Cheap; called by the
    /// 1Hz status stream.</summary>
    public DateTime ServerUtcNow() => DateTime.UtcNow;

    /// <summary>The host's current timezone, as an IANA id on Linux ("UTC" on
    /// a stock image). Surfaced so the UI can show what the rig believes and
    /// offer to push the browser's zone.</summary>
    public string CurrentTimeZoneId => TimeZoneInfo.Local.Id;

    /// <summary>
    /// Set the system wall clock to the provided UTC. Returns a
    /// ClockSyncResult with the post-sync time and a sanity-check
    /// skew (computed from a final DateTime.UtcNow after the
    /// timedatectl call returns).
    ///
    /// Refuses on non-Linux, on missing timedatectl, and when the
    /// provided UTC is more than 10 years off (defends against the
    /// client clock being itself broken).
    ///
    /// <paramref name="clientTimeZone"/> is the browser's IANA id
    /// (Intl.DateTimeFormat().resolvedOptions().timeZone). Optional, and
    /// applied best-effort: an unknown zone must not cost the user the clock
    /// sync they actually asked for.
    /// </summary>
    public async Task<ClockSyncResult> SetUtcAsync(DateTime clientUtc,
            string? clientTimeZone = null, CancellationToken ct = default) {
        if (!IsSupported) {
            return ClockSyncResult.Fail("Clock sync is Linux-only. "
                + "On this platform use the OS clock settings or NTP.");
        }
        var sanity = Math.Abs((clientUtc - DateTime.UtcNow).TotalDays);
        if (sanity > 3650) {
            return ClockSyncResult.Fail("Refusing: client UTC is more "
                + $"than 10 years off ({sanity:F0} days). Check the "
                + "device clock first.");
        }

        // Serialise: see the comment on _gate. The wait is deliberate rather
        // than a busy-reject, because two clients pressing Sync seconds apart
        // both want the same thing and both should get it.
        if (!await _gate.WaitAsync(GateWait, ct)) {
            _logger.LogWarning("clock sync: another sync still running after {S}s",
                GateWait.TotalSeconds);
            return ClockSyncResult.Fail(
                "Another clock sync is still running on the host. "
                + "Wait a few seconds and try again.");
        }
        try {
            return await SetUtcCoreAsync(clientUtc, clientTimeZone, ct);
        } finally {
            _gate.Release();
        }
    }

    /// <summary>Whether the host can keep its clock on internet time, whether
    /// that is switched on, and whether it has reached a time server.</summary>
    public async Task<NtpStatus> GetNtpStatusAsync(CancellationToken ct = default) {
        if (!IsSupported) return NtpStatus.None;
        try {
            var r = await RunAsync("timedatectl", "show -p CanNTP -p NTP -p NTPSynchronized", ct,
                ignoreExit: true, timeoutMs: 3_000);
            return r.ExitCode == 0 ? ParseNtpShow(r.Stdout) : NtpStatus.None;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            _logger.LogDebug(ex, "timedatectl show failed");
            return NtpStatus.None;
        }
    }

    /// <summary>Reads the <c>KEY=yes|no</c> lines of <c>timedatectl show</c>.</summary>
    internal static NtpStatus ParseNtpShow(string? stdout) {
        var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (stdout ?? "").Split('\n')) {
            var line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq > 0 && line[(eq + 1)..].Equals("yes", StringComparison.OrdinalIgnoreCase))
                on.Add(line[..eq]);
        }
        return new NtpStatus(on.Contains("CanNTP"), on.Contains("NTP"), on.Contains("NTPSynchronized"));
    }

    /// <summary>Turn internet time on or off (<c>timedatectl set-ntp</c>).
    /// Returns the status afterwards, or an error.</summary>
    public async Task<(NtpStatus Status, string? Error)> SetNtpAsync(bool enable, CancellationToken ct = default) {
        if (!IsSupported) return (NtpStatus.None, "Internet time can only be switched here on Linux hosts.");
        if (!await _gate.WaitAsync(GateWait, ct))
            return (await GetNtpStatusAsync(ct), "Another clock change is still running on the host. Try again in a few seconds.");
        try {
            var r = await RunAsync("timedatectl", enable ? "set-ntp true" : "set-ntp false", ct,
                ignoreExit: true, timeoutMs: 5_000);
            var status = await GetNtpStatusAsync(ct);
            if (r.ExitCode != 0) {
                var err = r.Stderr?.Trim();
                _logger.LogWarning("timedatectl set-ntp {On} failed: {Err}", enable, err);
                return (status, "timedatectl set-ntp failed: " + (string.IsNullOrEmpty(err) ? "unknown error" : err));
            }
            _logger.LogInformation("Internet time (NTP) turned {State} from Settings", enable ? "on" : "off");
            return (status, null);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            return (await GetNtpStatusAsync(ct), "timedatectl did not answer in 5 s.");
        } finally {
            _gate.Release();
        }
    }

    /// <summary>The actual sync, run under <see cref="_gate"/>.</summary>
    private async Task<ClockSyncResult> SetUtcCoreAsync(DateTime clientUtc,
            string? clientTimeZone, CancellationToken ct) {

        // The zone has to move BEFORE the clock. set-time below parses its
        // argument in the machine's LOCAL zone, so changing the zone afterwards
        // would leave the wall clock off by the difference between the old and
        // the new offset.
        string? appliedZone = null;
        if (!string.IsNullOrWhiteSpace(clientTimeZone)) {
            appliedZone = await ApplyTimeZoneAsync(clientTimeZone.Trim(), ct);
        }

        // A host already on internet time keeps it: a phone's clock is not
        // better than a time server.
        var ntp = await GetNtpStatusAsync(ct);
        if (ntp.Enabled && ntp.Synchronized) {
            return ClockSyncResult.Fail("The host clock follows internet time (NTP) and is in sync. "
                + "Turn internet time off in Settings, Clock, to set it from this device instead.");
        }
        try {
            return await SetClockAsync(clientUtc, appliedZone, ct);
        } finally {
            // set-time needs NTP off. Put it back when it was on, so a host
            // that is only offline for now goes back to internet time.
            if (ntp.Enabled) {
                try {
                    await RunAsync("timedatectl", "set-ntp true", CancellationToken.None,
                        ignoreExit: true, timeoutMs: 3_000);
                } catch (Exception ex) {
                    _logger.LogWarning(ex, "clock sync: could not turn internet time back on");
                }
            }
        }
    }

    private async Task<ClockSyncResult> SetClockAsync(DateTime clientUtc, string? appliedZone,
            CancellationToken ct) {

        // IMPORTANT: `timedatectl set-time "YYYY-MM-DD HH:MM:SS"` parses
        // the wall-clock string in the machine's LOCAL timezone, NOT UTC
        // (there is no UTC flag for set-time). Feeding it a UTC stamp on a
        // Pi whose timezone is, say, America/Sao_Paulo (UTC-3) sets the
        // clock 3h off -- exactly the +10800s skew reported in the field.
        // So convert the client's UTC instant to this host's local time
        // before formatting. SpecifyKind(Utc) guards against the JSON
        // binder handing us a Local-kind DateTime: the numeric value is
        // always the UTC wall clock the browser sent (new Date().toISOString()),
        // and ToLocalTime() then applies the host's offset.
        var localStamp = DateTime.SpecifyKind(clientUtc, DateTimeKind.Utc)
            .ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        try {
            // Two-step: NTP can hold the clock, so disable it first if
            // running (SetUtcCoreAsync turns it back on afterwards when it
            // was on). Best-effort, ignore failure. 3s timeout: timedatectl
            // either responds fast OR is blocked on PolicyKit, in which
            // case waiting longer just keeps the browser fetch hanging.
            await RunAsync("timedatectl", "set-ntp false", ct,
                ignoreExit: true, timeoutMs: 3_000);
            // 5s timeout on set-time. PolicyKit grants (or denies) the
            // action immediately when our rule matches; anything slower
            // than this means the rule isn't installed and a polkit auth
            // agent is waiting for a password we can't provide. Better
            // to fail fast with a clear message than have the browser
            // timeout with a generic 'Network error'.
            var setResult = await RunAsync("timedatectl",
                $"set-time \"{localStamp}\"", ct, timeoutMs: 5_000);
            if (setResult.ExitCode != 0) {
                _logger.LogWarning("timedatectl set-time failed: {Err}",
                    setResult.Stderr);
                // Detect the canonical polkit denial messages so the toast
                // can point the user at the missing rule file instead of
                // dumping the raw 'Failed to set time: ...' line.
                var stderr = setResult.Stderr?.Trim() ?? "";
                var likelyPolkit =
                    stderr.Contains("Not authorized", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("authentication", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("polkit", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("interactive", StringComparison.OrdinalIgnoreCase);
                if (likelyPolkit) {
                    return ClockSyncResult.Fail(
                        "Permission denied by PolicyKit. Install the "
                        + "Polaris polkit rule: copy "
                        + "/etc/polkit-1/rules.d/50-polaris-clock.rules "
                        + "from the Polaris .deb (or run "
                        + "'sudo apt install --reinstall polaris'). Detail: "
                        + (string.IsNullOrEmpty(stderr) ? "(no stderr)" : stderr));
                }
                return ClockSyncResult.Fail(
                    "timedatectl set-time failed: "
                    + (string.IsNullOrEmpty(stderr)
                        ? "unknown error (check polkit rule)"
                        : stderr));
            }
            // Confirm the change took. Round-trip skew should now be
            // tiny (sub-second + whatever drift happened during the
            // call itself).
            var after = DateTime.UtcNow;
            var newSkew = (after - clientUtc).TotalSeconds;
            _logger.LogInformation("Clock synced from client. "
                + "Old skew was substantial; post-sync residual {Skew:F2}s",
                newSkew);
            try { ClockSet?.Invoke(); }
            catch (Exception ex) { _logger.LogWarning(ex, "clock sync: a ClockSet handler failed"); }
            return new ClockSyncResult(
                Ok: true,
                Error: null,
                ServerUtcNow: after,
                ResidualSkewSeconds: newSkew,
                TimeZoneId: appliedZone ?? CurrentTimeZoneId);
        } catch (OperationCanceledException) {
            return ClockSyncResult.Fail("Cancelled");
        } catch (Exception ex) {
            _logger.LogError(ex, "Clock sync failed");
            return ClockSyncResult.Fail("Clock sync failed: " + ex.Message);
        }
    }

    /// <summary>Set the host timezone on its own, without touching the wall
    /// clock. Returns the id now in force, or null when nothing was applied.
    ///
    /// Serialised on the same gate as a clock sync: systemd-timedated refuses
    /// a second caller while the first is in flight.</summary>
    public async Task<string?> SetTimeZoneAsync(string id, CancellationToken ct = default) {
        if (!IsSupported) return null;
        if (!await _gate.WaitAsync(GateWait, ct)) {
            _logger.LogWarning("set timezone: another clock operation still running");
            return null;
        }
        try {
            return await ApplyTimeZoneAsync((id ?? "").Trim(), ct);
        } finally {
            _gate.Release();
        }
    }

    /// <summary>Point the host at the browser's IANA timezone. Returns the id
    /// now in force, or null when nothing was applied.
    ///
    /// Best-effort on purpose: this rides along with a clock sync the user
    /// asked for, and a zone the host has never heard of is no reason to leave
    /// the clock wrong. Failures are logged, not raised.</summary>
    private async Task<string?> ApplyTimeZoneAsync(string id, CancellationToken ct) {
        if (!IsPlausibleTimeZoneId(id)) {
            _logger.LogWarning("clock sync: ignoring implausible timezone id {Id}", id);
            return null;
        }
        try {
            TimeZoneInfo.FindSystemTimeZoneById(id);
        } catch (Exception ex) {
            _logger.LogWarning("clock sync: this host has no timezone {Id} ({Msg}). "
                + "Install tzdata to widen the zoneinfo database.", id, ex.Message);
            return null;
        }
        // Already there: skip the write, the way every other system-touching
        // path here does, so a per-sync no-op never reaches timedated.
        if (string.Equals(TimeZoneInfo.Local.Id, id, StringComparison.Ordinal)) return id;

        var res = await RunAsync("timedatectl", $"set-timezone {id}", ct, timeoutMs: 5_000);
        if (res.ExitCode != 0) {
            _logger.LogWarning("timedatectl set-timezone {Id} failed: {Err}",
                id, res.Stderr?.Trim());
            return null;
        }
        // The runtime caches the local zone on first use, so without this the
        // running process keeps stamping DATE-LOC and the session-date folder
        // with the OLD offset until someone restarts Polaris.
        TimeZoneInfo.ClearCachedData();
        _logger.LogInformation("Host timezone set to {Id} from the browser", id);
        return id;
    }

    /// <summary>IANA ids only: letters, digits, '/', '_', '+' and '-'. Keeps
    /// anything that could carry a surprise into the timedatectl argument out,
    /// and rejects the shapes no real zone id has.</summary>
    internal static bool IsPlausibleTimeZoneId(string? id) {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64) return false;
        foreach (var c in id) {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('/' or '_' or '+' or '-')) return false;
        }
        return !id.StartsWith('/') && !id.EndsWith('/') && !id.Contains("..");
    }

    private async Task<ProcessResult> RunAsync(string fileName, string args,
            CancellationToken ct, bool ignoreExit = false, int timeoutMs = 5_000) {
        var psi = new ProcessStartInfo {
            FileName = fileName,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Start();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try {
            await p.WaitForExitAsync(cts.Token);
        } catch (OperationCanceledException) {
            try { p.Kill(); } catch { }
            throw;
        }
        var stdout = await p.StandardOutput.ReadToEndAsync();
        var stderr = await p.StandardError.ReadToEndAsync();
        if (!ignoreExit && p.ExitCode != 0) {
            _logger.LogDebug("{Cmd} {Args} -> exit {Code}, stderr: {Err}",
                fileName, args, p.ExitCode, stderr);
        }
        return new ProcessResult(p.ExitCode, stdout, stderr);
    }

    private record ProcessResult(int ExitCode, string Stdout, string Stderr);
}

/// <summary>Internet time on the host: <c>Available</c> when an NTP service is
/// installed, <c>Enabled</c> when it is switched on, <c>Synchronized</c> when it
/// has reached a time server.</summary>
public record NtpStatus(bool Available, bool Enabled, bool Synchronized) {
    public static readonly NtpStatus None = new(false, false, false);
}

public record ClockSyncResult(
    bool Ok,
    string? Error,
    DateTime ServerUtcNow,
    double ResidualSkewSeconds,
    string? TimeZoneId = null
) {
    public static ClockSyncResult Fail(string error) => new(
        Ok: false,
        Error: error,
        ServerUtcNow: DateTime.UtcNow,
        ResidualSkewSeconds: 0);
}