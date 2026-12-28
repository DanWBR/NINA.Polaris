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

namespace NINA.Polaris.Services.Sequencer.Triggers;

/// <summary>
/// Fire the existing MeridianFlipService routine when the mount approaches
/// the meridian. The service handles pausing guiding, slewing, plate-solve
/// recenter, and resuming guiding.
/// </summary>
public class MeridianFlipTrigger : SequenceTrigger {
    public override string Type => "MeridianFlip";

    /// <summary>Target right ascension in decimal hours (J2000). The trigger needs
    /// this both to time the flip and to re-center after.</summary>
    public double RaHours { get; set; }
    public double DecDeg { get; set; }

    public override Task<bool> ShouldFireAsync(SequenceContext ctx, CancellationToken ct) {
        return Task.FromResult(ctx.MeridianFlip.ShouldFlipNow(RaHours, DecDeg));
    }

    public override async Task ExecuteAsync(SequenceContext ctx, CancellationToken ct) {
        await ctx.MeridianFlip.ExecuteFlipAsync(RaHours, DecDeg, ct);
    }
}

/// <summary>Dither every N frames captured: with the active guider, or with the
/// mount when the rig allows it and no guider is in use. The node owns
/// only the "where" (its presence in the tree) and the cadence
/// (<see cref="EveryNFrames"/>); the dither AMOUNT and settle parameters come from
/// the global dither config (<c>EquipmentProfile.DitherProfile</c>), so there is
/// one place to tune dither for LIVE, AUTORUN and the sequencer. The legacy
/// per-node Pixels/Settle* fields are kept for serialization back-compat but are
/// no longer read.</summary>
public class DitherAfterNExposuresTrigger : SequenceTrigger {
    public override string Type => "DitherAfterNExposures";
    public int EveryNFrames { get; set; } = 3;
    [System.Text.Json.Serialization.JsonIgnore] public double Pixels { get; set; } = 5.0;
    [System.Text.Json.Serialization.JsonIgnore] public bool RaOnly { get; set; } = false;
    [System.Text.Json.Serialization.JsonIgnore] public double SettlePixels { get; set; } = 1.5;
    [System.Text.Json.Serialization.JsonIgnore] public int SettleTimeSeconds { get; set; } = 10;
    [System.Text.Json.Serialization.JsonIgnore] public int SettleTimeoutSeconds { get; set; } = 40;

    public override Task<bool> ShouldFireAsync(SequenceContext ctx, CancellationToken ct) {
        // Reads the ACTIVE guider. Testing PHD2 here meant a native-guider rig
        // never dithered: the trigger reported "not guiding" all night while
        // the guider was in fact guiding perfectly well.
        if (EveryNFrames <= 0) return Task.FromResult(false);
        bool byMount = ctx.Barrier?.Mount?.StandsInFor(ctx.Guider) == true;
        if (!byMount && (!ctx.Guider.IsConnected || !ctx.Guider.IsGuiding)) return Task.FromResult(false);
        var key = $"Dither:{Id}:last";
        var last = ctx.Scratch.TryGetValue(key, out var v) ? (int)v : 0;
        if (ctx.FramesCompleted - last >= EveryNFrames) {
            ctx.Scratch[key] = ctx.FramesCompleted;
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public override async Task ExecuteAsync(SequenceContext ctx, CancellationToken ct) {
        // Dither AMOUNT + settle come from the global dither config; this node
        // contributes only the cadence (EveryNFrames).
        var g = ctx.Profiles.ActiveEquipmentProfile?.EffectiveDither
                ?? new NINA.Polaris.Services.DitherSettings();
        // Multi-camera: the barrier owns the dither cadence (driven by the
        // slowest camera) and dithers for every camera; hand it our params and
        // skip here so we don't dither twice or move the mount mid-sub on
        // another camera. Single-camera keeps the direct dither.
        ctx.Barrier.ConfigureCadence(EveryNFrames, new NINA.Polaris.Services.DitherParams(
            g.Pixels, g.RaOnly, g.SettlePixels, g.SettleTime, g.SettleTimeout));
        if (ctx.Barrier.OwnsDither) return;
        if (ctx.Barrier.Mount is { } mount && mount.StandsInFor(ctx.Guider)) {
            await mount.DitherAsync(g.Pixels, g.RaOnly, g.SettleTime, ct);
            return;
        }
        await ctx.Guider.DitherAsync(g.Pixels, g.RaOnly, g.SettlePixels, g.SettleTime, g.SettleTimeout);
    }
}

/// <summary>
/// Periodically plate-solve the current pointing; if the offset from the
/// configured target exceeds <see cref="ToleranceArcsec"/>, kick off a
/// Slew &amp; Center to correct it.
/// </summary>
public class CenterAfterDriftTrigger : SequenceTrigger {
    public override string Type => "CenterAfterDrift";
    public double RaHours { get; set; }
    public double DecDeg { get; set; }
    public int CheckEveryNFrames { get; set; } = 10;
    public double ToleranceArcsec { get; set; } = 60;

    public override Task<bool> ShouldFireAsync(SequenceContext ctx, CancellationToken ct) {
        if (CheckEveryNFrames <= 0) return Task.FromResult(false);
        var key = $"DriftCheck:{Id}:last";
        var last = ctx.Scratch.TryGetValue(key, out var v) ? (int)v : 0;
        if (ctx.FramesCompleted - last >= CheckEveryNFrames) {
            ctx.Scratch[key] = ctx.FramesCompleted;
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public override async Task ExecuteAsync(SequenceContext ctx, CancellationToken ct) {
        var job = ctx.SlewCenter.StartJob(RaHours, DecDeg, ToleranceArcsec);
        while (true) {
            ct.ThrowIfCancellationRequested();
            var status = ctx.SlewCenter.GetJob(job.Id);
            if (status == null) throw new InvalidOperationException("Slew & Center job vanished");
            if (status.State == SlewCenterState.Centered) return;
            if (status.State == SlewCenterState.Failed) {
                ctx.Logger.LogWarning("CenterAfterDrift: re-center failed: {Err}", status.Error);
                return; // soft fail, don't abort the sequence on a flaky solve
            }
            if (status.State == SlewCenterState.Cancelled) return;
            await Task.Delay(500, ct);
        }
    }
}

/// <summary>
/// Watchdog that flips <see cref="SequenceContext.AbortRequested"/> when the
/// safety monitor or the weather station says it is unsafe, the weather goes
/// out of bounds, or critical equipment disconnects mid-run.
/// Containers honour AbortRequested between every step.
/// </summary>
public class SafetyTrigger : SequenceTrigger {
    public override string Type => "Safety";
    public double? MaxCloudCoverPercent { get; set; } = 70;
    public double? MaxWindSpeedKph { get; set; } = 50;
    /// <summary>If true, abort when the mount reports disconnected.</summary>
    public bool RequireMountConnected { get; set; } = true;
    /// <summary>If true, abort when the safety monitor says it is unsafe or
    /// stops answering, or when the weather station's own status is unsafe
    /// (see <see cref="SafetyState"/>).</summary>
    public bool UseSafetyMonitor { get; set; } = true;

    public override Task<bool> ShouldFireAsync(SequenceContext ctx, CancellationToken ct) {
        // We "fire" once when conditions go bad; the actual ExecuteAsync sets the abort.
        var reason = EvaluateUnsafe(ctx);
        if (reason != null) ctx.Scratch[$"Safety:{Id}:reason"] = reason;
        return Task.FromResult(reason != null);
    }

    public override Task ExecuteAsync(SequenceContext ctx, CancellationToken ct) {
        if (ctx.Scratch.TryGetValue($"Safety:{Id}:reason", out var r) && r is string reason) {
            ctx.AbortRequested = true;
            ctx.AbortReason = reason;
            ctx.Logger.LogError("Safety trigger fired: {Reason}", reason);
        }
        return Task.CompletedTask;
    }

    private string? EvaluateUnsafe(SequenceContext ctx) {
        if (RequireMountConnected && (ctx.Equipment.Telescope == null || !ctx.Equipment.Telescope.IsConnected))
            return "Mount disconnected";
        if (UseSafetyMonitor && SafetyState.UnsafeReason(ctx.Equipment) is string unsafeReason)
            return unsafeReason;
        var w = ctx.Equipment.Weather;
        if (w == null) return null;
        if (MaxCloudCoverPercent.HasValue && w.CloudCover > MaxCloudCoverPercent.Value)
            return $"Cloud cover {w.CloudCover}% > {MaxCloudCoverPercent.Value}%";
        if (MaxWindSpeedKph.HasValue && w.WindSpeed > MaxWindSpeedKph.Value)
            return $"Wind {w.WindSpeed} km/h > {MaxWindSpeedKph.Value} km/h";
        return null;
    }
}