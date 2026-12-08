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
using System.Runtime.InteropServices;
using NINA.Camera.PlayerOneSdk.Native;
using NINA.Core.Enum;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using static NINA.Camera.PlayerOneSdk.Native.PoaNative;

namespace NINA.Camera.PlayerOneSdk;

/// <summary>
/// <see cref="ICamera"/> backend for PlayerOne cameras over the native
/// PlayerOneCamera SDK. Same shape as the SVBony / ZWO backends: full still
/// capture + cooler + ROI, plus native video streaming (dedicated pull thread
/// looping POAGetImageData) so CameraStreamService gets the native path. This
/// is the high-fps path for PlayerOne planetary cams (e.g. Mars-C / Neptune).
/// </summary>
public sealed class PlayerOneSdkCamera : ICamera {
    private readonly int _cameraId;
    private bool _connected;
    private string? _disconnectReason;

    private int _maxX, _maxY, _bitDepth = 16;
    private double _pixelSize;
    private BayerPatternEnum _bayer = BayerPatternEnum.None;
    private bool _isColor, _supportsCooler;
    private int _gainMin, _gainMax;
    private double? _minExpSec, _maxExpSec;
    private int _offset;

    private int _gain;
    private double _exposureSec = 0.03;
    private int _roiX, _roiY, _roiW, _roiH, _bin = 1;
    // Last geometry actually written to the SDK, for ApplyRoi's idempotency
    // guard. Reset on connect, where the camera comes up at its own full frame.
    private bool _roiApplied;
    private int _lastRoiX, _lastRoiY, _lastRoiW, _lastRoiH, _lastRoiBin;
    private POAImgFormat _imgFormat = POAImgFormat.POA_RAW16;
    // Colour camera binning with POA_MONO_BIN on: the SDK says the binned
    // frame loses its Bayer pattern, so it must not be tagged as one.
    private bool _monoBin;
    // Sensor mode the operator chose, put back after a reopen; -1 = untouched.
    private int _sensorMode = -1;

    private readonly ConcurrentDictionary<int, Action<IImageData>> _streamSubs = new();
    private int _nextSubId;
    private volatile bool _streaming;
    /// <summary>STREAMSTALL: why the last native stream gave up, or null.</summary>
    public string? LastStreamError { get; private set; }
    /// <summary>Capture restarts performed on the current stream because the SDK went silent.</summary>
    public int StreamRestarts { get; private set; }
    /// <summary>Full close/reopen recoveries performed on the current stream.</summary>
    public int StreamReopens { get; private set; }

    private Thread? _streamThread;
    private CancellationTokenSource? _streamCts;
    private readonly object _gate = new();
    // The PlayerOne (POA) SDK is NOT thread-safe per camera handle: a control
    // read from the WS status tick (Temperature/Cooler) concurrent with the pull
    // thread's POAGetImageData wedges/crashes the native lib a few seconds into a
    // stream. This lock serialises every individual SDK call so get/set/grab
    // never overlap. Held only for the duration of one native call (incl. the
    // blocking POAGetImageData, which has its own waitMs), never across the loop.
    private readonly object _sdk = new();

    public PlayerOneSdkCamera(string deviceId) {
        PlayerOneRegistry.EnsureResolver();
        _cameraId = int.TryParse(deviceId, out var id) ? id : 0;
        DeviceName = $"PlayerOne #{_cameraId}";
    }

    public string DeviceName { get; private set; }
    public bool IsConnected => _connected;
    public string? DisconnectReason => _disconnectReason;
    public CameraStates State { get; private set; } = CameraStates.NoState;

    // Cache the last valid reading so WrapFrame can stamp CCD-TEMP into the
    // FITS without an extra locked SDK read on every streamed frame (the WS
    // status tick refreshes this every ~2 s).
    private double _lastTempC = double.NaN;
    public double Temperature {
        get {
            var t = _connected ? ReadFloat(POAConfig.POA_TEMPERATURE) : double.NaN;
            if (!double.IsNaN(t)) _lastTempC = t;
            return t;
        }
    }
    public bool CoolerOn => _connected && _supportsCooler && ReadInt(POAConfig.POA_COOLER) != 0;
    public double CoolerPower => _connected && _supportsCooler ? ReadInt(POAConfig.POA_COOLER_POWER) : 0;
    public int BinX => _bin;
    public int BinY => _bin;
    public int BitDepth => _bitDepth > 8 ? 16 : 8;
    public int MaxX => _maxX;
    public int MaxY => _maxY;
    public double PixelSizeX => _pixelSize;
    public double PixelSizeY => _pixelSize;
    public int Gain => _gain;
    /// <summary>The SDK answers this outright, from POACameraProperties.isColorCamera,
    /// so the live stacker never has to guess mono-vs-colour from an
    /// absent Bayer pattern.</summary>
    public bool? IsColorSensor => _connected ? _isColor : null;

    public int GainMin => _gainMin;
    public int GainMax => _gainMax;

    /// <summary>Exposure bounds from the POA_EXPOSURE config attributes, cached
    /// at connect (fixed per camera). null when the SDK didn't answer.</summary>
    public double? MinExposureSeconds => _connected ? _minExpSec : null;
    public double? MaxExposureSeconds => _connected ? _maxExpSec : null;

    public IReadOnlyList<int> IsoOptions { get; } = Array.Empty<int>();
    public int SelectedIso => 0;

    public CameraCapabilities Capabilities => new(
        SupportsCooler: _supportsCooler,
        SupportsBinning: true,
        SupportsRoi: true,
        SupportsIso: false,
        SupportsBulb: false,
        SupportsVideoStream: true,
        SupportsWhiteBalance: false);

    public Task ConnectAsync(CancellationToken ct = default) => Task.Run(() => {
        var info = new POACameraProperties();
        if (POAGetCameraPropertiesByID(_cameraId, ref info) != POAErrors.POA_OK)
            throw new InvalidOperationException($"PlayerOne camera id {_cameraId} not found.");

        var openErr = POAOpenCamera(_cameraId);
        if (openErr != POAErrors.POA_OK)
            throw new InvalidOperationException(
                $"Failed to open the PlayerOne camera (POAOpenCamera: {openErr}). " +
                "The camera may already be in use by another process. If an INDI " +
                "driver for this camera is connected, disconnect it (or remove it " +
                "from the running indiserver profile) before using the native SDK backend.");
        Check(POAInitCamera(_cameraId), "POAInitCamera");

        if (!string.IsNullOrWhiteSpace(info.cameraModelName)) DeviceName = info.cameraModelName;
        _maxX = info.maxWidth;
        _maxY = info.maxHeight;
        _bitDepth = info.bitDepth;
        _isColor = info.isColorCamera != 0;
        _bayer = _isColor ? MapBayer(info.bayerPattern) : BayerPatternEnum.None;
        _pixelSize = info.pixelSize;
        _supportsCooler = info.isHasCooler != 0;
        _heaterProbed = false;

        // Gain range from the config attributes.
        var attr = new POAConfigAttributes();
        if (POAGetConfigAttributesByConfigID(_cameraId, POAConfig.POA_GAIN, ref attr) == POAErrors.POA_OK) {
            _gainMin = attr.minValue.intValue;
            _gainMax = attr.maxValue.intValue;
        }
        // Exposure range, likewise from the config attributes. POA_EXPOSURE is
        // an integer config in MICROSECONDS.
        _minExpSec = null; _maxExpSec = null;
        try {
            var expAttr = new POAConfigAttributes();
            if (POAGetConfigAttributesByConfigID(_cameraId, POAConfig.POA_EXPOSURE, ref expAttr) == POAErrors.POA_OK) {
                long emin = expAttr.minValue.intValue, emax = expAttr.maxValue.intValue;
                if (emin > 0 && emax > emin) {
                    _minExpSec = emin / 1_000_000.0;
                    _maxExpSec = emax / 1_000_000.0;
                }
            }
        } catch { }

        _imgFormat = _bitDepth > 8 ? POAImgFormat.POA_RAW16 : POAImgFormat.POA_RAW8;
        POASetImageFormat(_cameraId, _imgFormat);
        _roiX = 0; _roiY = 0; _roiW = _maxX; _roiH = _maxY; _bin = 1;
        POASetImageBin(_cameraId, 1);
        POASetImageSize(_cameraId, _maxX, _maxY);
        POASetImageStartPos(_cameraId, 0, 0);
        // Seed ApplyRoi's idempotency guard with what we just wrote, so the usual
        // "reset to full frame" calls right after connect are no-ops.
        _lastRoiX = 0; _lastRoiY = 0; _lastRoiW = _maxX; _lastRoiH = _maxY; _lastRoiBin = 1;
        _roiApplied = true;
        ReleaseAutoModes();
        _monoBin = _isColor && ReadInt(POAConfig.POA_MONO_BIN) != 0;
        _sensorMode = -1;
        _gain = ReadInt(POAConfig.POA_GAIN);
        _offset = ReadInt(POAConfig.POA_OFFSET);
        _connected = true;
        _disconnectReason = null;
        State = CameraStates.Idle;
    }, ct);

    public Task DisconnectAsync(CancellationToken ct = default) => Task.Run(() => {
        try { StopStreamCore(); } catch { }
        if (_connected) { try { POACloseCamera(_cameraId); } catch { } }
        _connected = false;
        // A disconnect the operator asked for is not news.
        _disconnectReason = null;
        State = CameraStates.NoState;
    }, ct);

    public Task SetBinningAsync(int binX, int binY, CancellationToken ct = default) {
        _bin = Math.Max(1, binX); ApplyRoi(); return Task.CompletedTask;
    }

    public Task SetTemperatureAsync(double temperature, CancellationToken ct = default) {
        if (_supportsCooler)
            lock (_sdk)
                POASetConfig(_cameraId, POAConfig.POA_TARGET_TEMP, POAConfigValue.Int((int)Math.Round(temperature)), POABool.POA_FALSE);
        return Task.CompletedTask;
    }

    // Lens (window) heater, POA_HEATER_POWER 0..100 % ("LensHeaterPowerPerc").
    // Probed once per connection: the status loop reads it every second.
    private bool _heaterProbed, _heaterOk;
    private int _heaterDefault, _heaterLast;

    private bool HeaterAvailable() {
        if (_heaterProbed) return _heaterOk;
        _heaterProbed = true;
        try {
            lock (_sdk) {
                var attr = new POAConfigAttributes();
                _heaterOk = CameraConfigs().Contains(POAConfig.POA_HEATER_POWER)
                    && POAGetConfigAttributesByConfigID(_cameraId, POAConfig.POA_HEATER_POWER, ref attr) == POAErrors.POA_OK
                    && attr.isWritable != 0;
                _heaterDefault = _heaterOk ? attr.defaultValue.intValue : 0;
            }
        } catch { _heaterOk = false; }
        return _heaterOk;
    }

    /// <summary>The power the on switch uses: the last one seen above zero,
    /// else the camera's default, else half power.</summary>
    internal static int HeaterOnPower(int last, int def) =>
        last is > 0 and <= 100 ? last : def is > 0 and <= 100 ? def : 50;

    public CameraAntiDew? AntiDew {
        get {
            if (!_connected || !HeaterAvailable()) return null;
            int p = ReadInt(POAConfig.POA_HEATER_POWER);
            if (p > 0) _heaterLast = p;
            return new CameraAntiDew(p > 0, p, 100);
        }
    }

    public Task<bool> SetAntiDewAsync(bool on, CancellationToken ct = default) {
        if (!_connected || !HeaterAvailable()) return Task.FromResult(false);
        int p = on ? HeaterOnPower(_heaterLast, _heaterDefault) : 0;
        POAErrors rc;
        lock (_sdk) rc = POASetConfig(_cameraId, POAConfig.POA_HEATER_POWER, POAConfigValue.Int(p), POABool.POA_FALSE);
        return Task.FromResult(rc == POAErrors.POA_OK);
    }

    public Task SetCoolerAsync(bool on, CancellationToken ct = default) {
        if (_supportsCooler)
            lock (_sdk)
                POASetConfig(_cameraId, POAConfig.POA_COOLER, POAConfigValue.Bool(on), POABool.POA_FALSE);
        return Task.CompletedTask;
    }

    public Task SetIsoAsync(int iso, CancellationToken ct = default) => Task.CompletedTask;

    // Set by AbortExposureAsync so the still poll stops waiting for a frame
    // that the stopped exposure will never deliver.
    private volatile bool _stillAborted;

    public Task AbortExposureAsync(CancellationToken ct = default) {
        _stillAborted = true;
        lock (_sdk) { try { POAStopExposure(_cameraId); } catch { } }
        State = CameraStates.Idle;
        return Task.CompletedTask;
    }

    public Task SetSubframeAsync(int x, int y, int width, int height, CancellationToken ct = default) {
        if (width <= 0 || height <= 0) { _roiX = 0; _roiY = 0; _roiW = _maxX; _roiH = _maxY; }
        else { _roiX = x; _roiY = y; _roiW = width; _roiH = height; }
        ApplyRoi();
        return Task.CompletedTask;
    }

    private void ApplyRoi() {
        if (!_connected) return;
        // PlayerOne forbids changing ROI/format DURING capture (the exposure must
        // be stopped). While a stream is running just stash the fields; they take
        // effect on the next StartVideoStreamAsync, which re-applies ROI while
        // stopped.
        if (_streaming) return;
        // PlayerOne wants width % 4 == 0 and height % 2 == 0 (post-bin).
        int w = Math.Max(4, (_roiW / _bin) & ~3);
        int h = Math.Max(2, (_roiH / _bin) & ~1);
        // Idempotency guard, mirroring SVBony (SvbonySdkCamera.ApplyRoi) and the
        // INDI CCD_FRAME guard: skip the SDK writes when the geometry is already
        // what we asked for. Slew-and-centre, plate solve and autofocus all call
        // SetSubframeAsync(0,0,0,0) around every capture — always the SAME
        // full-frame geometry — so without this each one was three redundant SDK
        // writes on a driver whose own comment (above) says ROI must not change
        // during capture. It also closes most of the mid-still race: `_streaming`
        // only covers the video stream, so a SetSubframeAsync landing during a
        // STILL used to write ROI mid-exposure; the common no-op case now never
        // touches the SDK at all.
        if (_roiApplied && _lastRoiX == _roiX && _lastRoiY == _roiY
                && _lastRoiW == w && _lastRoiH == h && _lastRoiBin == _bin) return;
        lock (_sdk) {
            POASetImageBin(_cameraId, _bin);
            POASetImageSize(_cameraId, w, h);
            POASetImageStartPos(_cameraId, _roiX / _bin, _roiY / _bin);
        }
        _lastRoiX = _roiX; _lastRoiY = _roiY;
        _lastRoiW = w; _lastRoiH = h; _lastRoiBin = _bin;
        _roiApplied = true;
    }

    public Task<IImageData> CaptureAsync(double exposureSeconds, CaptureOptions? opts = null,
                                         CancellationToken ct = default) => Task.Run<IImageData>(() => {
        lock (_gate) {
            if (_streaming) throw new InvalidOperationException("Stop the video stream before a still exposure.");
            // Re-assert the 16-bit pixel format before the still, mirroring the
            // SVBony native path. We own the SDK handle exclusively so it can't
            // be flipped to RAW8 like an external INDI driver can, but this
            // keeps the native backends consistent + future-proof.
            lock (_sdk) POASetImageFormat(_cameraId, _imgFormat);
            ApplyExposureGain(exposureSeconds, opts?.Gain, opts?.Offset);
            GetRoi(out var w, out var h);
            var bytes = new byte[(long)w * h * BytesPerPixel()];
            // Upper bound for the whole wait, never under the readout margin the
            // other native stills use.
            int waitMs = (int)Math.Max(exposureSeconds * 1000 * 2 + 500, exposureSeconds * 1000 + 8000);
            State = CameraStates.Exposing;
            _stillAborted = false;
            lock (_sdk) {
                // Same defensive stop the stream path does (see
                // StartVideoStreamAsync, whose comment names POAStartExposure as
                // the call that wedges the driver when the SDK still thinks it's
                // exposing). Stills churn a full start/stop PER FRAME, so bursts
                // of slew+solve / autofocus captures hit this far harder than
                // video ever does — that's how the SVBony twin failed in the
                // field. A stop on an idle camera is a harmless no-op.
                try { POAStopExposure(_cameraId); } catch { }
                Check(POAStartExposure(_cameraId, POABool.POA_TRUE), "POAStartExposure");
            }
            try {
                // Poll POAImageReady (the same wait N.I.N.A. uses) and fetch the
                // data only once it is there, so the SDK lock is held for one
                // short call at a time. Waiting inside POAGetImageData held it
                // for the whole exposure, and every temperature and cooler read
                // queued behind it (issue #101).
                var err = NINA.Image.Portable.Streaming.StillFramePoll.Wait(wait => {
                    var ready = POABool.POA_FALSE;
                    POAErrors rc;
                    lock (_sdk) rc = POAImageReady(_cameraId, ref ready);
                    if (rc != POAErrors.POA_OK) return rc;
                    if (ready != POABool.POA_TRUE) {
                        Thread.Sleep(Math.Min(wait, 50));
                        return POAErrors.POA_ERROR_TIMEOUT;
                    }
                    lock (_sdk) return POAGetImageData(_cameraId, bytes, new CLong(bytes.Length), wait);
                }, POAErrors.POA_ERROR_TIMEOUT, waitMs, () => _stillAborted, ct);
                Check(err, "POAGetImageData");
            } finally {
                lock (_sdk) { try { POAStopExposure(_cameraId); } catch { } }
                State = CameraStates.Idle;
            }
            return WrapFrame(bytes, w, h);
        }
    }, ct);

    public bool IsStreaming => _streaming;

    public IDisposable SubscribeVideoFrames(Action<IImageData> handler) {
        var id = Interlocked.Increment(ref _nextSubId);
        _streamSubs[id] = handler;
        return new Sub(this, id);
    }

    public Task StartVideoStreamAsync(VideoStreamOptions? opts = null, CancellationToken ct = default)
        => Task.Run(() => {
            lock (_gate) {
                if (_streaming) return;
                if (opts?.BinX is int b) _bin = Math.Max(1, b);
                ApplyExposureGain(opts?.ExposureSeconds ?? _exposureSec, opts?.Gain);
                // Re-apply ROI + output format while STOPPED (PlayerOne forbids
                // changing them during capture). This also picks up any ROI set
                // via SetSubframe while a previous stream was running (ApplyRoi
                // defers the SDK write during capture). _streaming is still false
                // here, so ApplyRoi runs.
                ApplyRoi();
                lock (_sdk) {
                    POASetImageFormat(_cameraId, _imgFormat);
                    // Defensive: if a previous session didn't stop cleanly the SDK
                    // is still "exposing", and a second POAStartExposure then wedges
                    // the driver. A stop on an idle camera is a harmless no-op.
                    try { POAStopExposure(_cameraId); } catch { }
                    Check(POAStartExposure(_cameraId, POABool.POA_FALSE), "POAStartExposure");
                }
                _streamCts = new CancellationTokenSource();
                _streaming = true;
                State = CameraStates.Exposing;
                _streamThread = new Thread(() => PullLoop(_streamCts.Token)) {
                    IsBackground = true, Name = "PlayerOne-stream"
                };
                _streamThread.Start();
            }
        }, ct);

    public Task StopVideoStreamAsync(CancellationToken ct = default) => Task.Run(StopStreamCore, ct);

    private void StopStreamCore() {
        Thread? t;
        lock (_gate) {
            if (!_streaming) return;
            _streaming = false;
            _streamCts?.Cancel();
            t = _streamThread; _streamThread = null;
        }
        // Join the pull thread BEFORE touching the SDK so its in-flight
        // POAGetImageData (holding _sdk) has finished — then POAStopExposure under
        // _sdk can't run concurrently with it. Generous timeout so a long-exposure
        // GetImageData can return first.
        try { t?.Join(5000); } catch { }
        lock (_sdk) { try { POAStopExposure(_cameraId); } catch { } }
        State = CameraStates.Idle;
    }

    private void PullLoop(CancellationToken ct) {
        GetRoi(out var w, out var h);
        var buf = new byte[(long)w * h * BytesPerPixel()];
        LastStreamError = null; StreamRestarts = 0; StreamReopens = 0;
        int restarts = 0; bool reopened = false;
        var lastFrame = DateTime.UtcNow;
        while (!ct.IsCancellationRequested && _streaming) {
            // STREAMSTALL (ported from the ASI backend): the poll follows the
            // CURRENT exposure (it was computed once, so an exposure raised
            // live could never be waited for) and is capped short; a stall is
            // decided by wall clock, then capture restart, then camera reopen.
            double exp = _exposureSec;
            int waitMs = NINA.Image.Portable.Streaming.StreamStallPolicy.PollWaitMs(exp);
            POAErrors err;
            lock (_sdk) err = POAGetImageData(_cameraId, buf, new CLong(buf.Length), waitMs);
            if (err == POAErrors.POA_OK) {
                lastFrame = DateTime.UtcNow; restarts = 0; reopened = false;
                IImageData frame;
                try { frame = WrapFrame(buf, w, h); } catch { continue; }
                foreach (var s in _streamSubs.Values) { try { s(frame); } catch { } }
                continue;
            }
            if (!NINA.Image.Portable.Streaming.StreamStallPolicy.IsStalled(lastFrame, DateTime.UtcNow, exp)) continue;
            if (restarts >= NINA.Image.Portable.Streaming.StreamStallPolicy.MaxRestarts) {
                if (!reopened) {
                    reopened = true; StreamReopens++;
                    if (ReopenCamera()) { lastFrame = DateTime.UtcNow; restarts = 0; continue; }
                }
                LastStreamError = $"PlayerOne video stream stalled: no frame for "
                    + $"{NINA.Image.Portable.Streaming.StreamStallPolicy.StallAfter(exp).TotalSeconds:0}s after {restarts} capture restarts "
                    + $"and a camera reopen (last SDK result {err}).";
                lock (_gate) { _streaming = false; }
                lock (_sdk) { try { POAStopExposure(_cameraId); } catch { } }
                State = CameraStates.Idle;
                return;
            }
            restarts++; StreamRestarts = restarts;
            lock (_sdk) {
                try { POAStopExposure(_cameraId); } catch { }
                try { POAStartExposure(_cameraId, POABool.POA_FALSE); } catch { }
            }
            lastFrame = DateTime.UtcNow;
        }
    }

    /// <summary>STREAMSTALL: retune the running continuous exposure in place.
    /// The capture is paused around the control writes (writing an exposure
    /// into a running capture is what wedged the ASI585 on an ARM host), so
    /// no stop/start of the whole stream and no pull-thread tear-down. A
    /// binning change still needs the restart, so that returns false.</summary>
    public Task<bool> UpdateVideoStreamAsync(VideoStreamOptions opts, CancellationToken ct = default) {
        lock (_gate) {
            if (!_streaming) return Task.FromResult(false);
            if (opts.BinX is int b && b != _bin) return Task.FromResult(false);
            lock (_sdk) {
                try { POAStopExposure(_cameraId); } catch { }
                ApplyExposureGain(opts.ExposureSeconds ?? _exposureSec, opts.Gain);
                try { POAStartExposure(_cameraId, POABool.POA_FALSE); } catch { }
            }
            return Task.FromResult(true);
        }
    }

    /// <summary>STREAMSTALL: the automated form of "disconnect and reconnect":
    /// close, reopen and re-init the SDK handle, re-apply format, ROI,
    /// exposure and gain, and start the continuous exposure again.</summary>
    private bool ReopenCamera() {
        lock (_sdk) {
            try { POAStopExposure(_cameraId); } catch { }
            try { POACloseCamera(_cameraId); } catch { }
            Thread.Sleep(500);
            if (POAOpenCamera(_cameraId) != POAErrors.POA_OK) return false;
            if (POAInitCamera(_cameraId) != POAErrors.POA_OK) return false;
            _roiApplied = false;
            // Put back what changes how frames are read: the sensor mode, and
            // mono bin, which the Bayer tag on every frame follows.
            if (_sensorMode >= 0) POASetSensorMode(_cameraId, _sensorMode);
            if (_monoBin) POASetConfig(_cameraId, POAConfig.POA_MONO_BIN, POAConfigValue.Bool(true), POABool.POA_FALSE);
        }
        ApplyExposureGain(_exposureSec, _gain, _offset);
        bool wasStreaming = _streaming;
        lock (_gate) { _streaming = false; }   // ApplyRoi skips writes while streaming
        try { ApplyRoi(); } finally { lock (_gate) { _streaming = wasStreaming; } }
        lock (_sdk) {
            POASetImageFormat(_cameraId, _imgFormat);
            return POAStartExposure(_cameraId, POABool.POA_FALSE) == POAErrors.POA_OK;
        }
    }

    private void ApplyExposureGain(double exposureSeconds, int? gainOverride, int? offsetOverride = null) {
        _exposureSec = exposureSeconds > 0 ? exposureSeconds : _exposureSec;
        if (gainOverride is int g) _gain = g;
        if (offsetOverride is int o) _offset = o;
        // Serialise the control writes against the streaming pull thread / status
        // reads (see _sdk note): live exposure/gain tuning during a stream would
        // otherwise race POAGetImageData.
        lock (_sdk) {
            POASetConfig(_cameraId, POAConfig.POA_EXPOSURE,
                POAConfigValue.Int((int)Math.Round(_exposureSec * 1_000_000)), POABool.POA_FALSE);
            POASetConfig(_cameraId, POAConfig.POA_GAIN, POAConfigValue.Int(_gain), POABool.POA_FALSE);
            if (offsetOverride is int)
                POASetConfig(_cameraId, POAConfig.POA_OFFSET, POAConfigValue.Int(_offset), POABool.POA_FALSE);
        }
    }

    private int BytesPerPixel() => _imgFormat == POAImgFormat.POA_RAW16 ? 2 : 1;

    private void GetRoi(out int w, out int h) {
        POAErrors rc; int rw, rh;
        lock (_sdk) rc = POAGetImageSize(_cameraId, out rw, out rh);
        if (rc == POAErrors.POA_OK && rw > 0 && rh > 0) {
            w = rw; h = rh;
        } else {
            w = _roiW > 0 ? _roiW / _bin : _maxX;
            h = _roiH > 0 ? _roiH / _bin : _maxY;
        }
    }

    private IImageData WrapFrame(byte[] bytes, int w, int h) {
        var pixels = new ushort[(long)w * h];
        if (_imgFormat == POAImgFormat.POA_RAW16)
            Buffer.BlockCopy(bytes, 0, pixels, 0, pixels.Length * 2);
        else
            for (int i = 0; i < pixels.Length; i++) pixels[i] = (ushort)(bytes[i] << 8);
        var bayer = EffectiveBayer(_bayer, _monoBin, _bin);
        var props = new ImageProperties {
            Width = w, Height = h, BitDepth = BitDepth,
            IsBayered = bayer != BayerPatternEnum.None, BayerPattern = bayer,
            // RAW16 delivers right-aligned raw ADC values; advertise the real
            // depth so the SER recorder left-aligns to the 16-bit container the
            // way planetary tools expect. RAW8 is already widened above.
            SignificantBitDepth = _imgFormat == POAImgFormat.POA_RAW16 ? _bitDepth : 0,
        };
        var meta = new ImageMetaData();
        meta.Camera.Name = DeviceName;
        meta.Camera.Gain = _gain;
        // Stamp the integration time so the FITS/XISF writers emit EXPTIME /
        // EXPOSURE (otherwise native-SDK frames saved with no exposure value).
        meta.Exposure.ExposureTime = _exposureSec;
        // Binning + sensor temperature — essential for matching calibration
        // frames (darks/flats); otherwise absent from native-SDK FITS.
        meta.Camera.BinX = (short)_bin;
        meta.Camera.BinY = (short)_bin;
        if (!double.IsNaN(_lastTempC)) meta.Camera.Temperature = _lastTempC;
        meta.Camera.Offset = _offset;
        meta.Camera.PixelSizeX = _pixelSize;
        meta.Camera.PixelSizeY = _pixelSize;
        // FITS/XISF writers stamp BAYERPAT from meta.Camera.BayerPattern, not
        // props, propagate the detected pattern so OSC frames save with it.
        meta.Camera.BayerPattern = bayer;
        return new BaseImageData(pixels, props, meta);
    }

    private int ReadInt(POAConfig c) {
        try {
            var v = new POAConfigValue(); var a = POABool.POA_FALSE;
            // Serialise against the streaming pull thread (see _sdk note).
            lock (_sdk) {
                var rc = POAGetConfig(_cameraId, c, ref v, ref a);
                if (rc == POAErrors.POA_OK) return v.intValue;
                NoteSdkResult(rc);
            }
        } catch { }
        return 0;
    }

    private double ReadFloat(POAConfig c) {
        try {
            var v = new POAConfigValue(); var a = POABool.POA_FALSE;
            // Serialise against the streaming pull thread (see _sdk note).
            lock (_sdk) {
                var rc = POAGetConfig(_cameraId, c, ref v, ref a);
                if (rc == POAErrors.POA_OK) return v.floatValue;
                NoteSdkResult(rc);
            }
        } catch { }
        return double.NaN;
    }

    /// <summary>
    /// Drop the connection when the SDK says the camera is not there. The
    /// status loop reads temperature and cooler power once a second, so the
    /// answer is already being fetched; before this it was discarded and an
    /// unplugged camera reported itself connected for ever. Only the two
    /// unambiguous codes count: a timeout is a bad moment, not a missing
    /// camera.
    /// </summary>
    public void MarkRemoved(string reason) {
        if (!_connected) return;
        _connected = false;
        _streaming = false;
        _disconnectReason = reason;
    }

    private void NoteSdkResult(POAErrors rc) {
        if (rc != POAErrors.POA_ERROR_DEVICE_NOT_FOUND
            && rc != POAErrors.POA_ERROR_INVALID_ID) return;
        if (!_connected) return;
        _connected = false;
        _streaming = false;
        _disconnectReason = rc == POAErrors.POA_ERROR_DEVICE_NOT_FOUND
            ? "the camera reported itself removed from the USB bus"
            : "the SDK no longer knows this camera id, which is what a removed camera looks like";
    }

    // ----- Dynamic control panel (self-describing via POAGetConfigAttributes) -----

    /// <summary>Configs the panel leaves out. The ST4 guide pulses are
    /// momentary relays: a toggle left on drives the mount until it is turned
    /// off. POA_EXP repeats POA_EXPOSURE in seconds. The four flip configs
    /// become one "Flip" list. POA_HEATER is a deprecated read-only mirror of
    /// the heater power.</summary>
    internal static bool HiddenFromPanel(POAConfig cfg) => cfg switch {
        POAConfig.POA_GUIDE_NORTH or POAConfig.POA_GUIDE_SOUTH
            or POAConfig.POA_GUIDE_EAST or POAConfig.POA_GUIDE_WEST => true,
        POAConfig.POA_EXP => true,
        POAConfig.POA_FLIP_NONE or POAConfig.POA_FLIP_HORI
            or POAConfig.POA_FLIP_VERT or POAConfig.POA_FLIP_BOTH => true,
        POAConfig.POA_HEATER => true,
        _ => false,
    };

    internal static readonly string[] FlipOptions = { "None", "Horizontal", "Vertical", "Both" };

    /// <summary>The flip config for a "Flip" choice: setting it selects that
    /// flip (the SDK ignores the value written).</summary>
    internal static POAConfig FlipConfig(int index) => POAConfig.POA_FLIP_NONE + Math.Clamp(index, 0, 3);

    /// <summary>The Bayer order a frame really has: mono bin merges each
    /// Bayer cell when binning, so a binned frame is grey.</summary>
    internal static BayerPatternEnum EffectiveBayer(BayerPatternEnum sensor, bool monoBin, int bin)
        => monoBin && bin > 1 ? BayerPatternEnum.None : sensor;

    /// <summary>Exposure, gain and white balance put back to manual at connect.
    /// A config left on auto overrides what Polaris writes in video mode: a
    /// ToupTek camera that came up with auto exposure on ignored every
    /// exposure set in the live view.</summary>
    private void ReleaseAutoModes() {
        POAConfig[] cfgs = { POAConfig.POA_EXPOSURE, POAConfig.POA_GAIN,
                             POAConfig.POA_WB_R, POAConfig.POA_WB_G, POAConfig.POA_WB_B };
        lock (_sdk) {
            foreach (var cfg in cfgs) {
                var v = new POAConfigValue(); var a = POABool.POA_FALSE;
                if (POAGetConfig(_cameraId, cfg, ref v, ref a) == POAErrors.POA_OK && a == POABool.POA_TRUE)
                    POASetConfig(_cameraId, cfg, POAConfigValue.Int(v.intValue), POABool.POA_FALSE);
            }
        }
    }

    /// <summary>Every config this camera has, by asking the SDK for its list.
    /// The POAConfig enum used to be the list, and it named only seven, so
    /// white balance, USB bandwidth, frame limit, fan, heater and the bin
    /// options never reached the panel.</summary>
    private List<POAConfig> CameraConfigs() {
        var ids = new List<POAConfig>();
        if (POAGetConfigsCount(_cameraId, out var n) == POAErrors.POA_OK) {
            for (int i = 0; i < n; i++) {
                var attr = new POAConfigAttributes();
                if (POAGetConfigAttributes(_cameraId, i, ref attr) == POAErrors.POA_OK && !ids.Contains(attr.configID))
                    ids.Add(attr.configID);
            }
        }
        if (ids.Count == 0) ids.AddRange(Enum.GetValues<POAConfig>());
        return ids;
    }

    public IReadOnlyList<CameraControl> GetControls() {
        var list = new List<CameraControl>();
        if (!_connected) return list;
        try {
            lock (_sdk) {
                foreach (POAConfig cfg in CameraConfigs()) {
                    if (HiddenFromPanel(cfg)) continue;
                    var attr = new POAConfigAttributes();
                    if (POAGetConfigAttributesByConfigID(_cameraId, cfg, ref attr) != POAErrors.POA_OK) continue;
                    double min, max, def; string vt;
                    switch (attr.valueType) {
                        case POAValueType.VAL_FLOAT:
                            min = attr.minValue.floatValue; max = attr.maxValue.floatValue;
                            def = attr.defaultValue.floatValue; vt = "float"; break;
                        case POAValueType.VAL_BOOL:
                            min = 0; max = 1; def = attr.defaultValue.intValue; vt = "bool"; break;
                        default:
                            min = attr.minValue.intValue; max = attr.maxValue.intValue;
                            def = attr.defaultValue.intValue; vt = "int"; break;
                    }
                    double cur = def; bool isAuto = false;
                    if (attr.isReadable != 0) {
                        var val = new POAConfigValue(); var pa = POABool.POA_FALSE;
                        if (POAGetConfig(_cameraId, cfg, ref val, ref pa) == POAErrors.POA_OK) {
                            cur = attr.valueType == POAValueType.VAL_FLOAT ? val.floatValue : val.intValue;
                            isAuto = pa == POABool.POA_TRUE;
                        }
                    }
                    string name = string.IsNullOrWhiteSpace(attr.szConfName) ? cfg.ToString() : attr.szConfName.Trim();
                    list.Add(new CameraControl(cfg.ToString(), name, attr.szDescription?.Trim(),
                        cur, min, max, def, attr.isWritable != 0, isAuto, attr.isSupportAuto != 0, vt));
                }
                AddFlipControl(list);
                AddSensorModeControl(list);
            }
        } catch { }
        return list;
    }

    /// <summary>The four flip configs as one list. Mono cameras only: on a
    /// colour camera a flip may change the Bayer order the frame is read in,
    /// and Polaris tags every frame with the sensor's own.</summary>
    private void AddFlipControl(List<CameraControl> list) {
        if (_isColor) return;
        var attr = new POAConfigAttributes();
        if (POAGetConfigAttributesByConfigID(_cameraId, POAConfig.POA_FLIP_NONE, ref attr) != POAErrors.POA_OK) return;
        int cur = 0;
        for (int i = 1; i < FlipOptions.Length; i++) {
            var v = new POAConfigValue(); var a = POABool.POA_FALSE;
            if (POAGetConfig(_cameraId, FlipConfig(i), ref v, ref a) == POAErrors.POA_OK && v.intValue != 0) { cur = i; break; }
        }
        list.Add(new CameraControl("Flip", "Flip", "Mirror the image horizontally, vertically or both",
            cur, 0, FlipOptions.Length - 1, 0, Writable: true, Auto: false, AutoSupported: false, "enum", FlipOptions));
    }

    /// <summary>Sensor modes (e.g. Normal, LowNoise, HDR on the Uranus) are not
    /// a config, so the panel never listed them.</summary>
    private void AddSensorModeControl(List<CameraControl> list) {
        if (POAGetSensorModeCount(_cameraId, out var n) != POAErrors.POA_OK || n <= 0) return;
        var names = new List<string>(); var descs = new List<string>();
        for (int i = 0; i < n; i++) {
            var info = new POASensorModeInfo();
            string nm = POAGetSensorModeInfo(_cameraId, i, ref info) == POAErrors.POA_OK
                        && !string.IsNullOrWhiteSpace(info.name) ? info.name.Trim() : $"Mode {i}";
            names.Add(nm);
            if (!string.IsNullOrWhiteSpace(info.desc)) descs.Add($"{nm}: {info.desc.Trim()}");
        }
        int cur = POAGetSensorMode(_cameraId, out var m) == POAErrors.POA_OK ? m : 0;
        string desc = "Changed only while the live video is stopped."
                      + (descs.Count > 0 ? " " + string.Join(" ", descs) : "");
        list.Add(new CameraControl("SensorMode", "Sensor mode", desc,
            cur, 0, n - 1, 0, Writable: true, Auto: false, AutoSupported: false, "enum", names));
    }

    /// <summary>POASetSensorMode wants the exposure stopped, so it is refused
    /// while a stream runs (its pull thread sized the buffer for the current
    /// mode) and while a still holds the capture gate. The ROI is written
    /// again afterwards in case the mode change reset it.</summary>
    private bool SetSensorMode(int index) {
        if (_streaming || !Monitor.TryEnter(_gate)) return false;
        try {
            if (_streaming) return false;
            lock (_sdk) {
                if (POAGetSensorModeCount(_cameraId, out var n) != POAErrors.POA_OK || n <= 0) return false;
                index = Math.Clamp(index, 0, n - 1);
                if (POASetSensorMode(_cameraId, index) != POAErrors.POA_OK) return false;
                _roiApplied = false;
            }
            _sensorMode = index;
            ApplyRoi();
            return true;
        } finally { Monitor.Exit(_gate); }
    }

    public bool SetControl(string id, double value, bool auto) {
        if (!_connected) return false;
        try {
            if (id == "SensorMode") return SetSensorMode((int)Math.Round(value));
            if (id == "Flip") {
                if (_isColor) return false;
                lock (_sdk)
                    return POASetConfig(_cameraId, FlipConfig((int)Math.Round(value)),
                        POAConfigValue.Bool(true), POABool.POA_FALSE) == POAErrors.POA_OK;
            }
            if (!Enum.TryParse<POAConfig>(id, out var cfg) || HiddenFromPanel(cfg)) return false;
            bool ok;
            lock (_sdk) {
                var attr = new POAConfigAttributes();
                var vt = POAValueType.VAL_INT;
                if (POAGetConfigAttributesByConfigID(_cameraId, cfg, ref attr) == POAErrors.POA_OK)
                    vt = attr.valueType;
                var cv = vt == POAValueType.VAL_FLOAT
                    ? POAConfigValue.Float(value)
                    : POAConfigValue.Int((int)Math.Round(value));
                ok = POASetConfig(_cameraId, cfg, cv, auto ? POABool.POA_TRUE : POABool.POA_FALSE) == POAErrors.POA_OK;
            }
            if (ok) NoteConfigWritten(cfg, (int)Math.Round(value), auto);
            return ok;
        } catch { return false; }
    }

    /// <summary>Keeps the driver's own copy in step with a panel write: the
    /// next capture rewrites exposure, gain and offset from these fields, the
    /// FITS header reads them, and mono bin decides the Bayer tag.</summary>
    private void NoteConfigWritten(POAConfig cfg, int v, bool auto) {
        switch (cfg) {
            case POAConfig.POA_GAIN when !auto: _gain = v; break;
            case POAConfig.POA_EXPOSURE when !auto && v > 0: _exposureSec = v / 1_000_000.0; break;
            case POAConfig.POA_OFFSET: _offset = v; break;
            case POAConfig.POA_MONO_BIN: _monoBin = _isColor && v != 0; break;
            case POAConfig.POA_HEATER_POWER when v > 0: _heaterLast = v; break;
        }
    }

    private static BayerPatternEnum MapBayer(POABayerPattern p) => p switch {
        POABayerPattern.POA_BAYER_RG => BayerPatternEnum.RGGB,
        POABayerPattern.POA_BAYER_BG => BayerPatternEnum.BGGR,
        POABayerPattern.POA_BAYER_GR => BayerPatternEnum.GRBG,
        POABayerPattern.POA_BAYER_GB => BayerPatternEnum.GBRG,
        _ => BayerPatternEnum.None
    };

    private static void Check(POAErrors err, string op) {
        if (err != POAErrors.POA_OK)
            throw new InvalidOperationException($"PlayerOne {op} failed: {err}");
    }

    private sealed class Sub : IDisposable {
        private readonly PlayerOneSdkCamera _cam; private readonly int _id;
        public Sub(PlayerOneSdkCamera cam, int id) { _cam = cam; _id = id; }
        public void Dispose() => _cam._streamSubs.TryRemove(_id, out _);
    }
}