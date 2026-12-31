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

using NINA.Polaris.Services.Planetary;
using NINA.Polaris.Services.Sequencer;

namespace NINA.Polaris.Services;

/// <summary>
/// UPDGATE: one answer to "is this host in the middle of something the
/// operator would hate to lose?".
///
/// <para>The question kept being asked implicitly and answered differently in
/// each place. On 2026-07-31 the self-update took it for granted: the operator
/// pressed Update during a live session and the journal shows the service
/// stopped at 20:38:44 and came back at 20:39:46, a minute of imaging gone.
/// From the tablet it looked like the board had rebooted.</para>
///
/// <para>Deliberately a LIST of names rather than a boolean: refusing an
/// action is only tolerable when it says what it is protecting, and "a live
/// stack and a running sequence" is the difference between the operator
/// cancelling and the operator overriding on purpose.</para>
///
/// <para>What counts as activity is anything a process restart would break
/// beyond repair (a night of frames, a running sequence, a recording in
/// progress). A connected camera or a mount that is merely tracking does NOT
/// count: those reconnect on their own, and blocking updates on them would
/// mean never being able to update.</para>
/// </summary>
public class HostActivityService {
    private readonly SequenceEngine _sequence;
    private readonly AdvancedSequenceEngine _adv;
    private readonly LiveCaptureService _liveCapture;
    private readonly LiveStackingService _liveStack;
    private readonly VideoRecordingService _video;
    private readonly AutoFocusService _autoFocus;
    private readonly NINA.Polaris.Services.Focus.FilterFocusSweepService _focusSweep;
    private readonly CameraStreamService _stream;
    private readonly NINA.Polaris.Services.Mosaic.MosaicRunService? _mosaic;
    private readonly NINA.Polaris.Services.Plan.PlanRunnerService? _plan;
    private readonly NINA.Polaris.Services.Sky.IssCaptureService? _iss;

    public HostActivityService(SequenceEngine sequence,
                               AdvancedSequenceEngine adv,
                               LiveCaptureService liveCapture,
                               LiveStackingService liveStack,
                               VideoRecordingService video,
                               AutoFocusService autoFocus,
                               NINA.Polaris.Services.Focus.FilterFocusSweepService focusSweep,
                               CameraStreamService stream,
                               NINA.Polaris.Services.Mosaic.MosaicRunService? mosaic = null,
                               NINA.Polaris.Services.Plan.PlanRunnerService? plan = null,
                               NINA.Polaris.Services.Sky.IssCaptureService? iss = null) {
        _plan = plan;
        _iss = iss;
        _sequence = sequence;
        _adv = adv;
        _liveCapture = liveCapture;
        _liveStack = liveStack;
        _video = video;
        _autoFocus = autoFocus;
        _focusSweep = focusSweep;
        _stream = stream;
        _mosaic = mosaic;
    }

    /// <summary>Human-readable names of what is running right now, empty when
    /// the host is idle. Ordered by how much a restart would cost.</summary>
    public IReadOnlyList<string> Current() {
        var busy = new List<string>();
        try {
            if (_iss?.IsNear == true) busy.Add(NINA.Polaris.Services.Sky.IssCaptureService.Activity);
            if (_video.IsRecording) busy.Add("a video recording");
            if (_sequence.State != SequenceState.Idle) busy.Add("a sequence (AUTORUN)");
            // PLAN compiles down to the advanced engine, so this covers both.
            if (_adv.State != AdvancedSequenceState.Idle) busy.Add("a sequence (PLAN / ADV)");
            if (_mosaic?.IsRunning == true) busy.Add("a mosaic (MOSAIC)");
            if (_liveCapture.IsRunning) busy.Add("the LIVE capture loop");
            if (_liveStack.IsRunning) busy.Add("live stacking");
            if (_autoFocus.State != AutoFocusState.Idle) busy.Add("auto-focus");
            // A per-filter run counts while it is going AND while its results
            // are still unapplied: those points cost real sky time and a
            // restart would throw them away, which is exactly what this class
            // is for. Between filters auto-focus above reads Idle, so this is
            // not covered by it.
            if (_focusSweep.State != NINA.Polaris.Services.Focus.FilterFocusSweepState.Idle
                    || _focusSweep.HasPendingResults)
                busy.Add("a per-filter focus run");
            // The stream is last and is the one soft entry: losing it costs a
            // click, not data. It is listed because a restart DOES kill it and
            // the operator should not be surprised.
            if (_stream.IsRunning) busy.Add(CameraStream);
        } catch {
            // A service that throws while being asked is not a reason to let a
            // restart through blind; treat the unknown as busy.
            busy.Add("an unknown activity (a service did not answer)");
        }
        return busy;
    }

    internal const string CameraStream = "the camera stream";

    public bool IsBusy => Current().Count > 0;

    /// <summary>The UI tab that shows what is running, so a client that opens
    /// mid-session lands on it instead of the default screen. Null while the
    /// host is idle. The order picks the activity that owns the session:
    /// an auto-focus inside an AUTORUN run opens AUTORUN, not FOCUS.</summary>
    public string? ActivePanel() {
        try {
            if (_iss?.IsNear == true) return "iss";
            return PickPanel(
                video: _video.IsRecording,
                mosaic: _mosaic?.IsRunning == true,
                plan: _plan?.IsRunning == true,
                autorun: _sequence.State != SequenceState.Idle,
                advanced: _adv.State != AdvancedSequenceState.Idle,
                liveStack: _liveStack.IsRunning,
                liveCapture: _liveCapture.IsRunning,
                focus: _autoFocus.State != AutoFocusState.Idle
                    || _focusSweep.State != NINA.Polaris.Services.Focus.FilterFocusSweepState.Idle);
        } catch {
            return null;
        }
    }

    /// <summary>The ordering behind <see cref="ActivePanel"/>, kept apart so it
    /// can be tested without the services. Tab ids are the client's.</summary>
    internal static string? PickPanel(bool video, bool mosaic, bool plan, bool autorun,
            bool advanced, bool liveStack, bool liveCapture, bool focus) {
        if (video) return "video";
        if (mosaic) return "mosaic";
        // PLAN runs on the advanced engine, so it has to be asked first.
        if (plan) return "plan";
        if (autorun) return "sequence";
        if (advanced) return "seqadv";
        if (liveStack || liveCapture) return "live";
        if (focus) return "focus";
        return null;
    }

    /// <summary>One sentence for a toast or an error body.</summary>
    public string Describe() {
        var busy = Current();
        return busy.Count switch {
            0 => "nothing is running",
            1 => busy[0],
            2 => $"{busy[0]} and {busy[1]}",
            _ => string.Join(", ", busy.Take(busy.Count - 1)) + " and " + busy[^1]
        };
    }
}
