// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// Ported to C# from PHD2 (OpenPHDGuiding), contributions/MPI_IS_gaussian_process:
// gaussian_process_guider.cpp, gaussian_process.cpp, covariance_functions.cpp and
// math_tools.cpp. The original is under a BSD license:
// Copyright 2014-2017, Max Planck Society. All rights reserved.
// See licenses/PHD2-PPEC-LICENSE.txt.

namespace NINA.Guider.Portable;

/// <summary>The settings of <see cref="GaussianProcessGuider"/>, with PHD2's
/// defaults (guide_algorithm_gaussian_process.cpp). Lengths and periods are
/// seconds of gear time; signal sizes are guide-camera pixels.</summary>
public sealed class GaussianProcessParameters {
    /// <summary>PHD2's "reactive weight": the part of the measured error corrected at once.</summary>
    public double ControlGain { get; set; } = 0.6;
    /// <summary>Errors below this (pixels) are not corrected.</summary>
    public double MinMove { get; set; } = 0.2;
    /// <summary>PHD2's "predictive weight": the part of the predicted error added.</summary>
    public double PredictionGain { get; set; } = 0.5;
    /// <summary>Worm periods to watch before the prediction has its full weight.</summary>
    public double MinPeriodsForInference { get; set; } = 2.0;
    /// <summary>Worm periods to watch before the period itself is estimated.</summary>
    public double MinPeriodsForPeriodEstimation { get; set; } = 2.0;
    /// <summary>Data points used by each prediction.</summary>
    public int PointsForApproximation { get; set; } = 100;
    /// <summary>Estimate the worm period from the data.</summary>
    public bool ComputePeriod { get; set; } = true;
    public double LongLengthScale { get; set; } = 700.0;
    public double LongSignal { get; set; } = 20.0;
    public double PeriodicLengthScale { get; set; } = 10.0;
    public double PeriodicSignal { get; set; } = 20.0;
    public double ShortLengthScale { get; set; } = 25.0;
    public double ShortSignal { get; set; } = 10.0;
    /// <summary>Where the estimate of the worm period starts.</summary>
    public double PeriodSec { get; set; } = 200.0;
    /// <summary>How far each new estimate moves the period (PHD2: 0.01).</summary>
    public double LearningRate { get; set; } = 0.01;
}

/// <summary>PHD2's Predictive PEC. It rebuilds the error of the RA gear from
/// what was measured plus what was corrected, models it as a Gaussian process
/// (a slow part, a part that repeats with the worm, a fast part and a linear
/// drift), and adds to the correction what the slow and periodic parts will do
/// during the next exposure. Not thread-safe.</summary>
public sealed class GaussianProcessGuider {
    private const int CircularBufferSize = 8192;
    private const int RegularBufferSize = 2048;
    private const int FftSize = 4096;
    private const double GridInterval = 5.0;
    private const int MaxDitherSteps = 10;
    private const double Hysteresis = 0.1;

    private struct DataPoint {
        public double Timestamp, Measurement, Variance, Control;
    }

    private readonly GaussianProcessParameters _p;
    private readonly Func<double> _clock;
    private readonly DataPoint[] _ring = new DataPoint[CircularBufferSize];
    private int _tail, _size;

    private double _startTime, _lastTime, _lastPredictionEnd, _ditherOffset, _period;
    private int _ditherSteps;
    private bool _dithering;

    // The Gaussian process, conditioned on the selected points.
    private double[] _loc = [], _alpha = [];
    private double[][] _chol = [];
    private double _beta0, _beta1;

    /// <param name="clock">Seconds from any origin that never go backwards.</param>
    public GaussianProcessGuider(GaussianProcessParameters parameters, Func<double> clock) {
        _p = parameters;
        _clock = clock;
        SetPeriod(parameters.PeriodSec);
        Reset();
    }

    public GaussianProcessParameters Parameters => _p;

    /// <summary>The worm period in use, seconds.</summary>
    public double PeriodSec => _period;

    /// <summary>What the last prediction added before its weight, pixels.</summary>
    public double LastPrediction { get; private set; }

    /// <summary>How much of the correction is the model's: 0 while it has seen
    /// nothing, 1 once it has watched enough worm periods.</summary>
    public double LearnedFraction {
        get {
            if (_size < 2) return 0;
            double need = _p.MinPeriodsForInference * _period;
            return need <= 0 ? 1 : Math.Clamp(At(_size - 2).Timestamp / need, 0, 1);
        }
    }

    public void SetPeriod(double seconds) {
        if (double.IsFinite(seconds) && seconds > 0) _period = Math.Max(seconds, 1e-10);
    }

    /// <summary>Forget the data. The worm period stays: it belongs to the mount.</summary>
    public void Reset() {
        _tail = 0; _size = 0;
        AddPoint(0);
        _loc = []; _alpha = []; _chol = [];
        LastPrediction = 0;
        _lastPredictionEnd = -1.0;
        _startTime = _lastTime = _clock();
        _ditherOffset = 0; _ditherSteps = 0; _dithering = false;
    }

    /// <summary>The mount was moved on purpose by <paramref name="amount"/>
    /// pixels: the worm is now that much ahead (or behind) of the clock.</summary>
    /// <param name="ratePxPerSec">Pixels the star crosses in a second of sidereal time.</param>
    public void Dithered(double amount, double ratePxPerSec) {
        if (ratePxPerSec == 0 || !double.IsFinite(amount / ratePxPerSec)) return;
        _ditherOffset += amount / ratePxPerSec;
        _dithering = true;
        _ditherSteps = MaxDitherSteps;
    }

    public void DitherSettled(bool success) {
        // The last step still runs through Result, which accounts for the time.
        if (success) _ditherSteps = 1;
    }

    /// <summary>The correction (pixels) for a measured error.</summary>
    /// <param name="timeStep">Seconds until the next correction: the exposure.</param>
    public double Result(double input, double snr, double timeStep, double predictionPoint = -1.0) {
        if (_dithering) {
            // The mount is being moved, so the measurement says nothing about the
            // gear: feed the model its own prediction and follow the star.
            if (--_ditherSteps <= 0) _dithering = false;
            Deduce(timeStep);
            return _p.ControlGain * input;
        }

        if (_size == 1) _startTime = _lastTime = _clock();

        SetTimestamp();
        ref var last = ref Last();
        last.Measurement = input;
        last.Variance = VarianceFor(snr);
        // What was measured is not predicted again.
        _lastPredictionEnd = last.Timestamp;
        double now = last.Timestamp;

        double lastControl = _size > 1 ? At(_size - 2).Control : 0.0;
        double hysteresis = ((1.0 - Hysteresis) * input + Hysteresis * lastControl) * _p.ControlGain;
        double control = _p.ControlGain * input;
        if (Math.Abs(input) < _p.MinMove) { control = 0.0; hysteresis = 0.0; }

        if (_size > 10) {
            if (predictionPoint < 0.0) predictionPoint = _clock() - _startTime;
            Update(predictionPoint + 0.5 * timeStep);
            LastPrediction = PredictGearError(predictionPoint + timeStep);
            control += _p.PredictionGain * LastPrediction;

            double need = _p.MinPeriodsForInference * _period;
            if (now < need) {
                double f = Math.Min(now / need, 1.0);
                control = f * control + (1.0 - f) * hysteresis;
            }
        }
        if (!double.IsFinite(control)) control = hysteresis;

        AddPoint(control);
        return control;
    }

    /// <summary>The correction for a frame without a star: what the model says
    /// the gear will do, or nothing while the model is still learning.</summary>
    public double Deduce(double timeStep, double predictionPoint = -1.0) {
        if (_size == 1) _startTime = _lastTime = _clock();
        SetTimestamp();
        ref var last = ref Last();
        last.Measurement = 0;
        last.Variance = 1e4;

        double control = 0;
        if (_size > 10 && last.Timestamp > _p.MinPeriodsForInference * _period) {
            if (predictionPoint < 0.0) predictionPoint = _clock() - _startTime;
            Update(predictionPoint + 0.5 * timeStep);
            LastPrediction = PredictGearError(predictionPoint + timeStep);
            control = LastPrediction;
        }
        if (!double.IsFinite(control)) control = 0;
        AddPoint(control);
        return control;
    }

    /// <summary>Adds a point as if it had been guided (PHD2's test entry).</summary>
    public void Inject(double timestamp, double input, double snr, double control) {
        ref var last = ref Last();
        last.Measurement = input;
        last.Variance = VarianceFor(snr);
        last.Timestamp = timestamp;
        _lastPredictionEnd = timestamp;
        _startTime = _clock() - Math.Truncate(timestamp);
        AddPoint(control);
    }

    // ----- Data -----

    private ref DataPoint At(int i) => ref _ring[(_tail + i) % CircularBufferSize];
    private ref DataPoint Last() => ref At(_size - 1);

    private void AddPoint(double control) {
        if (_size == CircularBufferSize) _tail = (_tail + 1) % CircularBufferSize;
        else _size++;
        Last() = new DataPoint { Control = control };
    }

    private void SetTimestamp() {
        double now = _clock();
        double delta = now - _lastTime;
        _lastTime = now;
        // The middle of the interval, in gear time.
        Last().Timestamp = now - _startTime - delta / 2.0 + _ditherOffset;
    }

    private static double VarianceFor(double snr) {
        double sd = 2.1752 / (Math.Max(double.IsNaN(snr) ? 0 : snr, 3.4) - 3.3) + 0.5;
        return sd * sd;
    }

    // ----- Model -----

    private void Update(double predictionPoint) {
        int n = _size - 1;
        var t = new double[n];
        var gear = new double[n];
        var var_ = new double[n];
        double sum = 0;
        for (int i = 0; i < n; i++) {
            ref var d = ref At(i);
            sum += d.Control;
            t[i] = d.Timestamp;
            gear[i] = sum + d.Measurement;
            var_[i] = d.Variance;
        }
        (t, gear, var_) = Regularize(t, gear, var_);
        if (t.Length == 0) return;

        if (_p.ComputePeriod && Last().Timestamp > _p.MinPeriodsForPeriodEstimation * _period) {
            double estimate = EstimatePeriod(t, Detrend(t, gear));
            if (double.IsFinite(estimate) && estimate > 0)
                SetPeriod((1 - _p.LearningRate) * _period + _p.LearningRate * estimate);
        }
        Infer(t, gear, var_, predictionPoint);
    }

    /// <summary>Averages the data over cells of 5 s, by trapezoids.</summary>
    /// <remarks>Two things differ from PHD2, and only in long sessions. PHD2
    /// keeps the first 2048 cells, so after 2.8 hours the newest data no longer
    /// reaches the model; the newest cells are kept here. And once the buffer of
    /// raw data has wrapped, PHD2 fills the time before its first point with a
    /// ramp that was never measured; here the cells start at the first point.</remarks>
    public static (double[] T, double[] Gear, double[] Var) Regularize(double[] t, double[] gear, double[] var_) {
        var rt = new List<double>(); var rg = new List<double>(); var rv = new List<double>();
        double cellEnd = -GridInterval, lastT = -GridInterval, lastG = 0, lastV = 0, sumG = 0, sumV = 0;
        if (t.Length > 0 && t[0] >= 2 * GridInterval) {
            cellEnd = Math.Floor(t[0] / GridInterval) * GridInterval;
            lastT = cellEnd; lastG = gear[0]; lastV = var_[0];
        }
        for (int i = 0; i < t.Length; i++) {
            if (t[i] < cellEnd + GridInterval) {
                sumG += (t[i] - lastT) * 0.5 * (lastG + gear[i]);
                sumV += (t[i] - lastT) * 0.5 * (lastV + var_[i]);
                lastT = t[i];
                // PHD2 leaves lastG and lastV at the start of the cell.
            } else {
                while (t[i] >= cellEnd + GridInterval) {
                    double edge = cellEnd + GridInterval;
                    double f = (edge - lastT) / (t[i] - lastT);
                    double g = f * gear[i] + (1 - f) * lastG;
                    double v = f * var_[i] + (1 - f) * lastV;
                    sumG += (edge - lastT) * 0.5 * (lastG + g);
                    sumV += (edge - lastT) * 0.5 * (lastV + v);
                    rt.Add(cellEnd + 0.5 * GridInterval);
                    rg.Add(sumG / GridInterval);
                    rv.Add(sumV / GridInterval);
                    lastT = edge; lastG = g; lastV = v; cellEnd = edge;
                    sumG = 0; sumV = 0;
                }
            }
        }
        int skip = Math.Max(0, rt.Count - RegularBufferSize);
        return (rt.Skip(skip).ToArray(), rg.Skip(skip).ToArray(), rv.Skip(skip).ToArray());
    }

    private static double[] Detrend(double[] t, double[] y) {
        double s0 = t.Length + 1e-3, s1 = 0, s2 = 1e-3, b0 = 0, b1 = 0;
        for (int i = 0; i < t.Length; i++) { s1 += t[i]; s2 += t[i] * t[i]; b0 += y[i]; b1 += t[i] * y[i]; }
        double det = s0 * s2 - s1 * s1;
        double w0 = (b0 * s2 - b1 * s1) / det, w1 = (s0 * b1 - s1 * b0) / det;
        var r = new double[t.Length];
        for (int i = 0; i < t.Length; i++) r[i] = y[i] - (w0 + w1 * t[i]);
        return r;
    }

    /// <summary>The strongest period in the data, by FFT and a parabola through the peak.</summary>
    private static double EstimatePeriod(double[] t, double[] y) {
        int n = y.Length;
        if (n < 4) return double.NaN;
        int size = 1;
        while (size < Math.Max(FftSize, n)) size <<= 1;
        var re = new double[size]; var im = new double[size];
        for (int i = 0; i < n; i++)
            re[i] = y[i] * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1)));
        Fft(re, im);

        // Below this index the frequencies come from the zero padding.
        int low = (int)Math.Ceiling((double)size / n);
        int count = size / 2 - low + 1;
        double dt = (t[n - 1] - t[0]) / (n - 1);
        var amp = new double[count]; var freq = new double[count];
        int best = 0;
        for (int i = 0; i < count; i++) {
            int k = low + i;
            freq[i] = (double)k / size / dt;
            amp[i] = 1 / freq[i] > 1500.0 ? 0 : re[k] * re[k] + im[k] * im[k];
            if (amp[i] > amp[best]) best = i;
        }
        double f = freq[best];
        if (best > 0 && best < count - 1 && amp[best] > 0) {
            double spread = Math.Abs(freq[best - 1] - freq[best + 1]);
            double a = amp[best - 1] / amp[best], c = amp[best + 1] / amp[best];
            if (Math.Max(1, Math.Max(a, c)) - Math.Min(a, c) >= 1e-10) {
                // Points at -0.5, 0 and +0.5 of the spread, the middle one at 1.
                double w0 = 2 * (a + c) - 4, w1 = c - a;
                f -= w1 / (2 * w0) * spread;
            }
        }
        return 1 / f;
    }

    private static void Fft(double[] re, double[] im) {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++) {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1) {
            int half = len / 2;
            for (int k = 0; k < half; k++) {
                double a = -2 * Math.PI * k / len, c = Math.Cos(a), s = Math.Sin(a);
                for (int i = k; i < n; i += len) {
                    int o = i + half;
                    double xr = re[o] * c - im[o] * s, xi = re[o] * s + im[o] * c;
                    re[o] = re[i] - xr; im[o] = im[i] - xi;
                    re[i] += xr; im[i] += xi;
                }
            }
        }
    }

    /// <summary>The covariance of two moments. The model learns with all three
    /// parts; the prediction leaves the fast one out.</summary>
    private double Covariance(double a, double b, bool withFast) {
        double d = a - b, d2 = d * d;
        double l0 = Math.Max(_p.LongLengthScale, 1), l1 = Math.Max(_p.ShortLengthScale, 1);
        double lp = Math.Max(4 * Math.Sin(_periodicScale * Math.PI / _period), 1e-10);
        double s = Math.Sin(Math.PI / _period * Math.Abs(d)) / lp;
        double k = Sq(_p.LongSignal) * Math.Exp(-0.5 * d2 / (l0 * l0))
                 + Sq(_p.PeriodicSignal) * Math.Exp(-2 * s * s);
        return withFast ? k + Sq(_p.ShortSignal) * Math.Exp(-0.5 * d2 / (l1 * l1)) : k;
    }

    private double _periodicScale => Math.Max(_p.PeriodicLengthScale, 1);
    private static double Sq(double v) { v = Math.Max(v, 1e-10); return v * v; }

    private void Infer(double[] t, double[] y, double[] var_, double predictionPoint) {
        int n = t.Length;
        if (_p.PointsForApproximation < n) {
            // The points that say most about the moment to predict.
            var cov = new double[n]; var idx = new int[n];
            for (int i = 0; i < n; i++) { cov[i] = -Covariance(t[i], predictionPoint, true); idx[i] = i; }
            Array.Sort(cov, idx);
            n = _p.PointsForApproximation;
            t = Pick(t, idx, n); y = Pick(y, idx, n); var_ = Pick(var_, idx, n);
        }
        var k = new double[n][];
        for (int i = 0; i < n; i++) {
            k[i] = new double[i + 1];
            for (int j = 0; j <= i; j++) k[i][j] = Covariance(t[i], t[j], true);
            k[i][i] += var_[i];
        }
        Cholesky(k);
        var one = new double[n];
        Array.Fill(one, 1.0);
        var alpha = Solve(k, y); var ka = Solve(k, one); var kb = Solve(k, t);
        // The explicit linear drift.
        double a = Dot(one, ka), b = Dot(one, kb), d = Dot(t, kb);
        double r0 = Dot(one, alpha), r1 = Dot(t, alpha), det = a * d - b * b;
        _beta0 = (r0 * d - r1 * b) / det; _beta1 = (a * r1 - b * r0) / det;
        _loc = t; _alpha = alpha; _chol = k;
    }

    private double PredictGearError(double location) {
        if (_lastPredictionEnd < 0.0) _lastPredictionEnd = _clock() - _startTime;
        double end = location + _ditherOffset;
        double p = Predict(end) - Predict(_lastPredictionEnd);
        _lastPredictionEnd = end;
        return p;
    }

    private double Predict(double at) {
        int n = _loc.Length;
        if (n == 0) return 0;
        var mixed = new double[n];
        for (int i = 0; i < n; i++) mixed[i] = Covariance(at, _loc[i], false);
        var gamma = Solve(_chol, mixed);
        double r0 = 1, r1 = at;
        for (int i = 0; i < n; i++) { r0 -= gamma[i]; r1 -= _loc[i] * gamma[i]; }
        return Dot(mixed, _alpha) + r0 * _beta0 + r1 * _beta1;
    }

    // ----- Linear algebra on a lower triangle -----

    private static double[] Pick(double[] v, int[] idx, int n) {
        var r = new double[n];
        for (int i = 0; i < n; i++) r[i] = v[idx[i]];
        return r;
    }

    private static double Dot(double[] a, double[] b) {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }

    private static void Cholesky(double[][] m) {
        for (int i = 0; i < m.Length; i++) {
            var mi = m[i];
            for (int j = 0; j <= i; j++) {
                var mj = m[j];
                double s = mi[j];
                for (int q = 0; q < j; q++) s -= mi[q] * mj[q];
                mi[j] = i == j ? Math.Sqrt(Math.Max(s, 1e-12)) : s / mj[j];
            }
        }
    }

    private static double[] Solve(double[][] l, double[] b) {
        int n = l.Length;
        var x = (double[])b.Clone();
        for (int i = 0; i < n; i++) {
            var li = l[i];
            double s = x[i];
            for (int j = 0; j < i; j++) s -= li[j] * x[j];
            x[i] = s / li[i];
        }
        for (int i = n - 1; i >= 0; i--) {
            x[i] /= l[i][i];
            var li = l[i];
            for (int j = 0; j < i; j++) x[j] -= li[j] * x[i];
        }
        return x;
    }
}
