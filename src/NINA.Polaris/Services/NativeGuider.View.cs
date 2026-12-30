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

using NINA.Core.Enum;
using NINA.Guider.Portable;
using NINA.Image.Interfaces;
using PortableGuideStep = NINA.Guider.Portable.GuideStep;

namespace NINA.Polaris.Services;

// Part of the NativeGuider class — split from NativeGuider.cs for
// readability. See NativeGuider.cs for the type overview + fields.
public sealed partial class NativeGuider {
    /// <summary>Rebuild the per-axis guide algorithms from the current rig
    /// settings (aggression / min-move / hysteresis) so a settings change made
    /// while guiding takes effect on the next frame without a stop/start.</summary>
    public void ApplyAlgorithmSettings() {
        if (IsConnected) BuildAlgorithms();
    }

    /// <summary>Forget what the frame gates learned about the previous star.
    /// The mass check compares each frame against the median mass of the star
    /// it has been watching; after a new star is chosen (a slew, a meridian
    /// flip, a re-acquisition, a manual pick) that median belongs to another
    /// star. A new star brighter or fainter than half again of it failed the
    /// check on every frame, and since a dropped frame never joins the
    /// history, it failed forever: zero on the chart, no corrections, and the
    /// badge still on Guiding (field report, after a flip).</summary>
    private void ResetFrameChecks(bool starIsBig = false) {
        _massChecker.Reset();
        _distanceChecker.Reset();
        _errorTracker.Reset();
        _massRejectStreak = 0;
        // A new star: the performance monitor starts over on it.
        _perf.Reset(NowMs(), starIsBig);
    }

    /// <summary>Frames the mass check may drop in a row before it is reset. A
    /// satellite or a gust is a frame or two; a whole run of drops means the
    /// band no longer describes the star being measured, and holding it would
    /// stop the corrections for good.</summary>
    internal const int MassRejectResetFrames = 10;

    internal static bool MassGateStuck(int rejectStreak) => rejectStreak >= MassRejectResetFrames;

    private void BuildAlgorithms() {
        // Per-axis algorithm selection (default hysteresis RA / resist-switch Dec,
        // PHD2's defaults). Lowpass/Lowpass2/Identity also available.
        // Predictive (PE + drift) tuning, shared by either axis if selected.
        double wormSec = Math.Max(0.0, Rig.NativePredictiveWormPeriodSec);
        int predWin = Rig.NativePredictiveWindowSamples;
        double predBlend = Math.Clamp(Rig.NativePredictiveBlend, 0.0, 1.0);
        // ZFilter exposure factor: 0 = use the PHD2 default (2.0); else clamp [1,20].
        double zExp = Rig.NativeZFilterExpFactor >= 1.0 ? Math.Min(Rig.NativeZFilterExpFactor, 20.0) : 2.0;
        var prior = RestorePredictiveModel();
        // PHD2 parity: 'predictive' is ours, not PHD2's, and is no longer
        // offered. A rig saved while it was gets PHD2's default for the axis.
        var raAlgoName = string.IsNullOrWhiteSpace(Rig.NativeRaAlgorithm) ? "hysteresis" : Rig.NativeRaAlgorithm;
        if (raAlgoName.Equals("predictive", StringComparison.OrdinalIgnoreCase)) raAlgoName = "hysteresis";
        bool ppec = raAlgoName.Equals("ppec", StringComparison.OrdinalIgnoreCase);
        if (ppec) BuildPpec();
        else _raAlgo = GuideAlgorithmFactory.Create(
            raAlgoName,
            minMove: Math.Max(0.0, Rig.NativeMinMoveRaPx),
            aggression: Math.Clamp(Rig.NativeRaAggression, 0.0, 2.0),
            hysteresis: Math.Clamp(Rig.NativeRaHysteresis, 0.0, 0.99),
            wormPeriodSec: wormSec, predictiveWindow: predWin, predictiveBlend: predBlend,
            zfilterExpFactor: zExp, predictiveModel: prior);
        // Predictive models worm-gear periodic error, which only the RA axis
        // has, so Dec no longer offers it. A rig saved while it did falls back
        // to the default instead of feed-forwarding a phantom worm.
        var decAlgoName = string.IsNullOrWhiteSpace(Rig.NativeDecAlgorithm) ? "resistswitch" : Rig.NativeDecAlgorithm;
        if (decAlgoName.Equals("predictive", StringComparison.OrdinalIgnoreCase)
            || decAlgoName.Equals("ppec", StringComparison.OrdinalIgnoreCase)) decAlgoName = "resistswitch";
        _decAlgo = GuideAlgorithmFactory.Create(
            decAlgoName,
            minMove: Math.Max(0.0, Rig.NativeMinMoveDecPx),
            aggression: Math.Clamp(Rig.NativeDecAggression, 0.0, 2.0),
            hysteresis: Math.Clamp(Rig.NativeRaHysteresis, 0.0, 0.99),
            wormPeriodSec: wormSec, predictiveWindow: predWin, predictiveBlend: predBlend,
            zfilterExpFactor: zExp);
        // PPEC keeps its model across a settings change; the start of guiding
        // decides whether it still describes where the worm is.
        if (!ppec) _raAlgo.Reset();
        _decAlgo.Reset();
        ResetFrameChecks();
        _lastGuideMs = 0;
        // Dec backlash compensation: only when enabled on the rig AND the
        // calibration actually measured a backlash. Disabled by default
        // because an over-large value oscillates worse than no comp.
        // The amount starts at no more than half the Dec pulse limit unless the
        // rig sets its own ceiling: a calibration that overestimated the slack
        // (6000 ms on a strain-wave AM5) otherwise turned every reversal into a
        // full-length pulse. Passing the previous instance keeps what this
        // session learned (an amount halved or switched off for overshooting)
        // across a stop/start or a settings change.
        double measuredBacklash = Rig.NativeBacklashComp ? _calibration.BacklashMs : 0;
        int backlashCap = Rig.NativeBacklashMaxMs > 0 ? Rig.NativeBacklashMaxMs
                        : Rig.NativeMaxDecDurationMs > 0 ? Rig.NativeMaxDecDurationMs / 2 : 0;
        _backlashComp = new BacklashComp(measuredBacklash, backlashCap, _backlashComp);
        _backlashComp.Reset();
    }

    /// <summary>The rig and pixel scale the PPEC model was learned with. Its
    /// data are pixels of one guide camera on one mount, so it serves no other.</summary>
    private string _ppecKey = "";

    private void BuildPpec() {
        // RA aggressiveness is PHD2's reactive weight, which ends at 100 %.
        double reactive = Math.Clamp(Rig.NativeRaAggression, 0.0, 1.0);
        double minMove = Math.Max(0.0, Rig.NativeMinMoveRaPx);
        var key = $"{Rig.Id}|{PixelScale:F3}";
        if (_raAlgo is PpecAlgorithm current && key == _ppecKey) {
            current.Configure(reactive, Rig.NativePpecPredictiveWeight, minMove,
                              Rig.NativePpecPeriodSec, Rig.NativePpecAutoPeriod);
            return;
        }
        _ppecKey = key;
        _raAlgo = new PpecAlgorithm(reactive, Rig.NativePpecPredictiveWeight, minMove,
                                    Rig.NativePpecPeriodSec, Rig.NativePpecAutoPeriod);
    }

    /// <summary>What the PPEC model knows, for the GUIDE panel. Null when the
    /// RA axis uses another algorithm.</summary>
    public object? PpecStatus => _raAlgo is PpecAlgorithm p
        ? new { periodSec = p.PeriodSec, learned = p.LearnedFraction }
        : null;

    /// <summary>Keep the worm period PPEC measured, as PHD2 does, so the next
    /// night starts from it.</summary>
    private void PersistPpecPeriod() {
        // After a rig switch the model is still the previous mount's.
        if (_raAlgo is not PpecAlgorithm p || !_ppecKey.StartsWith(Rig.Id + "|", StringComparison.Ordinal)) return;
        double period = Math.Round(p.PeriodSec, 2);
        if (!Rig.NativePpecAutoPeriod || Math.Abs(period - Rig.NativePpecPeriodSec) < 0.05) return;
        try {
            _profiles.UpdateEquipmentProfile(Rig.Id, r => r.NativePpecPeriodSec = period);
            _logger.LogInformation("PPEC: saved the worm period, {Period:F1} s", period);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "PPEC: the worm period was not saved");
        }
    }

    /// <summary>Pixels the guide star crosses in one second of sidereal motion.</summary>
    private double SiderealRatePx() {
        double dec = _equipment.Telescope?.Declination ?? double.NaN;
        double cos = Math.Max(0.01, Math.Cos((double.IsFinite(dec) ? dec : 0) * Deg2Rad));
        // Without a pixel scale, PHD2's fallback: the calibrated pulse rate.
        return PixelScale > 0 ? 15.041 * cos / PixelScale : _calibration.XRate * 1000.0;
    }

    /// <summary>The rig's saved periodic-error model, converted back into the
    /// pixels the algorithm works in. Returns null when nothing was saved or the
    /// current pixel scale is unknown, in which case the algorithm learns from
    /// scratch exactly as before.</summary>
    private PredictiveModel? RestorePredictiveModel() {
        var d = Rig.NativePredictiveModel;
        if (d == null || d.PeriodSec <= 0 || d.HarmonicsArcsec is not { Length: >= 2 }) return null;
        double scale = PixelScale;
        if (!(scale > 0)) return null;
        var coef = new double[d.HarmonicsArcsec.Length];
        for (int i = 0; i < coef.Length; i++) coef[i] = d.HarmonicsArcsec[i] / scale;
        var model = new PredictiveModel(d.PeriodSec, coef, d.Quality);
        if (!model.IsUsable) return null;
        _logger.LogInformation(
            "Predictive: restored the rig's PE model (period {Period:F0}s, {H} harmonic(s), "
            + "R²adj {Q:F2}, saved {When}); it only needs re-phasing instead of a full worm cycle",
            d.PeriodSec, coef.Length / 2, d.Quality, string.IsNullOrEmpty(d.SavedAtUtc) ? "?" : d.SavedAtUtc);
        return model;
    }

    /// <summary>Save what the RA predictive algorithm learned this session. Called
    /// when the loop stops, which is also when a dither or a settings change can
    /// no longer disturb the fit. Silent when the RA axis is not predictive or no
    /// fit ever cleared the confidence bar: there is nothing worth keeping, and
    /// overwriting a good stored model with nothing would cost the next session
    /// its head start.</summary>
    private void PersistPredictiveModel() {
        if (_raAlgo is not PredictiveAlgorithm pred) return;
        var model = pred.ExportModel();
        if (model is not { IsUsable: true }) return;
        double scale = PixelScale;
        if (!(scale > 0)) return;

        var arcsec = new double[model.Coefficients.Length];
        for (int i = 0; i < arcsec.Length; i++) arcsec[i] = model.Coefficients[i] * scale;
        var data = new NativePredictiveModelData {
            PeriodSec = model.PeriodSec,
            HarmonicsArcsec = arcsec,
            Quality = model.Quality,
            PixelScaleAtSave = scale,
            SavedAtUtc = DateTime.UtcNow.ToString("o")
        };
        try {
            _profiles.UpdateEquipmentProfile(Rig.Id, r => r.NativePredictiveModel = data);
            // Peak-to-peak of the fundamental is the number an operator recognises
            // as "my mount's PE", so log that rather than the raw coefficients.
            double a = arcsec[0], b = arcsec[1];
            _logger.LogInformation(
                "Predictive: saved the PE model (period {Period:F0}s, {H} harmonic(s), "
                + "fundamental {Pp:F2}\" p-p, R²adj {Q:F2})",
                model.PeriodSec, arcsec.Length / 2, 2.0 * Math.Sqrt(a * a + b * b), model.Quality);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Failed to persist the predictive PE model");
        }
    }

    /// <summary>Declination guide mode (PHD2's): "auto" pulses both ways;
    /// "north"/"south" allow one direction only, which is how a mount whose Dec
    /// backlash makes reversals unreliable is guided (leave the polar alignment
    /// slightly off so the drift always pushes one way, and correct against it);
    /// "off" stops Dec guiding entirely. Anything unrecognised means auto.</summary>
    internal static bool SuppressesDecPulse(string? mode, GuideDirections dir) {
        if (string.IsNullOrWhiteSpace(mode)) return false;
        var m = mode.Trim();
        if (m.Equals("off", StringComparison.OrdinalIgnoreCase)) return true;
        if (m.Equals("north", StringComparison.OrdinalIgnoreCase))
            return dir == GuideDirections.guideSouth;
        if (m.Equals("south", StringComparison.OrdinalIgnoreCase))
            return dir == GuideDirections.guideNorth;
        return false;
    }

    private void PushStep(PortableGuideStep p) {
        var step = new GuideStep {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(p.TimestampMs).UtcDateTime,
            RaPixels = p.RaRawPx,
            DecPixels = p.DecRawPx,
            RaArcsec = p.RaArcsec,
            DecArcsec = p.DecArcsec,
            SNR = p.Snr,
            Mass = 0,
            RaDuration = p.RaDurationMs,
            DecDuration = p.DecDurationMs,
            RaDirection = null,
            DecDirection = null,
            PredRaArcsec = p.PredRaArcsec,
            PredDecArcsec = p.PredDecArcsec,
            // Mark dither/settle steps so the guide charts can hatch the region.
            Dither = IsDithering || IsSettling
        };
        lock (_stepsLock) {
            _recentSteps.Add(step);
            if (_recentSteps.Count > MaxSteps) _recentSteps.RemoveAt(0);
            // Don't feed the deliberate dither excursion into the RMS/history:
            // while settling (dither chase or post-start), the error is the
            // distance back to a moved lock, not guiding performance. Counting
            // it would spike the displayed RMS and the error graph every dither.
            if (p.StarFound && !IsSettling) _rms.Add(p.RaArcsec, p.DecArcsec);
            var (rRa, rDec, rTot, pRa, pDec) = _rms.Compute();
            RmsRA = rRa; RmsDec = rDec; RmsTotal = rTot; PeakRA = pRa; PeakDec = pDec;
        }
        if (IsGuiding) SetAppState("Guiding");
        GuideStepReceived?.Invoke(step);
    }

    // ----- Live view (PHD2-style GUIDE UI) -----

    /// <summary>Snapshot the latest captured frame + star/lock overlay into the
    /// atomically-swapped <see cref="_view"/> for the WS payload and JPEG endpoint.</summary>
    private void BuildView(double primaryX, double primaryY, double snr, bool found) {
        var img = _lastFrame;
        if (img == null) return;
        var vf = new ViewFrame {
            Pixels = img.Data,
            Width = img.Properties.Width,
            Height = img.Properties.Height,
            BitDepth = img.Properties.BitDepth,
            IsBayered = img.Properties.IsBayered,
            OriginX = _lastFrameOriginX,
            OriginY = _lastFrameOriginY,
            // Pin the crosshair to the calibration anchor while calibrating so it
            // stays put; the moving star is conveyed by its marker (below).
            LockX = _calAnchorActive ? _calAnchorX : _lockX,
            LockY = _calAnchorActive ? _calAnchorY : _lockY,
            HaveLock = _haveLock,
            FrameId = ++_viewSeq
        };
        bool multi = Rig.NativeMultiStar && _multiStar.Count > 1;
        if (multi) {
            foreach (var s in _multiStar.Stars)
                vf.Stars.Add((s.CurX, s.CurY, s.Snr, s.IsPrimary, s.Found));
        } else if (found && !double.IsNaN(primaryX)) {
            vf.Stars.Add((primaryX, primaryY, snr, true, true));
        }
        _view = vf;
    }

    /// <summary>Drop the session's markers from the frame on screen: the lock
    /// crosshair and the star boxes go, the picture stays. A new ViewFrame
    /// rather than an edit in place, because the WS payload reads _view from
    /// another thread; the pixel buffer is shared, not copied.
    ///
    /// Without this, STOP left the previous session's stars drawn over the
    /// live frame, so the display claimed a lock the guider no longer had.
    /// Field report 2026-10-01.</summary>
    private void ClearViewMarkers() {
        var vf = _view;
        if (vf == null) return;
        _view = new ViewFrame {
            Pixels = vf.Pixels,
            Width = vf.Width,
            Height = vf.Height,
            BitDepth = vf.BitDepth,
            IsBayered = vf.IsBayered,
            OriginX = vf.OriginX,
            OriginY = vf.OriginY,
            HaveLock = false,
            FrameId = ++_viewSeq
        };
    }

    /// <summary>WS-serializable view: frame geometry, lock, star markers, and a
    /// star-profile cross-section + FWHM. Coordinates are full-sensor pixels;
    /// the frame buffer's top-left maps to (OriginX, OriginY).</summary>
    public object? ViewState {
        get {
            var vf = _view;
            if (vf == null) return null;
            var (profile, fwhm) = ComputeProfile(vf);
            return new {
                width = vf.Width,
                height = vf.Height,
                originX = vf.OriginX,
                originY = vf.OriginY,
                lockX = vf.HaveLock ? vf.LockX : (double?)null,
                lockY = vf.HaveLock ? vf.LockY : (double?)null,
                frameId = vf.FrameId,
                stars = vf.Stars.Select(s => new {
                    x = s.x, y = s.y, snr = s.snr, primary = s.primary, found = s.found
                }),
                profile,
                fwhm
            };
        }
    }

    /// <summary>Mid-row intensity cross-section (normalized 0..1) through the
    /// primary star + a FWHM estimate (px). Returns an empty profile when no
    /// primary star/lock is available.</summary>
    private static (double[] profile, double fwhm) ComputeProfile(ViewFrame vf) {
        double px = double.NaN, py = double.NaN;
        foreach (var s in vf.Stars) {
            if (s.primary && s.found) { px = s.x - vf.OriginX; py = s.y - vf.OriginY; break; }
        }
        if (double.IsNaN(px) && vf.HaveLock) { px = vf.LockX - vf.OriginX; py = vf.LockY - vf.OriginY; }
        if (double.IsNaN(px)) return (Array.Empty<double>(), 0);

        int cx = (int)Math.Round(px), cy = (int)Math.Round(py);
        if (cy < 0 || cy >= vf.Height || vf.Pixels.Length < (long)vf.Width * vf.Height)
            return (Array.Empty<double>(), 0);

        const int half = 15;
        int n = half * 2 + 1;
        var prof = new double[n];
        double mn = double.MaxValue, mx = double.MinValue;
        for (int i = 0; i < n; i++) {
            int x = cx - half + i;
            double v = (x >= 0 && x < vf.Width) ? vf.Pixels[cy * vf.Width + x] : 0;
            prof[i] = v;
            if (v < mn) mn = v;
            if (v > mx) mx = v;
        }
        double range = mx - mn;
        if (range < 1e-6) range = 1;
        for (int i = 0; i < n; i++) prof[i] = (prof[i] - mn) / range;
        return (prof, FwhmFromProfile(prof));
    }

    /// <summary>FWHM (px) from a normalized cross-section: width between the
    /// half-maximum crossings on either side of the peak, linearly interpolated.</summary>
    private static double FwhmFromProfile(double[] p) {
        if (p.Length < 3) return 0;
        int peak = 0;
        for (int i = 1; i < p.Length; i++) if (p[i] > p[peak]) peak = i;
        const double halfMax = 0.5; // normalized peak is 1, baseline 0
        double Cross(int from, int step) {
            for (int i = from; i >= 0 && i < p.Length; i += step) {
                if (p[i] <= halfMax) {
                    int prev = i - step;
                    if (prev < 0 || prev >= p.Length) return i;
                    double denom = p[prev] - p[i];
                    double frac = Math.Abs(denom) < 1e-9 ? 0 : (p[prev] - halfMax) / denom;
                    return prev + step * frac;
                }
            }
            return step < 0 ? 0 : p.Length - 1;
        }
        double left = Cross(peak, -1);
        double right = Cross(peak, 1);
        return Math.Max(0, right - left);
    }

    /// <summary>Encode the latest guide frame as an auto-stretched JPEG for the
    /// PHD2-style camera view. Returns null when no frame is available yet.</summary>
    /// <summary>Counter of the frame currently in the view, so a reader can
    /// tell whether re-encoding it would produce anything new. Zero before the
    /// guide loop has processed a frame.</summary>
    public long ViewFrameId => _view?.FrameId ?? 0;

    public byte[]? EncodeViewJpeg(int maxDim = 600, int quality = 75, double gamma = 1.0) {
        var vf = _view;
        if (vf == null || vf.Pixels.Length < (long)vf.Width * vf.Height) return null;
        try {
            return NINA.Polaris.Services.Studio.FitsThumbnailer.RenderJpegFromBuffer(
                vf.Pixels, vf.Width, vf.Height, vf.BitDepth, maxDim, quality,
                guideStretch: true, bayer: vf.IsBayered, guideGamma: gamma);
        } catch {
            return null;
        }
    }

    private void EnsureConnected() {
        if (!IsConnected)
            throw new InvalidOperationException("Native guider not connected.");
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static async Task SettleAfterPulse(int pulseMs, CancellationToken ct) {
        // Small dwell after a pulse so the mount applies it before the next
        // measurement. Cap so calibration doesn't crawl.
        int dwell = Math.Clamp(pulseMs + 250, 100, 3000);
        try { await Task.Delay(dwell, ct); } catch (OperationCanceledException) { }
    }

    public void Dispose() {
        try { StopLoopAsync().Wait(2000); } catch { }
        _gate.Dispose();
    }
}
