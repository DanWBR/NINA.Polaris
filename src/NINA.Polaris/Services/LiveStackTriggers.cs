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

namespace NINA.Polaris.Services;

/// <summary>
/// Per-rig auto re-focus + auto re-center policy applied during live
/// stacking. Each trigger threshold = 0 means "disabled" (so the
/// settings record stays a simple flat shape that round-trips cleanly
/// through JSON / EquipmentEndpoints PUT). Multiple triggers per axis
/// (refocus / recenter) are OR'd, first one to cross fires.
///
/// Hosted on <see cref="EquipmentProfile.LiveStackTriggers"/>;
/// <see cref="LiveStackTriggersService"/> reads it at startup + on rig
/// activation (via the <see cref="ProfileService.EquipmentProfileActivated"/>
/// event added in PH2X-2).
/// </summary>
public class LiveStackTriggers {
    // ----- Auto re-focus block -----

    /// <summary>Master switch. When false, every refocus trigger is a no-op.</summary>
    public bool RefocusEnabled { get; set; }

    /// <summary>Trigger refocus when integrated-frame counter has advanced by this much
    /// since the last refocus. 0 = disabled.</summary>
    public int RefocusEveryNFrames { get; set; }

    /// <summary>Trigger refocus when this many minutes have elapsed
    /// since the last refocus (UTC). 0 = disabled.</summary>
    public int RefocusEveryMinutes { get; set; }

    /// <summary>Trigger refocus when |Camera.Temperature - snapshotAtLastRefocus|
    /// crosses this threshold (°C). 0 = disabled. Sensor temperature
    /// for cooled cams; ambient where reported.</summary>
    public double RefocusTempDeltaC { get; set; }

    /// <summary>Trigger refocus when the integrated frame's median HFR
    /// is ≥ this % above the HFR measured immediately after the last
    /// successful AF run. 0 = disabled.</summary>
    public double RefocusHfrIncreasePercent { get; set; }

    /// <summary>Per-AF-run overrides passed when the orchestrator calls
    /// <see cref="AutoFocusService.Start"/>. AFPORT: all-null by default so
    /// triggered refocus follows the rig's AutoFocus profile settings; old
    /// profiles that persisted explicit values keep them as overrides.</summary>
    public AutoFocusRequest RefocusRequest { get; set; } = new();

    // ----- Auto re-center block -----

    public bool RecenterEnabled { get; set; }

    /// <summary>Frames since last recenter. 0 = disabled.</summary>
    public int RecenterEveryNFrames { get; set; }

    /// <summary>Minutes since last recenter. 0 = disabled.</summary>
    public int RecenterEveryMinutes { get; set; }

    /// <summary>Recenter when a per-frame plate-solve detects drift
    /// ≥ this many arcsec from the reference RA/Dec. 0 = disabled.
    /// Warning: this means a plate-solve per frame, heavy on RPi 4.
    /// Default off; user opts in.</summary>
    public double RecenterDriftArcsec { get; set; }

    /// <summary>Convergence tolerance passed to <see cref="SlewCenterService.StartJob"/>.</summary>
    public double RecenterToleranceArcsec { get; set; } = 30;

    // ----- Auto dither block (ASIAIR-style: dither every N frames) -----

    /// <summary>Master switch for dithering during live stacking. On by
    /// default (ASIAIR parity) — dithering between subs is almost always
    /// wanted to break up walking noise; it's a no-op when not guiding.</summary>
    public bool DitherEnabled { get; set; } = true;

    /// <summary>Dither after the integrated-frame counter advances by this
    /// much since the last dither. 0 = disabled. Routed through the active
    /// guider (native or external PHD2); a no-op when not guiding.</summary>
    public int DitherEveryNFrames { get; set; } = 3;

    /// <summary>Random dither offset in guide-camera pixels.</summary>
    public double DitherPixels { get; set; } = 5.0;

    /// <summary>Dither only in RA (for mounts with sloppy Dec backlash).</summary>
    public bool DitherRaOnly { get; set; }

    /// <summary>Settle tolerance (px) / min settled time (s) / hard timeout (s),
    /// passed to the guider's dither so the next frame waits for the star to
    /// settle, exactly like the AUTORUN sequencer.</summary>
    public double DitherSettlePixels { get; set; } = 1.5;
    public int DitherSettleTime { get; set; } = 3;
    public int DitherSettleTimeout { get; set; } = 60;

    // ----- One-shot "before starting stack" prep -----

    /// <summary>When true, the LIVE tab's "Stack ON" handler triggers
    /// an auto-focus run before the first frame is accepted. Distinct
    /// from <see cref="RefocusEnabled"/> (which fires DURING the stack);
    /// this is a one-time warm-up so the operator doesn't have to
    /// manually click Auto Focus before clicking Stack. Skipped silently
    /// when no focuser is connected.</summary>
    public bool RefocusOnStart { get; set; }

    /// <summary>When true, the LIVE tab's "Stack ON" handler triggers
    /// a slew + plate-solve recenter on the current target before the
    /// first frame is accepted. Useful when the operator drove the
    /// mount manually and wants Polaris to re-center precisely before
    /// stacking commits to that pointing. Skipped silently when no
    /// mount target is set.</summary>
    public bool RecenterOnStart { get; set; }

    // ----- Partial-stack checkpoints + auto-stop -----

    /// <summary>Save a checkpoint (a MASTER FITS of the running stack)
    /// every this many integrated frames. 0 = disabled.</summary>
    public int CheckpointEveryNFrames { get; set; }

    /// <summary>Save a checkpoint every this many minutes of integration
    /// time (frozen while paused). 0 = disabled. On for a new rig, so that a
    /// crash or a power cut costs minutes and not the stack; by time because a
    /// cadence in frames would write all the time with subs of 1 s.</summary>
    public int CheckpointEveryMinutes { get; set; } = 10;

    /// <summary>Keep only the most recent N checkpoint files per session
    /// on disk; older ones are pruned as new ones land. 0 = keep all.</summary>
    public int CheckpointKeepLast { get; set; } = 2;

    /// <summary>Stop the LIVE capture loop automatically once the
    /// cumulative stack SNR reaches the rig's Target SNR. Off by default;
    /// a no-op when no Target SNR is set.</summary>
    public bool AutoStopAtTargetSnr { get; set; }
}