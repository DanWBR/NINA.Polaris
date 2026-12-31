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

namespace NINA.Polaris.Services.Sky;

public enum IssCaptureState { Idle, Waiting, Pointing, Ready, Recording, Done, Failed, Cancelled }

/// <summary>A reason that ends a run, or keeps one from being scheduled. The
/// text is a fixed sentence so the client can translate it; what changes is in
/// <see cref="Detail"/>.</summary>
public sealed class IssCaptureException(string message, string? detail = null) : Exception(message) {
    public string? Detail { get; } = detail;
}

/// <summary>
/// Records one pass or transit of the ISS without the operator at the keys.
/// For a pass the mount goes to where the station will be, the tracking stops
/// and the video runs while the station crosses the frame. For a transit in
/// front of the Moon the mount goes to the Moon and follows it.
///
/// <para>The mount never goes to the Sun from here, nor anywhere by day: an
/// unattended move could sweep the Sun with an open telescope. The operator
/// points, and this only records.</para>
///
/// <para>One at a time, and kept in memory: a restart forgets it.</para>
/// </summary>
public class IssCaptureService {
    /// <summary>The name in <see cref="HostActivityService"/>.</summary>
    public const string Activity = "an ISS recording";
    /// <summary>The Sun this far down, and an unattended move is safe.</summary>
    public const double NightSunAltitudeDeg = -4;
    /// <summary>Said on every client this long before the mount moves.</summary>
    public static readonly TimeSpan Warning = TimeSpan.FromSeconds(60);

    private readonly IIssCaptureRig _rig;
    private readonly ILogger<IssCaptureService> _logger;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;

    public IssCaptureState State { get; private set; }
    public IssCaptureRequest? Request { get; private set; }
    public IssCapturePlan? Plan { get; private set; }
    public string? Error { get; private set; }
    public string? ErrorDetail { get; private set; }
    /// <summary>Things that didn't go as planned in a run that went on.</summary>
    public IReadOnlyList<string> Warnings => _warnings.ToArray();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _warnings = new();
    public IssRecording? Result { get; private set; }
    internal Task? Running { get; private set; }

    public IssCaptureService(IIssCaptureRig rig, ILogger<IssCaptureService> logger) {
        _rig = rig;
        _logger = logger;
    }

    public bool IsActive => State is IssCaptureState.Waiting or IssCaptureState.Pointing
        or IssCaptureState.Ready or IssCaptureState.Recording;

    /// <summary>Running, or about to. One that is hours away doesn't keep
    /// anything else from starting.</summary>
    public bool IsNear => IsActive && (State != IssCaptureState.Waiting
        || Plan is { } p && p.PointUtc - _rig.UtcNow < TimeSpan.FromMinutes(15));

    /// <summary>The plan for a request, or the reason there can't be one.</summary>
    public IssCapturePlan Prepare(IssCaptureRequest req) {
        var plan = _rig.Plan(req) ?? throw new IssCaptureException(
            "The ISS doesn't pass there at that time any more. Load the list again.");
        if (req.MoveMount && !CanMove(req, plan)) throw new IssCaptureException(
            "Polaris doesn't move the mount for this one, because the Sun is up. Point the telescope yourself.");
        if (req.OfSun && !req.SolarFilter) throw new IssCaptureException(
            "Confirm that the solar filter is in front of the telescope.");
        // A move needs a first solve at the very least.
        var needed = req.MoveMount ? TimeSpan.FromSeconds(90) + IssCapturePlan.CameraTime : TimeSpan.FromSeconds(20);
        if (plan.StartUtc - _rig.UtcNow < needed) throw new IssCaptureException(
            "There isn't enough time left to get ready for this one.");
        _rig.CheckReady(req, plan);
        return plan;
    }

    public static bool CanMove(IssCaptureRequest req, IssCapturePlan plan) =>
        !req.OfSun && plan.SunAltDeg < NightSunAltitudeDeg;

    public void Schedule(IssCaptureRequest req) {
        lock (_lock) {
            if (IsActive) throw new IssCaptureException("Another ISS recording is already scheduled. Cancel it first.");
            Plan = Prepare(req);
            Request = req;
            Error = ErrorDetail = null;
            Result = null;
            _warnings.Clear();
            State = IssCaptureState.Waiting;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            Running = Task.Run(() => RunAsync(req, ct));
        }
        _logger.LogInformation("ISS recording scheduled: {Kind} {Body} at {Aim:o}, {Alt:F1} deg high, az {Az:F1}, recording {Start:o} to {Stop:o}",
            req.Kind, req.Body, Plan.AimUtc, Plan.AltDeg, Plan.AzDeg, Plan.StartUtc, Plan.StopUtc);
    }

    public async Task CancelAsync() {
        Task? run;
        lock (_lock) {
            if (!IsActive) return;
            _cts?.Cancel();
            run = Running;
        }
        if (run != null) await run;
    }

    /// <summary>For the clients; null when nothing was scheduled yet.</summary>
    public object? Status() {
        if (Request is not { } req || Plan is not { } plan) return null;
        return new {
            state = State.ToString().ToLowerInvariant(),
            active = IsActive,
            kind = req.IsTransit ? "transit" : "pass",
            body = req.Body,
            eventUtc = req.Utc,
            moveMount = req.MoveMount,
            aimUtc = plan.AimUtc, altDeg = plan.AltDeg, azDeg = plan.AzDeg,
            startUtc = plan.StartUtc, stopUtc = plan.StopUtc, pointUtc = plan.PointUtc,
            error = Error, detail = ErrorDetail, warnings = Warnings,
            path = Result?.Path, frames = Result?.Frames, dropped = Result?.Dropped, middleFrame = Result?.MiddleFrame
        };
    }

    private async Task RunAsync(IssCaptureRequest req, CancellationToken ct) {
        var touched = false;
        try {
            var plan = Plan!;
            // Late enough for a fresh orbit, early enough to use it.
            await WaitUntil((req.MoveMount ? plan.PointUtc : plan.HoldUtc) - Warning - TimeSpan.FromSeconds(60), ct);
            await _rig.RefreshOrbitAsync(ct);
            Plan = plan = _rig.Plan(req) ?? throw new IssCaptureException(
                "The ISS doesn't pass there at that time any more. Load the list again.");
            if (req.MoveMount) {
                if (plan.PointUtc - Warning > _rig.UtcNow) await WaitUntil(plan.PointUtc - Warning, ct);
                _rig.Notify("warn", "The mount moves to the ISS position in a minute.");
                await WaitUntil(plan.PointUtc, ct);
            } else {
                await WaitUntil(plan.HoldUtc, ct);
            }

            _rig.CheckReady(req, plan);
            _rig.ThrowIfBusy();
            touched = true;
            await _rig.BeginAsync(req, ct);
            if (req.MoveMount) {
                State = IssCaptureState.Pointing;
                var warning = req.IsTransit
                    ? await _rig.PointAtMoonAsync(plan.HoldUtc, ct)
                    : await _rig.PointAtAsync(plan, ct);
                if (warning != null) _warnings.Enqueue(warning);
                await WaitUntil(plan.HoldUtc, ct);
                if (!req.IsTransit && await _rig.StandStillAsync(ct) is { } kept) _warnings.Enqueue(kept);
            }

            State = IssCaptureState.Ready;
            await _rig.StartCameraAsync(req, ct);
            await WaitUntil(plan.StartUtc, ct);
            State = IssCaptureState.Recording;
            _rig.StartRecording(req, plan);
            await WaitUntil(plan.StopUtc, ct);
            Result = await _rig.StopRecordingAsync(plan);
            if (Result == null) throw new IssCaptureException(
                "The camera didn't deliver any frames during the recording.");
            State = IssCaptureState.Done;
            _logger.LogInformation("ISS recorded: {Path}, {N} frames, middle at frame {F}",
                Result.Path, Result.Frames, Result.MiddleFrame);
            _rig.Notify("ok", "The ISS recording is saved.");
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            State = IssCaptureState.Cancelled;
            _logger.LogInformation("ISS recording canceled");
        } catch (Exception ex) {
            Error = ex.Message;
            ErrorDetail = (ex as IssCaptureException)?.Detail;
            State = IssCaptureState.Failed;
            _logger.LogWarning(ex, "ISS recording failed ({Detail})", ErrorDetail);
            _rig.Notify("error", "The ISS recording didn't work. SKY, ISS says why.");
        } finally {
            if (touched) {
                try { await _rig.RestoreAsync(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Putting the rig back after the ISS recording failed"); }
            }
        }
    }

    private async Task WaitUntil(DateTime utc, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        // In short steps: the host clock may be set while this waits.
        for (var left = utc - _rig.UtcNow; left > TimeSpan.Zero; left = utc - _rig.UtcNow)
            await _rig.Delay(left < TimeSpan.FromSeconds(10) ? left : TimeSpan.FromSeconds(10), ct);
    }
}

/// <param name="MiddleFrame">The frame taken nearest to the time the station
/// was due in the middle, counted from 1.</param>
public sealed record IssRecording(string Path, int Frames, int Dropped, int MiddleFrame);

/// <summary>What <see cref="IssCaptureService"/> needs from the rig, apart so
/// that the order and the times of a run can be tested without one.</summary>
public interface IIssCaptureRig {
    DateTime UtcNow { get; }
    Task Delay(TimeSpan time, CancellationToken ct);
    IssCapturePlan? Plan(IssCaptureRequest req);
    Task RefreshOrbitAsync(CancellationToken ct);
    /// <summary>Throws when the devices, the floor or the safety guard say no.</summary>
    void CheckReady(IssCaptureRequest req, IssCapturePlan plan);
    void ThrowIfBusy();
    /// <summary>Notes how the rig was found, and stops the guider and the stream.</summary>
    Task BeginAsync(IssCaptureRequest req, CancellationToken ct);
    /// <summary>These three return a sentence when it isn't as good as planned.</summary>
    Task<string?> PointAtAsync(IssCapturePlan plan, CancellationToken ct);
    Task<string?> PointAtMoonAsync(DateTime deadline, CancellationToken ct);
    Task<string?> StandStillAsync(CancellationToken ct);
    Task StartCameraAsync(IssCaptureRequest req, CancellationToken ct);
    void StartRecording(IssCaptureRequest req, IssCapturePlan plan);
    Task<IssRecording?> StopRecordingAsync(IssCapturePlan plan);
    Task RestoreAsync();
    void Notify(string kind, string text);
}
