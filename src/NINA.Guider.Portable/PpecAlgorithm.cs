// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// Ported to C# from PHD2 (OpenPHDGuiding), BSD-3-Clause, see
// licenses/PHD2-LICENSE.txt. Source: guide_algorithm_gaussian_process.cpp.

using System.Diagnostics;
using NINA.Core.Enum;

namespace NINA.Guider.Portable;

/// <summary>PHD2's "Predictive PEC" for the RA axis: a <see cref="GaussianProcessGuider"/>
/// plus the rules for what happens to its model when guiding stops, starts,
/// dithers or loses the star. The guide loop and a dither run on different
/// threads, so every entry takes the lock.</summary>
public sealed class PpecAlgorithm : IGuideAlgorithm {
    /// <summary>The model survives a stop while the worm turned less than this
    /// part of its period (PHD2: 40 %).</summary>
    private const double RetainFraction = 0.40;
    private const double SiderealSecondsPerSecond = 0.9973;

    private readonly object _lock = new();
    private readonly Func<double> _clock;
    private readonly GaussianProcessGuider _gp;
    private double _configuredPeriod;
    private bool _guiding;
    private double _startRa = double.NaN;
    private double _stoppedAt = double.NaN;
    private PierSide _side = PierSide.pierUnknown;

    /// <param name="clock">Seconds that never go backwards; the system's by default.</param>
    public PpecAlgorithm(double reactiveWeight = 0.6, double predictiveWeight = 0.5, double minMove = 0.2,
                         double periodSec = 200.0, bool autoPeriod = true, Func<double>? clock = null) {
        _clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _configuredPeriod = periodSec;
        _gp = new GaussianProcessGuider(new GaussianProcessParameters { PeriodSec = periodSec }, _clock);
        Configure(reactiveWeight, predictiveWeight, minMove, periodSec, autoPeriod);
    }

    public string Name => "ppec";

    /// <summary>Change the settings and keep the model. The period only moves
    /// when the setting itself changed, so what was learned stays.</summary>
    public void Configure(double reactiveWeight, double predictiveWeight, double minMove,
                          double periodSec, bool autoPeriod) {
        lock (_lock) {
            _gp.Parameters.ControlGain = Math.Clamp(reactiveWeight, 0.0, 1.0);
            _gp.Parameters.PredictionGain = Math.Clamp(predictiveWeight, 0.0, 1.0);
            _gp.Parameters.MinMove = Math.Max(0.0, minMove);
            _gp.Parameters.ComputePeriod = autoPeriod;
            if (periodSec > 0 && periodSec != _configuredPeriod) {
                _gp.SetPeriod(periodSec);
                _configuredPeriod = periodSec;
            }
        }
    }

    /// <summary>The worm period in use, seconds.</summary>
    public double PeriodSec { get { lock (_lock) return _gp.PeriodSec; } }

    /// <summary>0 while the model has seen nothing, 1 once the prediction has its full weight.</summary>
    public double LearnedFraction { get { lock (_lock) return _gp.LearnedFraction; } }

    /// <summary>What the last prediction expects of the gear until the next frame, pixels.</summary>
    public double LastPrediction { get { lock (_lock) return _gp.LastPrediction; } }

    public double Result(double input) => Result(input, new GuideFrameInfo(1.0, 20.0, 1.0));

    public double Result(double input, in GuideFrameInfo frame) {
        lock (_lock) return _gp.Result(input, frame.Snr, frame.ExposureSeconds);
    }

    public double Deduce(double exposureSeconds) {
        lock (_lock) return _gp.Deduce(exposureSeconds);
    }

    public void GuidingStarted(double raHours, PierSide side) {
        lock (_lock) {
            double prevRa = _startRa, stopped = _stoppedAt;
            var prevSide = _side;
            _startRa = raHours; _side = side; _stoppedAt = double.NaN; _guiding = true;

            if (double.IsFinite(raHours) && double.IsFinite(prevRa) && double.IsFinite(stopped)
                && side != PierSide.pierUnknown && side == prevSide) {
                // The worm turned with the clock, and back by as much as RA grew.
                double hours = prevRa - raHours;
                hours -= 24.0 * Math.Round(hours / 24.0);
                double raOffset = hours * 3600.0 / SiderealSecondsPerSecond;
                double worm = _clock() - stopped + raOffset;
                if (worm >= 0 && worm < RetainFraction * _gp.PeriodSec) {
                    _gp.Dithered(raOffset, 1.0);
                    return;
                }
            }
            _gp.Reset();
        }
    }

    public void GuidingStopped() {
        lock (_lock) {
            // Looping on the camera also stops, later, and the worm kept turning.
            if (_guiding) _stoppedAt = _clock();
            _guiding = false;
        }
    }

    public void Dithered(double amountPx, double ratePxPerSec) {
        lock (_lock) _gp.Dithered(amountPx, ratePxPerSec);
    }

    public void SettleDone(bool success) { lock (_lock) _gp.DitherSettled(success); }

    /// <summary>Forget the data. The period stays: it belongs to the mount.</summary>
    public void Reset() { lock (_lock) _gp.Reset(); }
}
