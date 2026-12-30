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

using NINA.Polaris.Services;
using NINA.Polaris.Services.Bge;

namespace NINA.Polaris.WebSocket.Status;

/// <summary>
/// Live stacking: the accumulator, its triggers and its pre-processing counters.
///
/// Blocks owned: liveStack.
/// </summary>
public sealed class LiveStackStatusContributor : IStatusContributor {
    private readonly LiveStackingService _liveStack;
    private readonly LiveStackTriggersService _liveStackTriggers;
    private readonly ProfileService _profile;
    private readonly RefocusSuggestionService _refocusSuggest;
    // The browser polls for background-model work, so the status block has to
    // say when there is any; otherwise a tab would poll blindly all night.
    private readonly ClientBgeModelProducer? _clientBge;

    public LiveStackStatusContributor(LiveStackingService liveStack, LiveStackTriggersService liveStackTriggers, ProfileService profile, RefocusSuggestionService refocusSuggest, ClientBgeModelProducer? clientBge = null) {
        _liveStack = liveStack;
        _liveStackTriggers = liveStackTriggers;
        _profile = profile;
        _refocusSuggest = refocusSuggest;
        _clientBge = clientBge;
    }

    public IReadOnlyCollection<string> Keys { get; } = new[] { "liveStack" };

    public void Contribute(StatusTick tick) {
        var liveStack = _liveStack;
        var liveStackTriggers = _liveStackTriggers;
        var profile = _profile;
        var refocusSuggest = _refocusSuggest;

            tick.Blocks["liveStack"] = new {
                isRunning = liveStack.GetStatus().IsRunning,
                // Which imaging camera feeds the stack (0 = main, 2+ = imager).
                sourceIndex = liveStack.SourceIndex,
                frameCount = liveStack.GetStatus().FrameCount,
                width = liveStack.GetStatus().Width,
                height = liveStack.GetStatus().Height,
                referenceStarCount = liveStack.GetStatus().ReferenceStarCount,
                lastFrameHfr = liveStack.LastFrameMedianHfr,
                lastFrameStarCount = liveStack.LastFrameStarCount,
                lastFrameMean = liveStack.LastFrameMean,
                // Per-frame-to-disk toggle + count of frames
                // actually written this session. Drives the
                // LIVE tab checkbox state + the "(N saved)"
                // counter rendered next to it.
                saveFramesToDisk = liveStack.SaveFramesToDisk,
                framesSavedToDisk = liveStack.FramesSavedToDisk,
                // True when "save frames" is on but no output folder
                // is configured, so frames are silently dropped. The
                // LIVE tab shows a warning to set a folder.
                saveFramesNoDir = liveStack.SaveFramesNoOutputDir,
                // Colour (OSC debayer → RGB) stacking: the EFFECTIVE decision
                // (auto-detected from the camera unless overridden), plus
                // whether it's actually engaged this session (wanted + the
                // reference frame was Bayered). Reporting the raw override
                // here was misleading once the LIVE tab toggle was removed:
                // it read False on every rig because nothing ever set it.
                colorStacking = liveStack.ColourWanted,
                colorActive = liveStack.ColorActive,
                comet = liveStack.Comet?.Status,
                // Part B: how many meridian flips the stacker
                // re-oriented and kept stacking through.
                meridianFlipsHandled = liveStack.MeridianFlipsHandled,
                // Continuous-stack + duration cap. UI uses
                // these to render the elapsed counter, the
                // "stack complete" badge once the cap fires,
                // and the max-duration input value.
                maxDurationSeconds = liveStack.MaxDurationSeconds,
                startedAt = liveStack.StartedAt,
                elapsedSeconds = liveStack.ElapsedSeconds,
                durationCapReached = liveStack.DurationCapReached,
                // SNR-2: signal-to-noise + ETA payload.
                // lastFrameSnr is the snap quality of the
                // most-recent integrated frame; cumulativeSnr
                // is the SNR of the running-mean accumulator
                // (grows ~√N). targetSnr / etaFrames /
                // etaSeconds drive the LIVE-tab "stack
                // quality" widget. etaConfidence (R² of the
                // log-log fit) is null when the ETA is
                // null — UI shows "—" instead.
                lastFrameSnr = liveStack.LastFrameSnr,
                cumulativeSnr = liveStack.CumulativeSnr,
                targetSnr = liveStack.TargetSnr,
                etaFrames = liveStack.LastEta?.RemainingFrames,
                etaSeconds = liveStack.LastEta?.RemainingSeconds,
                etaConfidence = liveStack.LastEta?.Confidence,
                etaSlope = liveStack.LastEta?.Slope,
                // Quality timeline for the LIVE SNR/HFR chart. The full
                // per-frame series lives server-side; broadcast a
                // downsampled view (<=80 points) so the chart works in the
                // server-owned path — the old client-capture loop that used
                // to feed it is retired.
                qualitySeries = BuildQualitySeries(liveStack.QualityHistory),
                // Stacking activity + dropped-frame visibility: true
                // while a frame is being integrated, plus the running
                // dropped count and the reason/time of the last drop.
                isStacking = liveStack.IsStacking,
                rejectedFrames = liveStack.RejectedFrames,
                lastRejectReason = liveStack.LastRejectReason,
                lastRejectAt = liveStack.LastRejectAt,
                // The colour stack used to publish its own 16-bit histogram
                // here, because the frame on the wire was an already-stretched
                // 8-bit JPEG and the browser had no linear data of its own.
                // It now receives the real 16-bit planes (RelayRgbRawAsync), so
                // it computes min/max/mean/std and the three curves from the
                // same numbers it renders — one source, no second framing to
                // reconcile.
                triggers = liveStackTriggers.CurrentStatus,
                // REFSUG-1: trend-based advisory. Always
                // emitted so the UI can decide whether to
                // render the chip / callout without polling.
                refocusSuggestion = refocusSuggest.CurrentStatus,
                // LSPP-3: per-frame pre-processing status.
                // Counters update on every frame; master
                // names hold across the session until the
                // operator overrides (cache reset). UI in
                // the LIVE tab consumes these for the
                // "X calibrated / Y fallback" badges.
                preProc = new {
                    calibration = new {
                        enabled = profile.ActiveEquipmentProfile?.LiveStackPreProcessing?.CalibrationEnabled ?? false,
                        masterDarkName = liveStack.PreProcStatus.MasterDarkUsed,
                        masterFlatName = liveStack.PreProcStatus.MasterFlatUsed,
                        masterBiasName = liveStack.PreProcStatus.MasterBiasUsed,
                        framesCalibrated = liveStack.PreProcStatus.FramesCalibrated,
                        framesFallback = liveStack.PreProcStatus.FramesCalibrationFallback,
                        framesNoMatch = liveStack.PreProcStatus.FramesCalibrationNoMatch,
                        lastError = liveStack.PreProcStatus.LastCalibrationError
                    },
                    bge = new {
                        enabled = profile.ActiveEquipmentProfile?.LiveStackPreProcessing?.BgeEnabled ?? false,
                        supportedThisSession = liveStack.BgeSupported,
                        framesProcessed = liveStack.PreProcStatus.FramesBgeProcessed,
                        framesFallback = liveStack.PreProcStatus.FramesBgeFallback,
                        lastError = liveStack.PreProcStatus.LastBgeError,
                        smoothing = profile.ActiveEquipmentProfile?.LiveStackPreProcessing?.BgeSmoothing ?? 1.0,
                        correction = profile.ActiveEquipmentProfile?.LiveStackPreProcessing?.BgeCorrection ?? "Subtraction",
                        // Where the model is computed, and the cadence working:
                        // the age in frames cycles 0 to N, the inference time is
                        // the last forward pass, and framesUncorrected counts the
                        // subs that went in with their gradient.
                        whereSetting = profile.ActiveEquipmentProfile?.LiveStackPreProcessing?.BgeWhere ?? "Auto",
                        whereChosen = liveStack.BgeWhereChosen,
                        hostLane = liveStack.BgeHostLane,
                        recomputeEveryFrames = profile.ActiveEquipmentProfile?.LiveStackPreProcessing?.BgeRecomputeEveryFrames ?? 10,
                        backgroundAgeFrames = liveStack.BgeBackgroundAgeFrames,
                        lastInferenceMs = liveStack.BgeLastInferenceMs,
                        framesUncorrected = liveStack.BgeFramesUncorrected,
                        // The browser's cue to come and collect a tensor.
                        jobPending = _clientBge?.JobPending ?? false
                    }
                }
            };

    }

    // Downsample the quality timeline to at most MaxSeriesPoints points
    // (even stride, always keeping the newest sample) so the 1 Hz WS tick
    // stays small. Each point is a compact object the LIVE chart reads
    // directly: f=frame, t=elapsed s, snr=cumulative SNR, hfr, stars.
    private const int MaxSeriesPoints = 80;
    private static object[] BuildQualitySeries(IReadOnlyList<LiveStackingService.LiveStackQualitySample> hist) {
        int n = hist.Count;
        if (n == 0) return Array.Empty<object>();
        int stride = n <= MaxSeriesPoints ? 1 : (int)Math.Ceiling(n / (double)MaxSeriesPoints);
        var outList = new List<object>(Math.Min(n, MaxSeriesPoints) + 1);
        for (int i = 0; i < n; i += stride) {
            var s = hist[i];
            outList.Add(new { f = s.Frame, t = s.ElapsedSec, snr = s.CumulativeSnr, hfr = s.MedianHfr, stars = s.StarCount });
        }
        // Always include the newest sample so the head of the curve is current.
        if ((n - 1) % stride != 0) {
            var s = hist[n - 1];
            outList.Add(new { f = s.Frame, t = s.ElapsedSec, snr = s.CumulativeSnr, hfr = s.MedianHfr, stars = s.StarCount });
        }
        return outList.ToArray();
    }

}
