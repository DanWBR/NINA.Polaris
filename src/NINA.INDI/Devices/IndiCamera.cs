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

using Microsoft.Extensions.Logging;
using NINA.Core.Enum;
using NINA.Image.FileFormat.FITS;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.INDI.Client;
using NINA.INDI.Protocol;
using SkiaSharp;

namespace NINA.INDI.Devices;

public class IndiCamera : ICamera, IDisposable {
    private readonly IndiClient _client;
    private TaskCompletionSource<IImageData>? _exposureTcs;
    // FIELD7-1: true from the moment CCD_EXPOSURE is sent until the driver is done
    // exposing (BLOB delivered, timed out, or aborted). Guards SetSubframeAsync so
    // CCD_FRAME is never rewritten mid-exposure — that re-allocates the driver's
    // capture buffer and makes the readout time out (field log 2026-07-16: an
    // AF/solve teardown reset the SV405CC to full frame while a sub was still
    // exposing → SVB_ERROR_TIMEOUT). Deliberately NOT cleared when CaptureAsync is
    // merely CANCELLED: cancelling the awaiting task does not stop the driver's
    // soft-triggered exposure, so it stays "in flight" until a BLOB, timeout, or
    // an explicit abort actually ends it.
    private volatile bool _exposureInFlight;
    // Native CCD_VIDEO_STREAM subscribers, added by CameraStreamService
    // when a native stream is active. Frames arrive via OnBlobReceived
    // and fan out to every subscriber. Concurrent for safety against
    // late-arriving BLOBs after Stop.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Action<IImageData>> _streamSubscribers = new();
    private int _nextSubscriberId;
    private volatile bool _isStreaming;
    // What we last asked the driver for; see the CCD_VIDEO_STREAM handler.
    private volatile bool _streamWanted;
    // Counter of stream BLOBs that parsed as empty (FITSReader returned
    // Width=0 / Height=0, typically a driver that doesn't actually
    // emit FITS under CCD_VIDEO_STREAM). CameraStreamService reads this
    // to decide whether native streaming is producing usable frames or
    // whether it should bail out to loop mode.
    private int _emptyStreamFrameCount;
    // Last offset applied via CCD_CONTROLS, stamped into FITS metadata when the
    // driver's own BLOB header didn't carry an OFFSET card.
    private int _offset;
    // Set when the driver may no longer hold the controls we last wrote: a
    // capture that failed or timed out (indi_asi_ccd restarts the exposure
    // internally and can re-initialise the camera on the way, which puts the
    // hardware back at gain 0 / offset 0 while its properties still echo the
    // old values), and a CONNECTION or CCD_CONTROLS (re)definition. The next
    // capture then writes gain, offset and binning without consulting the
    // property snapshot.
    private volatile bool _resendControls = true;
    // Last non-None CFA pattern observed on CCD_CFA. An OSC sensor's
    // Bayer layout never changes during a session, so once we've seen it
    // we keep it: the INDI property store can transiently lose CCD_CFA
    // (right after a reconnect / driver property re-publish), which would
    // otherwise make a frame come back BayerPattern=None and save a colour
    // light with no BAYERPAT card (reopens as "mono" in the editor).
    private volatile BayerPatternEnum _lastCfa = BayerPatternEnum.None;
    public int EmptyStreamFrameCount => _emptyStreamFrameCount;

    public string DeviceName { get; }
    /// <summary>
    /// True only when the INDI client is up AND the device's per-device
    /// CONNECTION switch is in the CONNECT state. The legacy
    /// implementation just delegated to <c>_client.IsConnected</c> (the
    /// global server link), so the property reported true even after
    /// the user disconnected the device through the UI, causing the
    /// frontend toggle to flip itself back on within the next status
    /// tick. Reading the actual CONNECTION switch fixes that.
    /// </summary>
    public bool IsConnected
        => _removedReason == null
           && _client.IsConnected
           && _client.GetSwitch(DeviceName, "CONNECTION", "CONNECT");

    // Set when the camera's USB device left the bus while the driver went on
    // reporting CONNECTION=On, which is what indi_asi_ccd does: it asks the
    // same ZWO SDK that keeps answering for an unplugged camera. Cleared by
    // the next connect or disconnect.
    private volatile string? _removedReason;
    public string? DisconnectReason => _removedReason;

    public void MarkRemoved(string reason) {
        if (_removedReason == null && IsConnected) _removedReason = reason;
    }

    public CameraStates State {
        get {
            var prop = _client.GetProperty(DeviceName, "CCD_EXPOSURE");
            if (prop == null) return CameraStates.NoState;
            return prop.State switch {
                IndiPropertyState.Busy => CameraStates.Exposing,
                IndiPropertyState.Ok => CameraStates.Idle,
                IndiPropertyState.Alert => CameraStates.Error,
                _ => CameraStates.Idle
            };
        }
    }

    public double Temperature => _client.GetNumber(DeviceName, "CCD_TEMPERATURE", "CCD_TEMPERATURE_VALUE");
    public int BinX => (int)_client.GetNumber(DeviceName, "CCD_BINNING", "HOR_BIN");
    public int BinY => (int)_client.GetNumber(DeviceName, "CCD_BINNING", "VER_BIN");
    public bool CoolerOn => _client.GetSwitch(DeviceName, "CCD_COOLER", "COOLER_ON");

    // ----- Anti-dew heater -----
    // INDI has no standard property for it; each driver family names its own:
    //   ToupTek / Altair / Omegon / Mallincam ... (indi_toupbase): the switch
    //     TC_HEAT_CONTROL, INDI_DISABLED = off, then INDI_ENABLED (one level)
    //     or HEAT1..HEATn;
    //   ZWO (indi_asi_ccd): CCD_CONTROLS.AntiDewHeater, 0/1;
    //   Player One (indi_playerone_ccd): CCD_CONTROLS.LensHeaterPowerPerc, 0..100.
    internal const string ToupHeatProperty = "TC_HEAT_CONTROL";
    internal const string AsiAntiDewElement = "AntiDewHeater";
    internal const string PoaHeaterElement = "LensHeaterPowerPerc";

    // The last level seen above zero, so switching on puts it back.
    private int _antiDewLast;

    public CameraAntiDew? AntiDew {
        get {
            var dew = ReadAntiDew(_client.GetProperty(DeviceName, ToupHeatProperty) as IndiSwitchProperty,
                                  _client.GetProperty(DeviceName, "CCD_CONTROLS") as IndiNumberProperty);
            if (dew is { Level: > 0 }) _antiDewLast = dew.Level;
            return dew;
        }
    }

    public async Task<bool> SetAntiDewAsync(bool on, CancellationToken ct = default) {
        var heat = _client.GetProperty(DeviceName, ToupHeatProperty) as IndiSwitchProperty;
        var controls = _client.GetProperty(DeviceName, "CCD_CONTROLS") as IndiNumberProperty;
        var write = AntiDewWrite(heat, controls, on, _antiDewLast);
        if (write == null) return false;
        if (write.Value.Switches != null)
            await _client.SetSwitchAsync(DeviceName, ToupHeatProperty, write.Value.Switches, ct);
        else
            await _client.SetNumberAsync(DeviceName, "CCD_CONTROLS", write.Value.Numbers!, ct);
        return true;
    }

    /// <summary>Level of a TC_HEAT_CONTROL element: INDI_DISABLED 0,
    /// INDI_ENABLED 1, HEATn n; -1 for anything else.</summary>
    internal static int ToupHeatLevel(string element) =>
        element == "INDI_DISABLED" ? 0
        : element == "INDI_ENABLED" ? 1
        : element.StartsWith("HEAT", StringComparison.Ordinal) && int.TryParse(element.AsSpan(4), out var n) ? n
        : -1;

    /// <summary>The heater as the driver publishes it, or null when it does
    /// not publish one.</summary>
    internal static CameraAntiDew? ReadAntiDew(IndiSwitchProperty? heat, IndiNumberProperty? controls) {
        if (heat != null && heat.Values.ContainsKey("INDI_DISABLED") && heat.Values.Count >= 2) {
            int max = heat.Values.Keys.Select(ToupHeatLevel).DefaultIfEmpty(0).Max();
            var onKey = heat.Values.FirstOrDefault(kv => kv.Value).Key;
            int level = onKey == null ? 0 : Math.Max(0, ToupHeatLevel(onKey));
            return new CameraAntiDew(level > 0, level, Math.Max(1, max));
        }
        if (controls != null) {
            foreach (var name in new[] { AsiAntiDewElement, PoaHeaterElement }) {
                if (!controls.Values.TryGetValue(name, out var el)) continue;
                int max = Math.Max(1, (int)Math.Round(el.Max));
                int level = (int)Math.Round(el.Value);
                return new CameraAntiDew(level > 0, level, max);
            }
        }
        return null;
    }

    /// <summary>What to send to switch the heater on or off: the full switch
    /// set for TC_HEAT_CONTROL, or the one CCD_CONTROLS element (the drivers
    /// apply only the elements that changed). On goes back to the last level
    /// above zero; failing that, the top level of a stepped heater, or half
    /// power for a percentage. Null when the driver has no heater.</summary>
    internal static (Dictionary<string, bool>? Switches, Dictionary<string, double>? Numbers)? AntiDewWrite(
            IndiSwitchProperty? heat, IndiNumberProperty? controls, bool on, int lastLevel) {
        var state = ReadAntiDew(heat, controls);
        if (state == null) return null;
        if (heat != null && heat.Values.ContainsKey("INDI_DISABLED") && heat.Values.Count >= 2) {
            int level = !on ? 0 : lastLevel > 0 && lastLevel <= state.MaxLevel ? lastLevel : state.MaxLevel;
            string target = level == 0 ? "INDI_DISABLED"
                : heat.Values.ContainsKey("INDI_ENABLED") ? "INDI_ENABLED" : "HEAT" + level;
            if (!heat.Values.ContainsKey(target)) target = heat.Values.Keys.OrderBy(ToupHeatLevel).Last();
            return (heat.Values.Keys.ToDictionary(k => k, k => k == target), null);
        }
        string name = controls!.Values.ContainsKey(AsiAntiDewElement) ? AsiAntiDewElement : PoaHeaterElement;
        double value = !on ? 0
            : name == AsiAntiDewElement ? 1
            : lastLevel > 0 && lastLevel <= state.MaxLevel ? lastLevel
            : Math.Max(1, state.MaxLevel / 2);
        return (null, new Dictionary<string, double> { [name] = value });
    }
    public double CoolerPower => PickCoolerPower(
        _client.GetProperty(DeviceName, "CCD_COOLER_POWER") as IndiNumberProperty);
    public int MaxX => (int)_client.GetNumber(DeviceName, "CCD_INFO", "CCD_MAX_X");
    public int MaxY => (int)_client.GetNumber(DeviceName, "CCD_INFO", "CCD_MAX_Y");
    public double PixelSizeX => _client.GetNumber(DeviceName, "CCD_INFO", "CCD_PIXEL_SIZE_X");
    public double PixelSizeY => _client.GetNumber(DeviceName, "CCD_INFO", "CCD_PIXEL_SIZE_Y");
    public int BitDepth => (int)_client.GetNumber(DeviceName, "CCD_INFO", "CCD_BITSPERPIXEL");

    /// <summary>
    /// Cooler power, as a percentage.
    ///
    /// <para>The element name is not standardised. INDI's CCD base class does
    /// not define this vector at all, so each driver rolls its own:
    /// indi_asi_ccd and indi_qhy_ccd publish <c>CCD_COOLER_VALUE</c>, while
    /// indi_toupbase, which drives ToupTek and the Altair / Omegon /
    /// RisingCam / Bresser cameras built on the same SDK, publishes
    /// <c>COOLER_POWER</c>. Asking for one fixed name returned zero on all the
    /// others, and zero is a plausible reading rather than an obvious failure:
    /// reported on an ATR533C whose temperature graph drew a flat line at 0
    /// while the INDI control panel showed 41 percent.</para>
    ///
    /// <para>Every driver that publishes the vector gives it exactly one
    /// element, so the single element is the answer whatever it is called. The
    /// known names are tried first only so that a driver which someday
    /// publishes more than one still yields the power rather than whichever
    /// element happens to be first.</para>
    /// </summary>
    internal static double PickCoolerPower(IndiNumberProperty? prop) {
        if (prop == null || prop.Values.Count == 0) return 0;
        foreach (var known in CoolerPowerElements)
            if (prop.Values.TryGetValue(known, out var hit)) return hit.Value;
        foreach (var only in prop.Values.Values) return only.Value;
        return 0;
    }

    private static readonly string[] CoolerPowerElements = {
        "CCD_COOLER_VALUE",  // indi_asi_ccd, indi_qhy_ccd, most of the field
        "COOLER_POWER",      // indi_toupbase: ToupTek, Altair, Omegon, RisingCam
    };

    /// <summary>Smallest exposure the driver advertises for
    /// <c>CCD_EXPOSURE_VALUE</c> (the number element's <c>min</c>).
    /// Used to satisfy BIAS / zero-second requests: most INDI drivers
    /// will not start a readout at exactly 0 s, so we clamp up to this
    /// instead. Returns 0 when the driver doesn't advertise a positive
    /// minimum (the caller falls back to a tiny default).</summary>
    public double MinExposure {
        get {
            var prop = _client.GetProperty(DeviceName, "CCD_EXPOSURE") as IndiNumberProperty;
            if (prop != null
                && prop.Values.TryGetValue("CCD_EXPOSURE_VALUE", out var el)
                && el.Min > 0) {
                return el.Min;
            }
            return 0;
        }
    }

    /// <summary>Exposure bounds the driver advertises on the
    /// <c>CCD_EXPOSURE_VALUE</c> number element. INDI publishes these in
    /// SECONDS already, so no conversion. Read live (the property tree is the
    /// cache) and null when the driver doesn't advertise a usable range.</summary>
    public double? MinExposureSeconds => ExposureBounds()?.Min;
    public double? MaxExposureSeconds => ExposureBounds()?.Max;

    private (double Min, double Max)? ExposureBounds() {
        if (!IsConnected) return null;
        var prop = _client.GetProperty(DeviceName, "CCD_EXPOSURE") as IndiNumberProperty;
        if (prop != null
            && prop.Values.TryGetValue("CCD_EXPOSURE_VALUE", out var el)
            && el.Min >= 0 && el.Max > el.Min) {
            return (el.Min, el.Max);
        }
        return null;
    }

    /// <summary>Read the Bayer mosaic pattern from the INDI
    /// <c>CCD_CFA</c> text property (<c>CFA_TYPE</c> element).
    /// Most OSC drivers (indi_asi_ccd, indi_svbony_ccd, indi_qhy_ccd,
    /// etc.) advertise this when the camera is connected. The FITS
    /// BLOBs they emit typically do NOT include a BAYERPAT keyword,
    /// so this is the only reliable source for the Bayer pattern on
    /// the INDI side. Returns <see cref="BayerPatternEnum.None"/>
    /// for mono cameras or drivers that don't publish CCD_CFA.</summary>
    public BayerPatternEnum BayerPattern {
        get {
            var cfaProp = _client.GetProperty(DeviceName, "CCD_CFA") as IndiTextProperty;
            BayerPatternEnum live = BayerPatternEnum.None;
            if (cfaProp != null
                    && cfaProp.Values.TryGetValue("CFA_TYPE", out var cfaType)) {
                live = (cfaType?.Trim().ToUpperInvariant()) switch {
                    "RGGB" => BayerPatternEnum.RGGB,
                    "BGGR" => BayerPatternEnum.BGGR,
                    "GBRG" => BayerPatternEnum.GBRG,
                    "GRBG" => BayerPatternEnum.GRBG,
                    _ => BayerPatternEnum.None
                };
            }
            // Cache the last good read and reuse it when the property is
            // transiently missing, so a single CCD_CFA gap can't drop the
            // pattern for a frame. The layout is fixed per session, so a
            // stale value here is always the correct value.
            if (live != BayerPatternEnum.None) {
                _lastCfa = live;
                return live;
            }
            return _lastCfa;
        }
    }

    /// <summary>Mono or CFA, for callers that must choose a pipeline before
    /// any frame arrives (see ICamera.IsColorSensor).
    ///
    /// INDI has no explicit mono flag, so this reads the PRESENCE of the
    /// CCD_CFA property rather than its value: a driver defines the property
    /// only for a CFA sensor, whereas the ELEMENT can momentarily go blank
    /// (which is what the _lastCfa cache above exists for). Absence is only
    /// meaningful once the device is connected, because the property snapshot
    /// arrives asynchronously after connect; a driver that publishes CCD_CFA
    /// unusually late would look mono, and the per-rig BayerPatternOverride
    /// stays the escape hatch for that.</summary>
    public bool? IsColorSensor {
        get {
            if (!IsConnected) return null;
            if (_lastCfa != BayerPatternEnum.None) return true;
            return _client.GetProperty(DeviceName, "CCD_CFA") != null;
        }
    }

    // INDI cameras don't surface gain in a standardised property: the element
    // name, its casing and even the property it sits in vary by driver (see
    // ResolveControl). Best-effort read, 0 when nothing matches.
    public int Gain => (int)Math.Round(GainElement()?.Value ?? 0);

    // ISO is not part of the INDI CCD spec; dedicated astronomy cameras report
    // analogue gain instead and never publish CCD_ISO, so IsoOptions stays
    // empty and the UI hides the ISO dropdown. DSLRs via indi_gphoto DO publish
    // a CCD_ISO switch vector whose element labels carry the ISO value
    // ("Auto","100","200",...). We surface those as the ISO list.
    public IReadOnlyList<int> IsoOptions {
        get {
            var sw = _client.GetProperty(DeviceName, "CCD_ISO") as IndiSwitchProperty;
            if (sw == null) return Array.Empty<int>();
            var set = new SortedSet<int>();
            foreach (var name in sw.Values.Keys) {
                var lbl = sw.Labels.TryGetValue(name, out var l) ? l : name;
                if (TryParseIso(lbl, out var iso) || TryParseIso(name, out iso))
                    set.Add(iso);
            }
            return set.Count > 0 ? set.ToArray() : Array.Empty<int>();
        }
    }

    public int SelectedIso {
        get {
            var sw = _client.GetProperty(DeviceName, "CCD_ISO") as IndiSwitchProperty;
            if (sw == null) return 0;
            foreach (var (name, on) in sw.Values) {
                if (!on) continue;
                var lbl = sw.Labels.TryGetValue(name, out var l) ? l : name;
                if (TryParseIso(lbl, out var iso) || TryParseIso(name, out iso))
                    return iso;
            }
            return 0;
        }
    }

    /// <summary>Parse an ISO value from a CCD_ISO element label/name. Strips
    /// any non-digits ("ISO 800" -> 800) and rejects 0 / non-numeric entries
    /// like "Auto" so they never appear as a selectable speed.</summary>
    private static bool TryParseIso(string? s, out int iso) {
        iso = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var digits = new string(s.Where(char.IsDigit).ToArray());
        return digits.Length > 0 && int.TryParse(digits, out iso) && iso > 0;
    }

    /// <summary>Per-instance capabilities, SupportsVideoStream gets
    /// recomputed lazily from whether the driver advertises
    /// <c>CCD_VIDEO_STREAM</c> (most ZWO/QHY/gphoto drivers do).
    /// SupportsWhiteBalance flips on when CCD_CONTROLS exposes
    /// <c>WB_R</c> + <c>WB_B</c> elements (typical for ZWO/QHY OSC
    /// cameras, absent on mono).</summary>
    public CameraCapabilities Capabilities {
        get {
            var supportsStream = _client.GetProperty(DeviceName, "CCD_VIDEO_STREAM") != null;
            var ctrl = _client.GetProperty(DeviceName, "CCD_CONTROLS") as IndiNumberProperty;
            var supportsWb = ctrl?.Values.ContainsKey("WB_R") == true
                          && ctrl.Values.ContainsKey("WB_B");
            // DSLRs (indi_gphoto) publish CCD_ISO; astronomy cameras don't.
            var supportsIso = _client.GetProperty(DeviceName, "CCD_ISO") is IndiSwitchProperty;
            // Cooling is only real when the driver actually exposes CCD_COOLER.
            // DSLRs (gphoto) and uncooled astro cams (e.g. ASI715MC) don't, so
            // the UI must not show temperature/cooler controls for them. This
            // keys off the driver capability, not the main/aux slot.
            var supportsCooler = _client.GetProperty(DeviceName, "CCD_COOLER") is IndiSwitchProperty;
            return CameraCapabilities.Astro with {
                SupportsCooler = supportsCooler,
                SupportsVideoStream = supportsStream,
                SupportsWhiteBalance = supportsWb,
                SupportsIso = supportsIso,
                SupportedBins = SupportedBinsFromDriver()
            };
        }
    }

    /// <summary>The bins CCD_BINNING says this driver takes, or EMPTY when it
    /// declares no range.
    ///
    /// <para>INDI has no "list of supported bins": a driver publishes HOR_BIN
    /// as a number with min/max/step and the client is expected to respect it.
    /// Plenty of drivers fill that in properly. indi_asi_ccd on an ASI585
    /// publishes <c>min=0 max=0 step=0</c>, i.e. nothing to validate against
    /// (measured on the field board, 2026-08-12), which is why a bin of 3 could
    /// be written, echoed back as accepted, and still produce full-sensor
    /// frames with nobody the wiser.</para>
    ///
    /// <para>An empty list is reported as "unknown" rather than guessed at.
    /// Inventing 1..4 here would recreate the original bug with extra
    /// confidence behind it.</para></summary>
    private IReadOnlyList<int> SupportedBinsFromDriver() {
        if (_client.GetProperty(DeviceName, "CCD_BINNING") is not IndiNumberProperty p
            || !p.Values.TryGetValue("HOR_BIN", out var hor))
            return Array.Empty<int>();

        int max = (int)hor.Max;
        int step = (int)hor.Step;
        if (max <= 1) return Array.Empty<int>();     // 0 = undeclared, 1 = no binning to offer

        int min = Math.Max(1, (int)hor.Min);
        if (step <= 0) step = 1;
        var bins = new List<int>();
        for (int b = min; b <= max && bins.Count < 16; b += step) bins.Add(b);
        return bins;
    }

    /// <summary>Live WB_R reading; 50 (driver-typical neutral) when not exposed.</summary>
    public double WhiteBalanceR {
        get {
            var v = _client.GetNumber(DeviceName, "CCD_CONTROLS", "WB_R");
            return v > 0 ? v : 50;
        }
    }
    public double WhiteBalanceB {
        get {
            var v = _client.GetNumber(DeviceName, "CCD_CONTROLS", "WB_B");
            return v > 0 ? v : 50;
        }
    }

    /// <summary>WB range taken from the WB_R element the driver advertises
    /// (R + B share the same range on every OSC driver we've seen).
    /// Falls back to the 0..100 ICamera default if the element or its
    /// min/max aren't published yet.</summary>
    public double WhiteBalanceMin => WbElement()?.Min ?? 0;
    public double WhiteBalanceMax {
        get {
            var el = WbElement();
            return el != null && el.Max > el.Min ? el.Max : 100;
        }
    }

    private IndiNumberElement? WbElement() {
        var ctrl = _client.GetProperty(DeviceName, "CCD_CONTROLS") as IndiNumberProperty;
        if (ctrl != null && ctrl.Values.TryGetValue("WB_R", out var el)) return el;
        return null;
    }

    /// <summary>Gain range from the CCD_CONTROLS gain element (the key
    /// varies by driver: Gain / gain / GAIN). 0/0 when the driver doesn't
    /// publish CCD_CONTROLS or a gain element (e.g. the CCD Simulator).</summary>
    public int GainMin => GainElement() is { } el ? (int)el.Min : 0;
    public int GainMax {
        get { var el = GainElement(); return el != null && el.Max > el.Min ? (int)el.Max : 0; }
    }

    private IndiNumberElement? GainElement() => ResolveControl("Gain", "CCD_GAIN")?.Element;

    /// <summary>
    /// Find a named control on this camera, whichever way its driver spells it.
    ///
    /// There is no standard here. indi_asi_ccd puts Gain and Offset in
    /// <c>CCD_CONTROLS</c> under those exact names; other drivers prefix the
    /// element (<c>TC_OFFSET</c>) and keep the plain word in the LABEL, which
    /// is what their control panel shows and therefore what the operator calls
    /// it; others again give the control a property of its own
    /// (<c>CCD_OFFSET</c>, <c>CCD_GAIN</c>). Matching only on the element name
    /// inside CCD_CONTROLS made a miss indistinguishable from "this camera has
    /// no offset": the write was skipped in silence and
    /// <see cref="DriverOffset"/> read null, so a frame taken with the rig
    /// offset at 0 carried no OFFSET card at all even though the driver was
    /// running at one (issue #26, ToupTek ATR2600C).
    ///
    /// Name first, so every driver that works today keeps its exact
    /// behaviour; then the label; then a suffixed name.
    /// </summary>
    private (string Property, string Key, IndiNumberElement Element)? ResolveControl(
            string canonical, string ownProperty) {
        var ctrl = _client.GetProperty(DeviceName, "CCD_CONTROLS") as IndiNumberProperty;
        if (FindControlElement(ctrl, canonical) is { } inControls)
            return ("CCD_CONTROLS", inControls.Key, inControls.Element);

        var own = _client.GetProperty(DeviceName, ownProperty) as IndiNumberProperty;
        if (FindControlElement(own, canonical) is { } inOwn)
            return (ownProperty, inOwn.Key, inOwn.Element);
        // A dedicated property with exactly one element can only be the
        // control it is named after, whatever that element is called.
        if (own is { Values.Count: 1 }) {
            var only = own.Values.First();
            return (ownProperty, only.Key, only.Value);
        }
        return null;
    }

    /// <summary>The element-matching rule, pure so the driver spellings can be
    /// pinned in tests: exact name in the casings drivers use, then an exact
    /// label, then a <c>PREFIX_NAME</c> element.</summary>
    internal static (string Key, IndiNumberElement Element)? FindControlElement(
            IndiNumberProperty? prop, string canonical) {
        if (prop == null || prop.Values.Count == 0) return null;
        foreach (var k in new[] { canonical, canonical.ToLowerInvariant(), canonical.ToUpperInvariant() })
            if (prop.Values.TryGetValue(k, out var el)) return (k, el);
        foreach (var kv in prop.Values)
            if (string.Equals(kv.Value.Label?.Trim(), canonical, StringComparison.OrdinalIgnoreCase))
                return (kv.Key, kv.Value);
        foreach (var kv in prop.Values)
            if (kv.Key.EndsWith("_" + canonical, StringComparison.OrdinalIgnoreCase))
                return (kv.Key, kv.Value);
        return null;
    }

    /// <summary>Write gain into CCD_CONTROLS only if the driver actually
    /// advertises that property + a matching element. Some drivers
    /// (notably indi_simulator_ccd) never publish CCD_CONTROLS at all,
    /// and sending it triggers a "Property CCD_CONTROLS is not defined"
    /// dispatch error in indiserver's log. Also handles driver-specific
    /// casing, Gain (most), gain (a few), GAIN (rare).</summary>
    private async Task TrySetGainAsync(int gain, CancellationToken ct, bool force = false) {
        // Driver doesn't advertise a gain control anywhere (e.g. the CCD
        // Simulator, which publishes no CCD_CONTROLS at all; writing it
        // there logs "Property CCD_CONTROLS is not defined" in indiserver).
        if (ResolveControl("Gain", "CCD_GAIN") is not { } ctl) return;
        var wanted = new Dictionary<string, double> { [ctl.Key] = gain };
        // AlreadyAt compares against the vector we are about to write, which
        // is the one the element came from.
        var vec = _client.GetProperty(DeviceName, ctl.Property) as IndiNumberProperty;
        if (!force && AlreadyAt(vec, wanted)) return;   // don't re-send (see CaptureAsync churn note)
        try {
            await _client.SetNumberAsync(DeviceName, ctl.Property, wanted, ct);
        } catch { /* driver rejected the value (out of range?), non-fatal */ }
    }

    /// <summary>Write the offset wherever this driver keeps it (see
    /// <see cref="ResolveControl"/>). Offset is the sensor bias pedestal —
    /// leaving it at 0 pins the background near black and clips the left of
    /// the histogram; most OSC/CMOS rigs want a small positive offset (per-rig
    /// DefaultOffset).</summary>
    private async Task TrySetOffsetAsync(int offset, CancellationToken ct, bool force = false) {
        if (ResolveControl("Offset", "CCD_OFFSET") is not { } ctl) return;
        _offset = offset;          // record for the FITS metadata stamp
        var wanted = new Dictionary<string, double> { [ctl.Key] = offset };
        var vec = _client.GetProperty(DeviceName, ctl.Property) as IndiNumberProperty;
        if (!force && AlreadyAt(vec, wanted)) return;   // already at this offset
        try {
            await _client.SetNumberAsync(DeviceName, ctl.Property, wanted, ct);
        } catch { /* out of range / rejected — non-fatal */ }
    }

    /// <summary>The offset the driver reports right now, or null when this
    /// camera advertises no offset control at all. This is what the sensor is
    /// actually running at, as opposed to what a caller asked for, and it is
    /// what the FITS OFFSET card carries when the rig leaves the offset to the
    /// driver (issue #26).</summary>
    public int? DriverOffset {
        get {
            var el = ResolveControl("Offset", "CCD_OFFSET")?.Element;
            return el == null ? null : (int)Math.Round(el.Value);
        }
    }

    /// <summary>Tell the driver what kind of frame this is via CCD_FRAME_TYPE
    /// (FRAME_LIGHT / FRAME_BIAS / FRAME_DARK / FRAME_FLAT) so the BLOB the
    /// driver returns is tagged correctly (some drivers stamp the FITS FRAME
    /// keyword from it, and a few engage shutter/closed-loop behaviour). The
    /// AUTORUN/sequencer already routes folders + the IMAGETYP header from the
    /// requested type; this also reflects it on the device. Best-effort: many
    /// drivers don't publish CCD_FRAME_TYPE (or use it), so a miss is a no-op.</summary>
    private async Task TrySetFrameTypeAsync(string? imageType, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(imageType)) return;
        var member = imageType.Trim().ToUpperInvariant() switch {
            "BIAS" => "FRAME_BIAS",
            "DARK" => "FRAME_DARK",
            "DARKFLAT" => "FRAME_DARK",   // no standard FRAME_DARKFLAT; closest is dark
            "FLAT" => "FRAME_FLAT",
            "LIGHT" => "FRAME_LIGHT",
            _ => "FRAME_LIGHT"
        };
        if (_client.GetProperty(DeviceName, "CCD_FRAME_TYPE") is not IndiSwitchProperty sw
            || !sw.Values.ContainsKey(member)) return;   // driver doesn't expose it / no such member
        // One-of switch: set the chosen member true, the rest false.
        var payload = sw.Values.Keys.ToDictionary(k => k, k => k == member);
        // Already on this frame type? Don't re-send. A one-of switch is satisfied
        // when the chosen member is the one that's On (see CaptureAsync churn note).
        if (sw.Values.TryGetValue(member, out var isOn) && isOn) return;
        try {
            await _client.SetSwitchAsync(DeviceName, "CCD_FRAME_TYPE", payload, ct);
        } catch { /* driver rejected — non-fatal */ }
    }

    // ── Capture bit-depth (RAW16) enforcement ──────────────────────────
    // The SVBONY SV405CC (and ASI) INDI drivers expose a switch to pick the
    // frame format. If it gets left on RAW8 — e.g. after a fast video-stream
    // session, or a stale driver default — a 60 s light comes back as 8-bit
    // data stuffed into a 16-bit FITS (pixel max stuck at 255), so the frame
    // looks almost black no matter the stretch. Real capture apps select the
    // 16-bit RAW format for stills; do the same before every capture so a
    // light (or guide frame) is never silently 8-bit. Resolved once, then a
    // cheap "already 16-bit?" check on each capture.
    private string? _formatProp;     // "CCD_CAPTURE_FORMAT" / "CCD_VIDEO_FORMAT", or null
    private string? _raw16Element;   // switch element name of the 16-bit RAW format
    private bool _raw16Forced;       // have we written RAW16 at least once this session?

    /// <summary>True when this is a DSLR driven by indi_gphoto. CCD_CAPTURE_TARGET
    /// (RAM / SD Card) is a gphoto-only property, so its presence is a reliable
    /// tell. gphoto's bundled FITS converter wedges on newer bodies (Canon SL2
    /// etc.) — capture fires but no BLOB is ever delivered — so for these we
    /// request the camera-native RAW and decode the embedded JPEG ourselves.</summary>
    private bool IsGphotoNative => _client.GetProperty(DeviceName, "CCD_CAPTURE_TARGET") != null;

    /// <summary>Pick the element that means "16-bit raw" out of a driver's
    /// capture-format switch, or null when the driver has no such thing.
    ///
    /// Element names are driver-defined: "SVB_IMG_RAW16", "ASI_IMG_RAW16",
    /// "RAW 16-bit", "TOUPCAM_RAW16". What they have in common is RAW and 16.
    ///
    /// They must NOT be matched by a bare "16" anywhere in the name, which is
    /// how a Canon R8 spent a night shooting JPEG: on a gphoto DSLR the same
    /// property name, CCD_CAPTURE_FORMAT, holds the camera's IMAGE QUALITY list
    /// with elements FORMAT_1 to FORMAT_18. The old rule matched FORMAT_16 and
    /// wrote it, so before every exposure Polaris set the camera to whatever
    /// its sixteenth image format happened to be. The driver's saved config on
    /// the rig still had FORMAT_16 selected. The caller skips DSLRs outright
    /// now; this also refuses an opaque FORMAT_n on its own.</summary>
    internal static string? PickRaw16Element(IEnumerable<string> elementNames) {
        string? loose = null;     // says 16, does not say raw ("MONO16")
        string? bareRaw = null;   // says raw, claims no bit depth ("INDI_RAW")
        foreach (var k in elementNames) {
            var u = k.ToUpperInvariant();
            if (u.Contains("RGB")) continue;
            // An enumerated placeholder carries no meaning in its name; the
            // number is an index, not a bit depth.
            if (System.Text.RegularExpressions.Regex.IsMatch(u, @"^FORMAT[_ ]?\d+$")) continue;
            if (!u.Contains("16")) {
                // INDI's own CCD_CAPTURE_FORMAT names carry no bit depth at
                // all: indi_toupbase publishes INDI_RAW and INDI_RGB, and the
                // depth lives in CCD_INFO.CCD_BITSPERPIXEL instead. Requiring
                // a "16" in the name meant no raw element was ever found on a
                // ToupTek, nothing was written, and the camera stayed on
                // whatever the driver or its saved config had chosen. On a
                // colour AE676C that was RGB: three planes, 75 MB a frame,
                // debayered by the driver and impossible to calibrate.
                //
                // A digit in the name is a claim about depth, so RAW8 is still
                // refused; only a name that claims nothing qualifies here.
                if (u.Contains("RAW")
                        && !System.Text.RegularExpressions.Regex.IsMatch(u, @"\d"))
                    bareRaw ??= k;
                continue;
            }
            // Unambiguous: the name says raw, or says bits.
            if (u.Contains("RAW") || u.Contains("16BIT") || u.Contains("16-BIT")
                    || u.Contains("16 BIT")) {
                return k;
            }
            loose ??= k;   // e.g. "MONO16"; still better than nothing
        }
        return loose ?? bareRaw;
    }

    private async Task EnsureRaw16FormatAsync(CancellationToken ct) {
        // A DSLR has no raw8/raw16 switch. On indi_gphoto this very property
        // is the camera's image-quality list (Large Fine JPEG, RAW, cRAW + ...),
        // and writing it changes what the camera records. Never touch it: the
        // operator chooses that on the body or in the INDI panel.
        if (IsGphotoNative) return;

        // Resolve the format property + 16-bit element. Re-probe each capture
        // until found (the property may not be enumerated yet right after
        // connect); two dictionary lookups, negligible. INDI standardised
        // CCD_CAPTURE_FORMAT (1.9+); older drivers use CCD_VIDEO_FORMAT.
        if (_raw16Element == null) {
            foreach (var propName in new[] { "CCD_CAPTURE_FORMAT", "CCD_VIDEO_FORMAT" }) {
                if (_client.GetProperty(DeviceName, propName) is IndiSwitchProperty sw && sw.Values.Count > 0) {
                    var el = PickRaw16Element(sw.Values.Keys);
                    if (el != null) { _formatProp = propName; _raw16Element = el; break; }
                }
            }
        }
        if (_formatProp == null || _raw16Element == null) return;   // 8-bit-only / no such property
        if (_client.GetProperty(DeviceName, _formatProp) is not IndiSwitchProperty cur) return;
        // Already on 16-bit? Normally skip — switching re-inits some drivers
        // and can reset gain/offset, so only write when needed. BUT the SVBONY
        // SV405CC driver REPORTS SVB_IMG_RAW16 as the selected element while
        // still delivering RAW8 frames until the switch is actually written —
        // a state/output desync. So on the first call of each session
        // (_raw16Forced == false) we write it even when it reads as already
        // on, which forces the driver to truly apply 16-bit. Subsequent
        // captures keep the cheap skip-if-on behaviour.
        bool alreadyOn = cur.Values.TryGetValue(_raw16Element, out var on) && on;
        if (alreadyOn && _raw16Forced) return;
        var payload = new Dictionary<string, bool>();
        foreach (var k in cur.Values.Keys) payload[k] = (k == _raw16Element);
        try {
            await _client.SetSwitchAsync(DeviceName, _formatProp, payload, ct);
            _raw16Forced = true;
        } catch { /* driver rejected; non-fatal — manual INDI panel still works */ }
    }

    // Force the transfer/encode format (CCD_TRANSFER_FORMAT, "Encode" in the
    // INDI panel, elements FORMAT_FITS / FORMAT_NATIVE / FORMAT_XISF).
    // Astro cameras → FITS (our pipeline decodes it directly). gphoto DSLRs →
    // NATIVE, because the driver's FITS converter is unreliable on newer bodies;
    // OnBlobReceived then decodes the embedded JPEG from the native RAW. Cheap
    // re-probe + "already correct?" guard, same pattern as the RAW16 selector.
    private async Task EnsureFitsTransferAsync(CancellationToken ct) {
        if (_client.GetProperty(DeviceName, "CCD_TRANSFER_FORMAT") is not IndiSwitchProperty cur
                || cur.Values.Count == 0)
            return;   // no transfer-format property on this driver
        var want = IsGphotoNative ? "NATIVE" : "FITS";
        string? target = null;
        foreach (var k in cur.Values.Keys) {
            if (k.ToUpperInvariant().Contains(want)) { target = k; break; }
        }
        if (target == null) return;   // requested format not offered by this driver
        if (cur.Values.TryGetValue(target, out var on) && on) return;   // already set
        var payload = new Dictionary<string, bool>();
        foreach (var k in cur.Values.Keys) payload[k] = (k == target);
        try {
            await _client.SetSwitchAsync(DeviceName, "CCD_TRANSFER_FORMAT", payload, ct);
        } catch { /* driver rejected; non-fatal */ }
    }

    /// <summary>indi_gphoto (DSLR) capture-target + upload-mode safety. When the
    /// camera is set to save to the SD card (CCD_CAPTURE_TARGET = SD_CARD), the
    /// exposure fires but the frame lands on the card and NO BLOB is delivered to
    /// us — PREVIEW stays blank and the capture eventually times out. Force the
    /// capture target to internal RAM and the upload mode to client so the frame
    /// streams back to Polaris. Best-effort + idempotent: dedicated astro cameras
    /// don't expose these properties and just no-op, and we only write when the
    /// value isn't already correct (so we don't re-poke the driver every frame).</summary>
    private async Task EnsureClientUploadAsync(CancellationToken ct) {
        // NOTE: we deliberately do NOT force CCD_CAPTURE_TARGET. Forcing RAM
        // (internal memory) was meant to stop frames landing on the SD card with
        // no BLOB, but on several Canon bodies the internal-RAM capture path does
        // not actually trigger the shutter via gphoto, while the SD-card path
        // does (it's what `gphoto2 --capture-image-and-download` uses). With
        // CCD_FORCE_BLOB + upload→client the frame is delivered to us regardless
        // of target, so leave the target to the driver/user (the RIGS INDI panel
        // can pick RAM vs SD Card). We only assert the upload mode below.
        // Upload mode → client (UPLOAD_MODE, elements UPLOAD_CLIENT/_LOCAL/_BOTH).
        if (_client.GetProperty(DeviceName, "UPLOAD_MODE") is IndiSwitchProperty up
                && up.Values.Count > 0) {
            string? client = null;
            foreach (var k in up.Values.Keys)
                if (k.ToUpperInvariant().Contains("CLIENT")) { client = k; break; }
            if (client != null && !(up.Values.TryGetValue(client, out var onCli) && onCli)) {
                var payload = new Dictionary<string, bool>();
                foreach (var k in up.Values.Keys) payload[k] = (k == client);
                try { await _client.SetSwitchAsync(DeviceName, "UPLOAD_MODE", payload, ct); }
                catch { /* driver rejected; non-fatal */ }
            }
        }
    }

    /// <summary>Writes WB_R and WB_B into CCD_CONTROLS. Silent skip if
    /// the driver doesn't have one of the keys.</summary>
    public async Task SetWhiteBalanceAsync(double red, double blue, CancellationToken ct = default) {
        var ctrl = _client.GetProperty(DeviceName, "CCD_CONTROLS") as IndiNumberProperty;
        if (ctrl == null) return;
        var values = new Dictionary<string, double>();
        if (ctrl.Values.ContainsKey("WB_R")) values["WB_R"] = red;
        if (ctrl.Values.ContainsKey("WB_B")) values["WB_B"] = blue;
        if (values.Count == 0) return;
        await _client.SetNumberAsync(DeviceName, "CCD_CONTROLS", values, ct);
    }

    public bool IsStreaming => _isStreaming;

    public IDisposable SubscribeVideoFrames(Action<IImageData> handler) {
        var id = System.Threading.Interlocked.Increment(ref _nextSubscriberId);
        _streamSubscribers[id] = handler;
        return new StreamSubscription(this, id);
    }

    private sealed class StreamSubscription : IDisposable {
        private readonly IndiCamera _cam;
        private readonly int _id;
        public StreamSubscription(IndiCamera cam, int id) { _cam = cam; _id = id; }
        public void Dispose() => _cam._streamSubscribers.TryRemove(_id, out _);
    }

    /// <summary>Toggle the driver's <c>CCD_VIDEO_STREAM</c> switch ON.
    /// Frame cadence is whatever the driver chooses (often configurable
    /// via <c>STREAMING_EXPOSURE</c> + <c>FPS</c> properties on the device).</summary>
    public async Task StartVideoStreamAsync(VideoStreamOptions? opts = null, CancellationToken ct = default) {
        if (!Capabilities.SupportsVideoStream)
            throw new NotSupportedException(
                $"INDI device {DeviceName} does not expose CCD_VIDEO_STREAM. Use loop mode instead.");

        // Same as a still capture: force FITS encode + RAW16 before the
        // stream starts so video frames aren't silently 8-bit (the SVBONY
        // SV405CC otherwise streams RAW8 unless RAW16 is actively written).
        await EnsureFitsTransferAsync(ct);
        await EnsureRaw16FormatAsync(ct);

        // Honour optional per-stream overrides where the driver exposes
        // the matching properties. Silently skip when absent, different
        // drivers expose different subset of streaming knobs.
        if (opts?.ExposureSeconds is double exp && exp > 0) {
            try {
                await _client.SetNumberAsync(DeviceName, "STREAMING_EXPOSURE",
                    new Dictionary<string, double> { ["STREAMING_EXPOSURE_VALUE"] = exp }, ct);
            } catch { /* property may not exist on this driver */ }
        }
        if (opts?.Gain is int g) {
            await TrySetGainAsync(g, ct);
        }

        // A stop that arrived during the setup above wins: raising the flag
        // now would leave it up with nothing streaming.
        ct.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _emptyStreamFrameCount, 0);
        _streamWanted = true;
        _isStreaming = true;
        try {
            await _client.SetSwitchAsync(DeviceName, "CCD_VIDEO_STREAM",
                new Dictionary<string, bool> { ["STREAM_ON"] = true, ["STREAM_OFF"] = false }, ct);
        } catch {
            _streamWanted = false;
            _isStreaming = false;
            throw;
        }
    }

    /// <summary>STREAMSTALL: retune a running INDI stream in place. Exposure
    /// goes through <c>STREAMING_EXPOSURE</c> and gain through
    /// <c>CCD_CONTROLS</c>, both of which INDI drivers accept while
    /// CCD_VIDEO_STREAM is on, so the stream is not toggled off and on (the
    /// toggle is what indi_asi_ccd choked on when gain was changed live).
    /// A binning change still needs a restart, so that returns false.</summary>
    public async Task<bool> UpdateVideoStreamAsync(VideoStreamOptions opts, CancellationToken ct = default) {
        if (!_isStreaming) return false;
        if (opts.BinX is int bx && bx != BinX) return false;
        if (opts.BinY is int by && by != BinY) return false;
        if (opts.ExposureSeconds is double exp && exp > 0) {
            try {
                await _client.SetNumberAsync(DeviceName, "STREAMING_EXPOSURE",
                    new Dictionary<string, double> { ["STREAMING_EXPOSURE_VALUE"] = exp }, ct);
            } catch { /* property may not exist on this driver */ }
        }
        if (opts.Gain is int g) await TrySetGainAsync(g, ct);
        return true;
    }

    /// <summary>Size of the frames the driver streams: CCD_STREAM_FRAME (the
    /// StreamManager crops every frame to it), else the binned CCD_FRAME.</summary>
    private (int w, int h) StreamFrameSize() {
        double w = _client.GetNumber(DeviceName, "CCD_STREAM_FRAME", "WIDTH");
        double h = _client.GetNumber(DeviceName, "CCD_STREAM_FRAME", "HEIGHT");
        if (w > 0 && h > 0) return ((int)w, (int)h);
        w = _client.GetNumber(DeviceName, "CCD_FRAME", "WIDTH");
        h = _client.GetNumber(DeviceName, "CCD_FRAME", "HEIGHT");
        int bx = Math.Max(1, BinX), by = Math.Max(1, BinY);
        return w > 0 && h > 0 ? ((int)w / bx, (int)h / by) : (0, 0);
    }

    public async Task StopVideoStreamAsync(CancellationToken ct = default) {
        // Always sent. This used to return when the flag was already down,
        // and the flag can be down while the driver streams (a STREAM_OFF
        // that was lost, a start that raced a stop): every later stop then
        // skipped the one write that ends it, and the camera stayed streaming
        // until a restart, refusing PREVIEW (discussion #37).
        _streamWanted = false;
        _isStreaming = false;
        try {
            await _client.SetSwitchAsync(DeviceName, "CCD_VIDEO_STREAM",
                new Dictionary<string, bool> { ["STREAM_ON"] = false, ["STREAM_OFF"] = true }, ct);
        } catch { /* driver may already be torn down; nothing to do */ }
    }

    public IndiCamera(IndiClient client, string deviceName) {
        _client = client;
        DeviceName = deviceName;

        _client.BlobReceived += OnBlobReceived;
        _client.PropertyChanged += OnPropertyChanged;
        _client.MessageReceived += OnDriverMessage;
        _client.DeviceConfigLoaded += OnDeviceConfigLoaded;
    }

    public async Task ConnectAsync(CancellationToken ct = default) {
        // New session: force the RAW16 write once even if the driver's
        // format switch already *reports* 16-bit (see _raw16Forced).
        _raw16Forced = false;
        await _client.ConnectDeviceAsync(DeviceName, ct);
        // EnableBLOB is idempotent — INDI just notes the preference for
        // future BLOB delivery. Always re-send after connect so a
        // restarted camera driver still streams FITS frames to us.
        await _client.EnableBlobAsync(DeviceName, ct);
        // DSLR (indi_gphoto): force capture target → RAM and upload → client
        // as soon as the driver's property vectors arrive, so it's correct
        // regardless of which capture path runs first AND visible in the INDI
        // panel right after connect (the field report: "Upload stays
        // UPLOAD_LOCAL"). INDI streams defSwitchVector asynchronously after the
        // connect ack, so poll briefly for the property before writing it.
        for (int i = 0; i < 20; i++) {
            if (_client.GetProperty(DeviceName, "UPLOAD_MODE") != null
                || _client.GetProperty(DeviceName, "CCD_CAPTURE_TARGET") != null) break;
            try { await Task.Delay(100, ct); } catch { break; }
        }
        try { await EnsureClientUploadAsync(ct); } catch { /* best effort */ }
        _removedReason = null;
    }

    public Task DisconnectAsync(CancellationToken ct = default) {
        _removedReason = null;
        return _client.DisconnectDeviceAsync(DeviceName, ct);
    }

    /// <summary>True when <paramref name="prop"/> already holds every requested
    /// value, i.e. writing them again would be pure churn.
    ///
    /// Deliberately reads the CLIENT'S PROPERTY SNAPSHOT rather than caching the
    /// last value we wrote. The snapshot tracks what the driver actually echoed
    /// back, so it self-heals: when the watchdog restarts a driver the properties
    /// come back at their defaults (or vanish entirely), the comparison fails, and
    /// we re-send everything. A local cache would instead "remember" a value the
    /// restarted driver no longer has and silently skip the write — the exact
    /// stale-cache trap that made the native ROI guard need a connect-time seed.
    /// Missing property (null) => not satisfied => write, same as before.</summary>
    internal static bool AlreadyAt(IndiNumberProperty? prop, IReadOnlyDictionary<string, double> wanted) {
        if (prop == null) return false;
        foreach (var kv in wanted) {
            if (!prop.Values.TryGetValue(kv.Key, out var cur) || cur == null) return false;
            if (Math.Abs(cur.Value - kv.Value) > 1e-6) return false;
        }
        return true;
    }

    public Task SetBinningAsync(int binX, int binY, CancellationToken ct = default)
        => SetBinningAsync(binX, binY, ct, force: false);

    private async Task SetBinningAsync(int binX, int binY, CancellationToken ct, bool force) {
        // Refuse a bin the driver's own CCD_BINNING range excludes. Only bites
        // on drivers that declare a range: indi_asi_ccd publishes min=max=0 and
        // is therefore unvalidatable, which is exactly how a bin of 3 got
        // through on the field board. See SupportedBinsFromDriver.
        if (!Capabilities.AllowsBin(binX)) {
            throw new NotSupportedException(
                $"{DeviceName} declares binning up to "
                + $"{Capabilities.SupportedBins.LastOrDefault()}x{Capabilities.SupportedBins.LastOrDefault()}"
                + $", so bin {binX}x{binX} was refused rather than sent.");
        }

        var wanted = new Dictionary<string, double> { ["HOR_BIN"] = binX, ["VER_BIN"] = binY };
        // Skip the write when the driver is already binned this way. CaptureAsync
        // calls this on EVERY frame, so on a guide camera at ~2.4s/frame this was
        // ~25 pointless CCD_BINNING writes a minute, forever. See the churn note
        // on CaptureAsync.
        if (!force && AlreadyAt(_client.GetProperty(DeviceName, "CCD_BINNING") as IndiNumberProperty, wanted)) return;
        await _client.SetNumberAsync(DeviceName, "CCD_BINNING", wanted, ct);

        // Changing the binning re-scales CCD_FRAME, and the driver re-validates
        // the region against the new geometry. Whatever it clamps there stays in
        // force once the binning changes back, because nothing asks for the full
        // frame again.
        //
        // The arithmetic from the night that showed this: an ASI183 (5496 wide)
        // focused and previewed at bin 3, then shot 60 lights at 5472. 5496-5472
        // is 24, which is exactly EIGHT columns at bin 3, and eight is the ZWO
        // width alignment quantum. So the width lost eight columns in the binned
        // domain and the unbinned frame carried the loss for the rest of the
        // night. Only the width: the height's quantum is two, and 3672/3 needed
        // no alignment, which is why it came back whole.
        //
        // So re-assert the full sensor after the change, but only when full frame
        // is what was last asked for -- a region the operator set in VIDEO is
        // theirs to keep.
        if (_wantFullFrame) {
            try { await Task.Delay(FrameEchoWaitMs, ct); }
            catch (OperationCanceledException) { return; }
            await SetSubframeAsync(0, 0, 0, 0, ct);
        }
    }

    public async Task SetTemperatureAsync(double temperature, CancellationToken ct = default) {
        // CCD_TEMPERATURE is read-only on uncooled cameras (ZWO ASI715MC,
        // most planetary CMOS). On those drivers writing it raises a
        // "Cannot set read-only property" dispatch error. Probe the
        // property, if it exists at all on a cooled camera, it's
        // writable; if missing we don't have a cooler to talk to.
        var prop = _client.GetProperty(DeviceName, "CCD_TEMPERATURE") as IndiNumberProperty;
        if (prop == null) return;
        try {
            await _client.SetNumberAsync(DeviceName, "CCD_TEMPERATURE",
                new Dictionary<string, double> { ["CCD_TEMPERATURE_VALUE"] = temperature }, ct);
        } catch { /* read-only or out-of-range on this driver, silent */ }
    }

    public async Task SetCoolerAsync(bool on, CancellationToken ct = default) {
        // CCD_COOLER doesn't exist on uncooled cameras. Without this
        // guard the indiserver log fills with "Property CCD_COOLER is
        // not defined in ZWO CCD ASI715MC" on every UI toggle.
        var prop = _client.GetProperty(DeviceName, "CCD_COOLER") as IndiSwitchProperty;
        if (prop == null) return;
        try {
            await _client.SetSwitchAsync(DeviceName, "CCD_COOLER",
                new Dictionary<string, bool> { ["COOLER_ON"] = on, ["COOLER_OFF"] = !on }, ct);
        } catch { /* driver rejected the switch, silent */ }
    }

    /// <summary>Apply a per-exposure ISO, skipping the write when the camera
    /// already sits there. A DSLR takes a second or more to acknowledge a
    /// CCD_ISO change, and rewriting it before every frame of a run is the
    /// per-frame reconfiguration that wedges INDI drivers.</summary>
    private async Task TrySetIsoAsync(int iso, CancellationToken ct, bool force = false) {
        if (!force && SelectedIso == iso) return;
        await SetIsoAsync(iso, ct);
    }

    /// <summary>Select an ISO on a DSLR (indi_gphoto CCD_ISO switch). No-op
    /// for astronomy cameras that don't publish CCD_ISO.</summary>
    public async Task SetIsoAsync(int iso, CancellationToken ct = default) {
        var sw = _client.GetProperty(DeviceName, "CCD_ISO") as IndiSwitchProperty;
        if (sw == null) return;
        // Find the element whose label/name parses to the requested ISO, then
        // drive a OneOfMany switch: that element On, all others Off.
        string? target = null;
        foreach (var name in sw.Values.Keys) {
            var lbl = sw.Labels.TryGetValue(name, out var l) ? l : name;
            if ((TryParseIso(lbl, out var v) || TryParseIso(name, out v)) && v == iso) {
                target = name;
                break;
            }
        }
        if (target == null) return;   // requested ISO not offered by the driver
        var states = sw.Values.Keys.ToDictionary(k => k, k => k == target);
        try { await _client.SetSwitchAsync(DeviceName, "CCD_ISO", states, ct); }
        catch { /* driver rejected, silent */ }
    }

    public async Task<IImageData> CaptureAsync(double exposureSeconds, CaptureOptions? opts = null, CancellationToken ct = default) {
        // Re-assert BLOB delivery before every capture. INDI's
        // enableBLOB rule is per-connection AND per-device; reconnects
        // or indiserver restarts silently drop it, leaving CCD_EXPOSURE
        // writes that complete on the driver side but never deliver a
        // CCD1 BLOB to us -> OnBlobReceived never fires -> the TCS below
        // hangs forever. Cheap (single small XML packet) so doing it on
        // every capture is fine.
        try { await _client.EnableBlobAsync(DeviceName, ct); } catch { /* best effort */ }

        // DSLR (indi_gphoto): make sure the frame comes back to us instead of
        // being saved to the SD card. Without this a "Capture Target = SD Card"
        // setting means the shutter fires but no BLOB ever arrives (blank
        // PREVIEW + timeout). No-op on cameras without these properties.
        try { await EnsureClientUploadAsync(ct); } catch { /* best effort */ }

        // BIAS / zero-second requests: at exactly 0 s most INDI drivers
        // (incl. indi_svbony_ccd) never start a readout, so no BLOB is
        // ever delivered and the capture hangs until timeout. Clamp up to
        // the driver's advertised minimum exposure (or a tiny fallback)
        // so a bias frame still produces an image. The caller keeps the
        // logical 0 s for the FITS EXPTIME / metadata.
        if (exposureSeconds <= 0) {
            var minExp = MinExposure;
            exposureSeconds = minExp > 0 ? minExp : 0.0001;
        }

        _exposureTcs = new TaskCompletionSource<IImageData>();
        var localTcs = _exposureTcs;

        using var reg = ct.Register(() => localTcs.TrySetCanceled());

        // Force FITS encode + 16-bit RAW capture format first: a still left
        // on RAW8 (e.g. after a video stream) comes back as 8-bit data in a
        // 16-bit FITS — near-black; and a driver left on FORMAT_NATIVE sends a
        // blob our FITS pipeline can't decode. Done before gain because a
        // format switch can reset the driver's controls on some cameras.
        await EnsureFitsTransferAsync(ct);
        await EnsureRaw16FormatAsync(ct);

        // opts overrides honoured per-capture so the sequencer can set
        // binning + gain inline without a separate round-trip.
        //
        // CHURN: each of these used to write unconditionally, every frame, even
        // when the driver was already at the requested value. On the main camera
        // that's 4 property writes per sub; on a GUIDE camera at ~2.4s/frame it's
        // ~100 writes a minute, all night, for values that never change. Field log
        // (2026-07-15): every guide cycle sent ASI678MC CCD_BINNING + CCD_CONTROLS
        // + CCD_FRAME_TYPE + CCD_EXPOSURE — which is precisely the per-frame
        // reconfig we already know wedges indi_asi_ccd. The setters are now
        // idempotent (they compare against the client's property snapshot first),
        // so a steady-state capture loop sends CCD_EXPOSURE and nothing else.
        //
        // This is the INDI twin of the ROI/stop-before-start idempotency added to
        // the native SDK cameras (SvbonySdk/Zwo/PlayerOne). That guard shipped on
        // the native side only — while the field failures were worse over INDI.
        // After a failed capture or a reconnect the snapshot cannot be trusted
        // (see _resendControls), so this one time every control is written.
        bool force = _resendControls;
        _resendControls = false;
        if (opts?.BinX is int bx && opts.BinY is int by) {
            await SetBinningAsync(bx, by, ct, force);
        }
        if (opts?.Gain is int g) {
            await TrySetGainAsync(g, ct, force);
        }
        // A DSLR has no gain property for the write above to land on; ISO is
        // where its amplification lives, and it was declared on CaptureOptions
        // but never read here, so a caller asking for one got nothing.
        if (opts?.Iso is int isoWanted && isoWanted > 0) {
            await TrySetIsoAsync(isoWanted, ct, force);
        }
        if (opts?.Offset is int off) {
            await TrySetOffsetAsync(off, ct, force);
        } else {
            // No offset asked for means the rig's offset is 0, which is the
            // documented "leave the driver's setting alone".
            //
            // This used to replay the last offset we had applied, on the
            // theory that a caller passing only the gain still wanted the
            // rig's pedestal. Every capture site passes the rig's offset
            // explicitly now (RigCaptureDefaults.Offset), so the replay only
            // ever fired on hands-off captures, where it re-applied a value
            // the operator had since abandoned: set 1 in LIVE, switch to 0,
            // set 125 in the driver's own panel, and every exposure put it
            // back to 1. Reproduced against the INDI CCD Simulator and fixed
            // here (issue #26).
            //
            // Clearing the record also keeps the FITS honest: nothing was
            // applied, so nothing is claimed, and the OFFSET card comes from
            // what the driver reports instead.
            _offset = 0;
        }
        // The last frame came back short of the sensor (CheckFrameAgainstSensor):
        // put the whole sensor back now, between exposures, where rewriting
        // CCD_FRAME cannot cost a sub.
        if (_cropDetected && _wantFullFrame) {
            _cropDetected = false;
            try { await SetSubframeAsync(0, 0, 0, 0, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) {
                _client.DiagLogger.LogWarning(ex,
                    "{Device}: could not restore the full sensor after a cropped frame", DeviceName);
            }
        }

        // Reflect the requested frame kind (Light/Bias/Dark/Flat) on the driver
        // so the returned BLOB is tagged correctly. Defaults to LIGHT when the
        // caller didn't specify (e.g. PREVIEW snaps).
        await TrySetFrameTypeAsync(opts?.ImageType ?? "LIGHT", ct);

        // Mark the driver as exposing BEFORE the write, so a concurrent
        // SetSubframeAsync (an AF/solve teardown restoring full frame) sees it and
        // aborts first instead of corrupting this exposure.
        _exposureInFlight = true;
        // Only what the driver says from here on describes THIS exposure.
        ClearDriverMessages();
        await _client.SetNumberAsync(DeviceName, "CCD_EXPOSURE",
            new Dictionary<string, double> { ["CCD_EXPOSURE_VALUE"] = exposureSeconds }, ct);

        // Server-side deadline so a missing BLOB doesn't hang the
        // request forever (which then drags down the next capture
        // too, since they all share _exposureTcs). Budget = exposure
        // + 60 s for download / parse / metadata read; the 60 s
        // cushion is generous enough for a 50 MB ASI2600 / ASI183 BLOB
        // over USB3 + LAN even on a Pi 4, but short enough that a
        // stuck driver bubbles back as a clear "BLOB never arrived"
        // toast rather than a generic client-side "Request timed out".
        var timeoutMs = (int)Math.Min(int.MaxValue,
            (exposureSeconds * 1000) + 60_000);
        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        using var timeoutReg = timeoutCts.Token.Register(() => {
            // Signal the wedged-driver watchdog before failing the capture.
            // A missing BLOB after the deadline is the canonical symptom of a
            // driver that stopped delivering frames (a reconnect won't fix it).
            _exposureInFlight = false;   // gave up on this frame
            _resendControls = true;      // the driver may have re-initialised the camera
            _client.RaiseBlobTimeout(DeviceName);
            localTcs.TrySetException(new TimeoutException(
                $"INDI camera {DeviceName} did not deliver a BLOB within " +
                $"{Math.Round((exposureSeconds + 60), 1)} s of starting the exposure. " +
                $"Common causes: BLOB delivery disabled on the indiserver, " +
                $"driver crashed mid-exposure, or CCD_EXPOSURE_VALUE never " +
                $"reached the driver."));
        });

        try {
            return await localTcs.Task;
        } finally {
            // Clear the field if we're still the active TCS so the
            // next CaptureAsync starts fresh; the new one will replace
            // the field on entry regardless, this is belt+suspenders.
            if (ReferenceEquals(_exposureTcs, localTcs)) _exposureTcs = null;
        }
    }

    public async Task AbortExposureAsync(CancellationToken ct = default) {
        await _client.SetSwitchAsync(DeviceName, "CCD_ABORT_EXPOSURE",
            new Dictionary<string, bool> { ["ABORT"] = true }, ct);
        _exposureInFlight = false;   // told the driver to stop; no longer exposing
        _exposureTcs?.TrySetCanceled();
    }

    /// <summary>Force the driver's CCD_INFO pixel size, in micrometres.
    /// Meant for backends that don't report it — notably <c>indi_gphoto</c>
    /// (DSLRs), which leaves CCD_PIXEL_SIZE at 0. Writes the square pixel
    /// element (CCD_PIXEL_SIZE) plus the X/Y pair so the getters above return
    /// the supplied value. Best-effort: drivers that lock CCD_INFO just
    /// ignore the write. Pass um &lt;= 0 to no-op.</summary>
    public async Task TrySetCcdInfoAsync(int maxX, int maxY, double pixelUm, int bitDepth = 0,
                                         CancellationToken ct = default) {
        // indi_gphoto rejects every exposure ("Please update the CCD Information
        // ... before proceeding") until CCD_INFO carries a non-zero resolution —
        // a DSLR only learns its geometry after the first frame, so we bootstrap
        // it from the rig (derived from the DSLR catalogue). Must be COMPLETE:
        // writing pixel size alone (Max X/Y still 0) is what was breaking
        // capture. The driver overwrites these with the true values after the
        // first exposure, so approximate catalogue-derived numbers are fine.
        if (maxX <= 0 || maxY <= 0 || pixelUm <= 0) return;
        var payload = new Dictionary<string, double> {
            ["CCD_MAX_X"] = maxX,
            ["CCD_MAX_Y"] = maxY,
            ["CCD_PIXEL_SIZE"] = pixelUm,
            ["CCD_PIXEL_SIZE_X"] = pixelUm,
            ["CCD_PIXEL_SIZE_Y"] = pixelUm
        };
        if (bitDepth > 0) payload["CCD_BITSPERPIXEL"] = bitDepth;
        await _client.SetNumberAsync(DeviceName, "CCD_INFO", payload, ct);
    }

    /// <summary>Push the telescope focal length + aperture (mm) into the driver's
    /// SCOPE_INFO. The INDI CCD Simulator reads SCOPE_INFO to size the GSC
    /// star-field radius; if Polaris never sets it (and no mount is snooped) the
    /// simulator calls <c>gsc … -r nan</c> and renders a starless frame. Real
    /// cameras normally have no writable SCOPE_INFO and just ignore this, so it
    /// is best-effort. Pass focalLengthMm &lt;= 0 to no-op.</summary>
    public async Task TrySetScopeInfoAsync(double focalLengthMm, double apertureMm,
                                           CancellationToken ct = default) {
        if (focalLengthMm <= 0) return;
        var payload = new Dictionary<string, double> {
            ["FOCAL_LENGTH"] = focalLengthMm
        };
        if (apertureMm > 0) payload["APERTURE"] = apertureMm;
        await _client.SetNumberAsync(DeviceName, "SCOPE_INFO", payload, ct);
    }

    // The largest geometry CCD_INFO has ever published for this device.
    //
    // CCD_MAX_X/Y is supposed to be the sensor, and for most drivers it is. But
    // the value is the one thing the full-frame assertion is built on, so if a
    // driver ever republishes it as the CURRENT region instead, every guard
    // built on it agrees with the crop and goes quiet -- which is exactly what a
    // 5472x3672 night off a 5496x3672 IMX183 looks like. Remembering the high
    // water mark costs two ints and makes that failure self-correcting: once the
    // real sensor size has been seen, it stays the target.
    private int _sensorMaxX, _sensorMaxY;

    private (int X, int Y) SensorSize() {
        int x = MaxX, y = MaxY;
        if (x > _sensorMaxX) _sensorMaxX = x;
        if (y > _sensorMaxY) _sensorMaxY = y;
        if (_sensorMaxX > x && x > 0) {
            _client.DiagLogger.LogWarning(
                "{Device}: CCD_INFO now reports {NowX}x{NowY} but published {WasX}x{WasY} earlier. " +
                "Using the larger, or the full-frame assertion would agree with a crop.",
                DeviceName, x, y, _sensorMaxX, _sensorMaxY);
        }
        return (_sensorMaxX, _sensorMaxY);
    }

    /// <summary>True while the last geometry we asked for was the whole sensor.
    /// Set false by a real region, so re-asserting after a config load cannot
    /// undo a region the operator chose in VIDEO.
    ///
    /// Starts true: the whole sensor is what a camera is for until someone
    /// asks for a region. It used to start false and only became true when
    /// something called SetSubframeAsync(0,0,0,0), which a plain session of
    /// PREVIEW, focus and lights never does. Every re-assertion below then
    /// stayed off, and the SV605CC lost columns at each bin change (the driver
    /// trims the region to its alignment: "Incompatible frame width 1002px.
    /// Reducing by 2px" at bin 3) until 66 lights came out 2992x3004 off a
    /// 3008x3008 sensor.</summary>
    private bool _wantFullFrame = true;

    /// <summary>A frame came back smaller than the sensor allows at its bin
    /// while the whole sensor was wanted. The next capture puts the sensor
    /// back before it exposes.</summary>
    private volatile bool _cropDetected;
    private (int w, int h) _lastCropWarned;

    /// <summary>Is a frame of <paramref name="width"/> x <paramref name="height"/>
    /// cropped, for a sensor of <paramref name="sensorX"/> x <paramref name="sensorY"/>
    /// read at the given bin? A driver may trim a few binned pixels to its own
    /// alignment (a width multiple of 8 and a height multiple of 2 are common,
    /// so bin 3 of 3008 legitimately reads 1000 wide), which is not a crop.
    /// Short by 8 binned columns or 4 binned rows is more than any alignment
    /// takes.</summary>
    internal static bool IsCroppedFullFrame(int width, int height, int sensorX, int sensorY, int binX, int binY) {
        if (width <= 0 || height <= 0 || sensorX <= 0 || sensorY <= 0) return false;
        int expectedW = sensorX / Math.Max(1, binX);
        int expectedH = sensorY / Math.Max(1, binY);
        return expectedW - width >= 8 || expectedH - height >= 4;
    }

    /// <summary>Check a delivered still against the sensor size the driver
    /// publishes (CCD_INFO) and arm the full-frame restore when it falls short.</summary>
    private void CheckFrameAgainstSensor(int width, int height) {
        if (!_wantFullFrame) return;
        var (sx, sy) = SensorSize();
        int bx = Math.Max(1, BinX), by = Math.Max(1, BinY);
        if (!IsCroppedFullFrame(width, height, sx, sy, bx, by)) return;
        _cropDetected = true;
        if (_lastCropWarned == (width, height)) return;
        _lastCropWarned = (width, height);
        _client.DiagLogger.LogWarning(
            "{Device}: frame came back {W}x{H}, but the sensor reads {SX}x{SY} at bin {BX}x{BY} " +
            "({EW}x{EH}). The driver's CCD_FRAME holds a smaller region; restoring the full " +
            "sensor before the next exposure.",
            DeviceName, width, height, sx, sy, bx, by, sx / bx, sy / by);
    }

    private void OnDeviceConfigLoaded(string device) {
        if (device != DeviceName || !_wantFullFrame) return;
        // The saved config may have carried an old CCD_FRAME. Put the sensor
        // back, in the background: this runs on the client's config task.
        _ = Task.Run(async () => {
            try {
                await SetSubframeAsync(0, 0, 0, 0);
            } catch (Exception ex) {
                _client.DiagLogger.LogWarning(ex,
                    "{Device}: could not re-assert the full sensor after CONFIG_LOAD; " +
                    "a region saved in the driver's config may still be cropping captures",
                    DeviceName);
            }
        });
    }

    /// <summary>Writes CCD_FRAME (X, Y, WIDTH, HEIGHT). Passing w=0 OR
    /// h=0 resets to the full sensor (Max X/Y).</summary>
    public async Task SetSubframeAsync(int x, int y, int width, int height, CancellationToken ct = default) {
        if (width <= 0 || height <= 0) {
            var (sx, sy) = SensorSize();
            x = 0; y = 0;
            width = sx > 0 ? sx : 0;
            height = sy > 0 ? sy : 0;
            _wantFullFrame = true;
        } else {
            _wantFullFrame = false;
        }
        // If we still don't know the real geometry (e.g. CCD_INFO hasn't
        // arrived yet right after connect), don't write a zero/garbage
        // CCD_FRAME — that would corrupt the ROI instead of resetting it.
        // Say so instead of returning quietly: this call is the only full-frame
        // assertion a session gets, so skipping it leaves whatever CCD_FRAME the
        // driver happens to hold in force for every frame that follows.
        if (width <= 0 || height <= 0) {
            _client.DiagLogger.LogWarning(
                "{Device}: full-frame reset skipped, CCD_INFO carries no sensor size yet. " +
                "The driver keeps its current CCD_FRAME, so captures may come back cropped.",
                DeviceName);
            return;
        }
        // Idempotent guard. Writing CCD_FRAME re-allocates the ROI / capture
        // buffer inside many INDI drivers (notably indi_asi_ccd). The native
        // guide + calibration loop resets to full frame before EVERY capture,
        // so without this guard we poked CCD_FRAME on every single guide frame.
        // On a USB2 cam (ASI120MM Mini) that repeated re-init is a way to wedge
        // the driver into dropping a BLOB, especially when it overlaps a mount
        // guide pulse on the shared indiserver connection — which is exactly
        // the deterministic "calibration stalls at RA reversal" failure. PHD2
        // sets the frame once and then just loops exposures; match that by
        // skipping the write when CCD_FRAME already holds the requested
        // geometry. Only applied once we know real dimensions (width/height>0)
        // so the first, genuine configuration still goes through.
        var geometryChanges = !(
            (int)_client.GetNumber(DeviceName, "CCD_FRAME", "X") == x
            && (int)_client.GetNumber(DeviceName, "CCD_FRAME", "Y") == y
            && (int)_client.GetNumber(DeviceName, "CCD_FRAME", "WIDTH") == width
            && (int)_client.GetNumber(DeviceName, "CCD_FRAME", "HEIGHT") == height);
        if (!geometryChanges) return;

        // FIELD7-1: the geometry IS changing. Never write CCD_FRAME while the
        // driver is mid-exposure — that re-allocates its capture buffer and the
        // readout times out (field 2026-07-16: an AF/solve teardown reset the
        // SV405CC to full frame during a live sub → SVB_ERROR_TIMEOUT → a wasted
        // frame + a driver-restart cycle). The in-flight frame is being torn down
        // anyway (nobody changes ROI meaning to keep the current frame), so abort
        // it cleanly first, then reconfigure — the same stop-before-start the
        // native SDK path already does. This also covers the nasty case: a
        // cancelled AF/solve leaves the driver soft-trigger exposing (cancelling
        // CaptureAsync only cancels the awaiting task, not the driver), so its
        // teardown reaches here with _exposureInFlight still true.
        if (ShouldAbortInFlightBeforeSubframe(_exposureInFlight, geometryChanges)) {
            try { await AbortExposureAsync(ct); } catch { /* best effort; still reconfigure */ }
            // Let the driver finish tearing the aborted frame down before we
            // re-allocate its buffer, or the write races the abort.
            try { await Task.Delay(SubframeAbortSettleMs, ct); } catch (OperationCanceledException) { }
        }

        // Offsets first when they are moving TOWARDS zero, then the sizes.
        //
        // CCD_FRAME arrives as one vector, and a driver is free to validate each
        // element against the values it currently holds. Asking for the full
        // width while the driver still has a non-zero X gives it every excuse to
        // clamp that width to "sensor minus the old offset", and the clamped
        // value is what stays. Sending the offsets on their own first removes
        // the excuse; the sizes are then measured against an origin of zero.
        bool offsetsShrinking = x < (int)_client.GetNumber(DeviceName, "CCD_FRAME", "X")
                             || y < (int)_client.GetNumber(DeviceName, "CCD_FRAME", "Y");
        if (offsetsShrinking) {
            await _client.SetNumberAsync(DeviceName, "CCD_FRAME",
                new Dictionary<string, double> { ["X"] = x, ["Y"] = y }, ct);
            try { await Task.Delay(FrameEchoWaitMs, ct); }
            catch (OperationCanceledException) { return; }
        }

        await _client.SetNumberAsync(DeviceName, "CCD_FRAME",
            new Dictionary<string, double> {
                ["X"] = x, ["Y"] = y,
                ["WIDTH"] = width, ["HEIGHT"] = height
            }, ct);

        // Read it back. A driver is free to align or clamp what we asked for --
        // the ZWO SDK wants the width on an 8 px boundary, and some drivers round
        // harder than that -- and until now the write was fire-and-forget, so a
        // clamp cost a whole night of cropped subs without a line in the log to
        // explain it. This does not fight the driver, it just stops the
        // difference being invisible.
        try {
            await Task.Delay(FrameEchoWaitMs, ct);
        } catch (OperationCanceledException) { return; }
        int gotW = (int)_client.GetNumber(DeviceName, "CCD_FRAME", "WIDTH");
        int gotH = (int)_client.GetNumber(DeviceName, "CCD_FRAME", "HEIGHT");
        int gotX = (int)_client.GetNumber(DeviceName, "CCD_FRAME", "X");
        int gotY = (int)_client.GetNumber(DeviceName, "CCD_FRAME", "Y");
        if (gotW > 0 && gotH > 0 && (gotW != width || gotH != height || gotX != x || gotY != y)) {
            // One retry, now that the offsets are settled at what we asked for.
            // A clamp caused by the previous geometry clears on the second pass;
            // a genuine alignment rule does not, and then the warning below is
            // the honest answer.
            await _client.SetNumberAsync(DeviceName, "CCD_FRAME",
                new Dictionary<string, double> {
                    ["X"] = x, ["Y"] = y,
                    ["WIDTH"] = width, ["HEIGHT"] = height
                }, ct);
            try { await Task.Delay(FrameEchoWaitMs, ct); }
            catch (OperationCanceledException) { return; }
            gotW = (int)_client.GetNumber(DeviceName, "CCD_FRAME", "WIDTH");
            gotH = (int)_client.GetNumber(DeviceName, "CCD_FRAME", "HEIGHT");
            gotX = (int)_client.GetNumber(DeviceName, "CCD_FRAME", "X");
            gotY = (int)_client.GetNumber(DeviceName, "CCD_FRAME", "Y");
        }
        if (gotW > 0 && gotH > 0 && (gotW != width || gotH != height || gotX != x || gotY != y)) {
            _client.DiagLogger.LogWarning(
                "{Device}: asked for CCD_FRAME {WantW}x{WantH}+{WantX}+{WantY} and the driver " +
                "settled on {GotW}x{GotH}+{GotX}+{GotY}, twice. Captures will come out at the " +
                "second size; if that is smaller than the sensor, the driver is aligning or " +
                "clamping the region and Polaris cannot talk it out of it.",
                DeviceName, width, height, x, y, gotW, gotH, gotX, gotY);
        }
    }

    /// <summary>How long to wait for the driver to echo CCD_FRAME before reading
    /// it back. Long enough for a local indiserver round trip, short enough that
    /// a per-capture full-frame assertion does not become a stall.</summary>
    internal const int FrameEchoWaitMs = 300;

    /// <summary>Settle delay (ms) between aborting an in-flight exposure and
    /// rewriting CCD_FRAME, so the driver finishes releasing the old capture
    /// buffer before we ask it to re-allocate.</summary>
    private const int SubframeAbortSettleMs = 300;

    /// <summary>FIELD7-1 guard: writing CCD_FRAME mid-exposure wedges the readout,
    /// so a geometry change while an exposure is in flight must abort that exposure
    /// first. No abort when nothing is exposing (the common path — AF/guide teardown
    /// after its own capture already completed) or when the geometry is unchanged
    /// (the idempotency guard handles that before we get here).</summary>
    internal static bool ShouldAbortInFlightBeforeSubframe(bool exposureInFlight, bool geometryChanges)
        => exposureInFlight && geometryChanges;

    private void OnBlobReceived(IndiBlobProperty blob) {
        if (blob.Device != DeviceName) return;

        foreach (var (name, element) in blob.Values) {
            if (element.Data == null || element.Data.Length == 0) continue;

            try {
                // gphoto (FORMAT_NATIVE) delivers a camera-native RAW (.cr2/.nef/
                // .arw) or a JPEG, not FITS — the BLOB's format attribute tells us
                // which. Decode the embedded full-res JPEG for the preview/stats/
                // stack; the untouched RAW rides on IHasRawFile so save-to-disk
                // writes the real .cr2. Anything FITS (or no format hint) stays on
                // the FITS reader.
                var blobFmt = (element.Format ?? "").Trim().ToLowerInvariant();
                bool isStreamFrame = IndiStreamFrameDecoder.IsStreamFormat(blobFmt);
                bool treatAsRaw = !isStreamFrame && blobFmt.Length > 0 && !blobFmt.Contains("fit");
                IImageData imageData;
                if (isStreamFrame) {
                    // A video stream frame still in flight after the stream was
                    // turned off must not answer a single exposure: it is not
                    // the frame that exposure asked for.
                    if (!_isStreaming) continue;
                    var (sw, sh) = StreamFrameSize();
                    var frame = IndiStreamFrameDecoder.Decode(element.Data, blobFmt, sw, sh);
                    if (frame == null) {
                        Interlocked.Increment(ref _emptyStreamFrameCount);
                        continue;
                    }
                    imageData = frame;
                } else if (treatAsRaw) {
                    var decoded = DecodeRawDslrBlob(element.Data, blobFmt);
                    if (decoded == null) {
                        if (_isStreaming) Interlocked.Increment(ref _emptyStreamFrameCount);
                        else _exposureTcs?.TrySetException(new InvalidDataException(
                            $"INDI BLOB from {DeviceName} (format '{blobFmt}') had no " +
                            $"decodable embedded JPEG"));
                        continue;
                    }
                    imageData = decoded;
                } else {
                    imageData = FITSReader.Read(element.Data);
                    // When it arrived, as with every other camera; the driver's
                    // DATE-OBS is when it started.
                    imageData.MetaData.CreationTime = DateTime.UtcNow;
                }

                // Some INDI drivers (notably indi_asi_ccd under
                // CCD_VIDEO_STREAM mode) emit BLOBs that aren't a
                // proper FITS file, just a raw uint16 buffer. The
                // reader doesn't throw on those; it returns a
                // BaseImageData with Width=0 / Height=0 / no pixels.
                // Dispatching that downstream means CameraStreamService
                // happily fires "frames" at 5fps, ImageRelayService
                // broadcasts header-only 24-byte WS messages, and the
                // browser canvas stays black even though every counter
                // says video is working. Treat zero-sized parses as
                // failures so the streaming-fallback logic in
                // CameraStreamService kicks in.
                // A deferred DSLR frame decodes on first Data access; asking it
                // for Data here would pull the decode back onto this thread.
                if (imageData.Properties.Width <= 0
                    || imageData.Properties.Height <= 0
                    || (imageData is not DeferredDslrFrame
                        && (imageData.Data == null || imageData.Data.Length == 0))) {
                    if (_isStreaming) {
                        Interlocked.Increment(ref _emptyStreamFrameCount);
                    } else {
                        _exposureTcs?.TrySetException(
                            new InvalidDataException(
                                $"INDI BLOB from {DeviceName} parsed as empty " +
                                $"(driver may not emit FITS under CCD_VIDEO_STREAM)"));
                    }
                    continue;
                }

                // Every still is measured against the sensor the driver
                // publishes, so a region left in CCD_FRAME is caught on the
                // first frame it crops instead of a night later.
                if (!isStreamFrame && !treatAsRaw && !_isStreaming)
                    CheckFrameAgainstSensor(imageData.Properties.Width, imageData.Properties.Height);

                imageData.MetaData.Camera.Name = DeviceName;
                imageData.MetaData.Camera.Temperature = Temperature;
                imageData.MetaData.Camera.BinX = (short)BinX;
                imageData.MetaData.Camera.BinY = (short)BinY;
                imageData.MetaData.Camera.PixelSizeX = PixelSizeX;
                imageData.MetaData.Camera.PixelSizeY = PixelSizeY;
                // The ISO the driver reports for this frame (CCD_ISO, indi_gphoto).
                // 0 on every astro camera, which then gets no ISOSPEED card.
                imageData.MetaData.Camera.Iso = SelectedIso;
                // The OFFSET card describes THIS capture: the offset this
                // capture applied, or, when it applied none because the
                // panel's field is 0, what the driver is running at. Read here
                // rather than left to the writer, because the capture is the
                // only place that knows which of the two happened (issue #26).
                var appliedOffset = _offset > 0 ? _offset : (DriverOffset ?? 0);
                if (appliedOffset > 0) imageData.MetaData.Camera.Offset = appliedOffset;

                // Vendor readout modes (low noise, conversion gain, high full
                // well). They change the pixels and have no standard keyword,
                // so a light and a dark taken in different modes look alike in
                // the file and fail to calibrate (issue #31).
                try {
                    imageData.MetaData.Camera.VendorCards =
                        IndiVendorReadoutCards.Collect(name =>
                            _client.GetProperty(DeviceName, name) as IndiSwitchProperty);
                } catch (Exception ex) {
                    _client.DiagLogger.LogDebug(ex,
                        "{Device}: could not read the vendor readout modes", DeviceName);
                }

                // FIELD5-CFA: INDI drivers typically do NOT put BAYERPAT
                // in the FITS BLOB header (the SV405CC indi_svbony_ccd
                // is a confirmed case). The CFA layout is advertised
                // separately via the INDI CCD_CFA text property. When
                // FITSReader parsed BayerPattern=None (no BAYERPAT in
                // the BLOB) but the driver reports a CFA, inject it so
                // the downstream pipeline (ImageRelayService stream
                // header, FITSWriter save-to-disk, live stack) sees the
                // correct pattern. Without this the shader received
                // bayer=0 (mono) and rendered raw Bayer data as-is,
                // producing the infamous checkerboard.
                var driverBayer = BayerPattern;
                if (driverBayer != BayerPatternEnum.None
                        && imageData.Properties.BayerPattern == BayerPatternEnum.None) {
                    imageData = WithProperties(imageData, imageData.Properties with {
                        BayerPattern = driverBayer,
                        IsBayered = true
                    });
                }
                // SERSCALE-2: a driver that reports a SPECIFIC depth (8..15,
                // e.g. CCD_BITSPERPIXEL=12) is passed through so the SER
                // recorder left-aligns exactly. A reported 16 is deliberately
                // NOT trusted: indi_asi_ccd says 16 for a RAW16 stream whose
                // samples are the raw 12-bit ADC counts, so 0 (unknown) is
                // kept and the recorder infers the depth from the data.
                var driverBits = BitDepth;
                if (driverBits is >= 8 and < 16 && imageData.Properties.SignificantBitDepth == 0) {
                    imageData = WithProperties(imageData,
                        imageData.Properties with { SignificantBitDepth = driverBits });
                }
                // Also propagate into MetaData so FITSWriter emits
                // the BAYERPAT keyword when saving frames to disk. Use the
                // EFFECTIVE pattern: prefer the driver-advertised CFA, but
                // fall back to whatever the BLOB header itself carried — a
                // driver that DOES embed BAYERPAT in the FITS but has a
                // momentarily-empty CCD_CFA would otherwise save with the
                // pattern in Properties yet a None in MetaData, and the
                // writer reads MetaData (reopens as "mono").
                var effectiveBayer = driverBayer != BayerPatternEnum.None
                    ? driverBayer
                    : imageData.Properties.BayerPattern;
                if (effectiveBayer != BayerPatternEnum.None) {
                    imageData.MetaData.Camera.BayerPattern = effectiveBayer;
                    imageData.MetaData.Camera.SensorType =
                        effectiveBayer switch {
                            BayerPatternEnum.RGGB => SensorType.RGGB,
                            BayerPatternEnum.BGGR => SensorType.BGGR,
                            BayerPatternEnum.GBRG => SensorType.GBRG,
                            BayerPatternEnum.GRBG => SensorType.GRBG,
                            _ => SensorType.Monochrome
                        };
                }

                // Native streaming path: when CCD_VIDEO_STREAM is ON the
                // driver fires BLOBs continuously at its native cadence
                // (10-30 fps typical). Fan them out to every subscriber
                // and bypass the exposure-completion TCS so a long-pending
                // CaptureAsync isn't accidentally resolved with a stream
                // frame.
                if (_isStreaming) {
                    foreach (var sub in _streamSubscribers.Values) {
                        try { sub(imageData); } catch { /* one subscriber's bug shouldn't kill the loop */ }
                    }
                } else {
                    _exposureInFlight = false;   // the driver delivered; it's done exposing
                    _exposureTcs?.TrySetResult(imageData);
                }
            } catch (Exception ex) {
                if (!_isStreaming) _exposureTcs?.TrySetException(ex);
                // While streaming, a bad frame is just a dropped frame,
                // don't poison the whole stream.
            }
        }
    }

    /// <summary>The same frame with new properties, still carrying the
    /// camera's own file. The two rebuilds above used to make a bare
    /// BaseImageData and drop it: a gphoto DSLR reports its bit depth, so
    /// every one of its frames lost the CR3 here and was saved as FITS of
    /// whatever had been decoded for the preview (a LibRaw rendering, or the
    /// 8-bit embedded JPEG), never as the RAW the camera recorded.</summary>
    internal static IImageData WithProperties(IImageData src, ImageProperties props) {
        if (src is DeferredDslrFrame deferred) return deferred.WithProperties(props);
        var copy = new BaseImageData(src.Data, props, src.MetaData);
        if (src is IHasRawFile raw && raw.RawFileBytes != null) {
            copy.RawFileBytes = raw.RawFileBytes;
            copy.RawFileExtension = raw.RawFileExtension;
        }
        return copy;
    }

    // ---- DSLR native-RAW decode (indi_gphoto FORMAT_NATIVE) ----

    /// <summary>Where the pixels of the last DSLR frame actually came from.
    /// <paramref name="Source"/> is "raw" when libraw decoded the camera's own
    /// file into linear sensor data, and "embedded-jpeg" when it fell back to
    /// the 8-bit preview every CR2/CR3/NEF carries.
    ///
    /// This exists because the fallback used to be silent, and a night was lost
    /// to it: a Canon R8 delivered 8-bit data all evening, every value a
    /// multiple of 257, and nothing on screen or in the log said so. Stars come
    /// out in steps, colour clips, and autofocus measures a quantised profile.
    /// </summary>
    /// <param name="Reason">Why that path was taken, in words the operator can
    /// act on.</param>
    /// <param name="Bits">The real precision of the pixels: 16 for a libraw
    /// decode, 8 for the embedded JPEG whatever the container says.</param>
    public readonly record struct DslrFrameSource(
        string Source, string Format, string Reason, int Bits);

    /// <summary>The last DSLR frame's provenance, or null when this camera has
    /// not delivered a native DSLR frame (every astro camera, and a gphoto in
    /// FORMAT_FITS).</summary>
    public DslrFrameSource? LastDslrFrame { get; private set; }

    // Logged at info only when the answer changes, so a night of captures does
    // not write the same line a thousand times.
    private string? _lastDslrLogKey;

    /// <summary>Why a DSLR frame ended up on the 8-bit path, in words the
    /// operator can act on. The three cases need three different actions, and
    /// the picture looks the same in all of them: a JPEG the camera recorded
    /// (change the camera), a missing libraw (install it), and a RAW libraw
    /// will not read (usually a body newer than the installed libraw).</summary>
    internal static string DslrFallbackReason(bool blobIsJpeg, bool librawAvailable) {
        if (blobIsJpeg) {
            return "The camera delivered a JPEG, not a RAW file; "
                 + "set the camera's image quality to RAW.";
        }
        if (!librawAvailable) {
            return "libraw is not installed on this host, so the camera's RAW could not be read; "
                 + "install libraw (the polaris package recommends it).";
        }
        return "libraw is installed but could not decode this RAW; "
             + "the body may be newer than the installed libraw.";
    }

    private void ReportDslrFrame(string source, string format, string reason, int bits) {
        LastDslrFrame = new DslrFrameSource(source, format, reason, bits);
        var key = source + '|' + format + '|' + reason;
        if (key == _lastDslrLogKey) return;
        _lastDslrLogKey = key;
        if (bits >= 16) {
            _client.DiagLogger.LogInformation(
                "{Device}: DSLR frame decoded from the camera RAW ({Format}) at {Bits}-bit linear",
                DeviceName, format, bits);
        } else {
            _client.DiagLogger.LogWarning(
                "{Device}: DSLR frame came from the {Bits}-bit embedded JPEG ({Format}). {Reason} "
                + "Focus and stacking are working on 256 levels per channel, not sensor data.",
                DeviceName, bits, format, reason);
        }
    }

    /// <summary>Build an IImageData from a camera-native DSLR BLOB (CR2/NEF/ARW
    /// or JPEG). Preferred: decode the real RAW with libraw into a true 16-bit
    /// linear RGGB Bayer mosaic (full dynamic range for the live stack). If
    /// libraw is unavailable or fails, fall back to the embedded full-res JPEG
    /// (every CR2/NEF carries one), re-mosaiced to RGGB for a colour preview —
    /// the vendor-SDK DSLR behaviour. Either way the original RAW bytes ride on
    /// IHasRawFile so save-to-disk writes the real .cr2. Returns null if nothing
    /// decodes.
    ///
    /// The libraw path is deferred: this method only reads the frame size from
    /// the RAW header and returns a <see cref="DeferredDslrFrame"/> that runs
    /// the decode when its pixels are first read. The decode is the slow part
    /// (7.8 s for a 33 MP ARW on a Raspberry Pi 4) and it used to run right
    /// here, on the INDI reader thread, before the exposure counted as done, so
    /// every sub paid for it before the next could start. The sequencers save
    /// the RAW bytes without touching the pixels and start the next exposure
    /// while the preview decodes.</summary>
    private IImageData? DecodeRawDslrBlob(byte[] data, string ext) {
        string extension = ext.StartsWith('.') ? ext : "." + ext;
        string why = DslrFallbackReason(LooksLikeJpeg(data),
            NINA.Image.FileFormat.Raw.LibRawDecoder.IsAvailable);

        string? sizeError = null;
        if (!LooksLikeJpeg(data)
                && NINA.Image.FileFormat.Raw.LibRawDecoder.TryReadSize(data, out int rw, out int rh, out sizeError)) {
            var rprops = new ImageProperties {
                Width = rw, Height = rh, BitDepth = 16,
                IsBayered = true, BayerPattern = BayerPatternEnum.RGGB
            };
            var rmeta = new ImageMetaData { CreationTime = DateTime.UtcNow };
            return new DeferredDslrFrame(rprops, rmeta, data, extension,
                () => DecodeRawPixels(data, ext, rw, rh, why));
        }
        if (sizeError != null) why = sizeError + ".";

        // libraw could not even identify the file (or it is a plain JPEG): the
        // embedded-JPEG path is cheap enough to run here, as it always did.
        if (!TryDecodeEmbeddedJpeg(data, out var pixels, out int w, out int h)) return null;
        ReportDslrFrame("embedded-jpeg", ext, why, 8);
        var props = new ImageProperties {
            Width = w, Height = h, BitDepth = 16,
            IsBayered = true, BayerPattern = BayerPatternEnum.RGGB
        };
        var meta = new ImageMetaData { CreationTime = DateTime.UtcNow };
        return new BaseImageData(pixels, props, meta) {
            RawFileBytes = data,
            RawFileExtension = extension
        };
    }

    /// <summary>The deferred half of <see cref="DecodeRawDslrBlob"/>: libraw
    /// first, the embedded JPEG when libraw refuses the file after all. Returns
    /// null when neither yields a frame of the announced size; the caller
    /// substitutes zeros, and the RAW on disk is untouched either way.</summary>
    private ushort[]? DecodeRawPixels(byte[] data, string ext, int width, int height, string why) {
        try {
            if (NINA.Image.FileFormat.Raw.LibRawDecoder.TryDecodeToRggb(
                    data, out int rw, out int rh, out var mosaic, out var librawError) && mosaic != null) {
                if (rw == width && rh == height) {
                    ReportDslrFrame("raw", ext,
                        $"Decoded with libraw {NINA.Image.FileFormat.Raw.LibRawDecoder.Version}.", 16);
                    return mosaic;
                }
                why = $"libraw decoded {rw}x{rh} but announced {width}x{height}.";
            } else if (librawError != null) {
                // Say what libraw actually reported, not a guess about the body.
                why = librawError + ".";
            }
        } catch (Exception ex) {
            // Fall back to the embedded JPEG, but say what libraw hit: an
            // unsupported body and a corrupt download look identical from
            // the picture alone.
            why = "libraw failed on this RAW (" + ex.GetType().Name + "): " + ex.Message;
        }

        if (TryDecodeEmbeddedJpeg(data, out var pixels, out int w, out int h) && w == width && h == height) {
            ReportDslrFrame("embedded-jpeg", ext, why, 8);
            return pixels;
        }
        _client.DiagLogger.LogWarning(
            "{Device}: DSLR frame could not be decoded for the preview ({Format}); the RAW file is saved as is. {Reason}",
            DeviceName, ext, why);
        return null;
    }

    /// <summary>Decode the embedded full-resolution JPEG of a RAW container (or a
    /// BLOB that is itself a JPEG) into an RGGB Bayer mosaic. The embedded JPEG
    /// is already debayered RGB, but Polaris's live relay only carries a
    /// single-channel buffer plus a Bayer pattern (the client WebGL pipeline
    /// debayers), so each pixel keeps the one channel an RGGB sensor would
    /// sample there and the client debayers it back to colour, exactly like a
    /// real OSC. Slight quality loss against the full RGB; the authoritative
    /// data is the untouched RAW kept on IHasRawFile.</summary>
    private static bool TryDecodeEmbeddedJpeg(byte[] data, out ushort[] pixels, out int width, out int height) {
        pixels = Array.Empty<ushort>(); width = 0; height = 0;
        // The whole BLOB might already be a JPEG (gphoto delivering .jpg), else
        // it's a TIFF-based RAW (CR2/NEF/ARW) with one or more embedded JPEGs.
        // Try the candidates largest-first and take the first that actually
        // decodes — robust across Canon/Nikon/Sony (and skips any false SOI/EOI
        // hit inside the compressed raw data, which simply won't decode).
        SKBitmap? bmp = null;
        if (LooksLikeJpeg(data)) {
            try { bmp = SKBitmap.Decode(data); } catch { bmp = null; }
        }
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) {
            bmp?.Dispose(); bmp = null;
            foreach (var cand in EnumerateJpegCandidates(data)) {
                try { bmp = SKBitmap.Decode(cand); } catch { bmp = null; }
                if (bmp != null && bmp.Width > 0 && bmp.Height > 0) break;
                bmp?.Dispose(); bmp = null;
            }
        }
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) { bmp?.Dispose(); return false; }
        int w = bmp.Width, h = bmp.Height;
        var px = new ushort[w * h];
        try {
            var cols = bmp.Pixels;   // SKColor[], color-type agnostic
            for (int y = 0; y < h; y++) {
                int row = y * w;
                bool evenRow = (y & 1) == 0;
                for (int x = 0; x < w; x++) {
                    var c = cols[row + x];
                    bool evenCol = (x & 1) == 0;
                    // RGGB: (even,even)=R, (even,odd)=G, (odd,even)=G, (odd,odd)=B
                    byte ch = evenRow ? (evenCol ? c.Red : c.Green)
                                      : (evenCol ? c.Green : c.Blue);
                    px[row + x] = (ushort)(ch * 257);   // 8-bit -> full 16-bit
                }
            }
        } finally { bmp.Dispose(); }
        // The container says 16 bit; the data in it holds 256 levels per
        // channel. ReportDslrFrame tells the operator the real precision.
        pixels = px; width = w; height = h;
        return true;
    }

    private static bool LooksLikeJpeg(byte[] d) =>
        d != null && d.Length > 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF;

    /// <summary>Enumerate the complete JPEGs embedded in a container (CR2/NEF/ARW
    /// are TIFF-based and carry one or more), largest first. JPEG byte-stuffing
    /// guarantees an unescaped 0xFFD9 only ends a real JPEG, but a TIFF wrapper /
    /// compressed raw plane can still produce a coincidental SOI..EOI span — so
    /// the caller decodes candidates in turn and keeps the first that's valid.</summary>
    private static IEnumerable<byte[]> EnumerateJpegCandidates(byte[] data) {
        var found = new List<(int off, int len)>();
        int i = 0;
        while (i + 3 < data.Length) {
            if (data[i] == 0xFF && data[i + 1] == 0xD8 && data[i + 2] == 0xFF) {
                int j = i + 2;
                while (j + 1 < data.Length && !(data[j] == 0xFF && data[j + 1] == 0xD9)) j++;
                if (j + 1 < data.Length) {
                    found.Add((i, j + 2 - i));
                    i = j + 2;
                    continue;
                }
                break;   // SOI with no EOI — truncated, stop
            }
            i++;
        }
        foreach (var (off, len) in found.OrderByDescending(f => f.len)) {
            var jpeg = new byte[len];
            Array.Copy(data, off, jpeg, 0, len);
            yield return jpeg;
        }
    }

    private string? _lastLocalFilePath;   // dedupe CCD_FILE_PATH updates

    // The driver's own words about the last thing it was asked to do. INDI
    // sends the reason as free <message> elements and the verdict separately,
    // as state=Alert on the property, so the two have to be stitched back
    // together here to produce an error anyone can act on.
    private readonly object _msgLock = new();
    private readonly List<string> _recentMessages = new();

    private void OnDriverMessage(string device, string message) {
        if (device != DeviceName || string.IsNullOrWhiteSpace(message)) return;
        lock (_msgLock) {
            _recentMessages.Add(message.Trim());
            if (_recentMessages.Count > 8) _recentMessages.RemoveAt(0);
        }
    }

    private void ClearDriverMessages() {
        lock (_msgLock) _recentMessages.Clear();
    }

    private string DriverComplaint() {
        List<string> msgs;
        lock (_msgLock) msgs = new List<string>(_recentMessages);
        return SummariseDriverMessages(msgs);
    }

    /// <summary>What the driver said, as one sentence a person can act on.
    ///
    /// Drivers say the same thing several ways: the verdict as [ERROR], then
    /// advice, then a [WARNING] restating it. The ERROR lines carry the reason,
    /// so they win when present; the level tags come off because the text ends
    /// up in a toast, where "[ERROR]" adds nothing the red already says.</summary>
    internal static string SummariseDriverMessages(IEnumerable<string>? messages) {
        if (messages == null) return "";
        var msgs = new List<string>();
        foreach (var m in messages)
            if (!string.IsNullOrWhiteSpace(m)) msgs.Add(m.Trim());
        if (msgs.Count == 0) return "";
        var errors = msgs.FindAll(m => m.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase));
        var text = string.Join(" ", errors.Count > 0 ? errors : msgs);
        foreach (var tag in new[] { "[ERROR]", "[WARNING]", "[INFO]", "[DEBUG]" })
            text = text.Replace(tag, "", StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
    }

    private void OnPropertyChanged(string device, IndiProperty prop) {
        if (device != DeviceName) return;

        // A driver that reconnected, restarted, or reloaded its config no
        // longer holds the controls this object last wrote.
        if (prop.Name == "CONNECTION" || prop.Name == "CONFIG_PROCESS")
            _resendControls = true;

        // The driver says whether it streams. A stream it ended by itself
        // (driver error, restart, a refused STREAM_ON) drops the flag here,
        // instead of leaving every frame path believing a stream is running.
        // "On" only counts while we asked for a stream, so a late echo of an
        // old STREAM_OFF cannot strand a stream that was just started either.
        // Any state: INDI keeps the vector Busy for as long as it streams, and
        // answers a refused start with Alert and STREAM_OFF.
        if (prop.Name == "CCD_VIDEO_STREAM" && prop is IndiSwitchProperty vs
                && vs.Values.TryGetValue("STREAM_ON", out var on))
            _isStreaming = on && _streamWanted;

        // A REFUSED EXPOSURE. The driver answers a CCD_EXPOSURE it will not
        // honour by putting the property into Alert, and says why in separate
        // <message> elements. Nothing used to act on that: the capture went on
        // waiting for a BLOB that was never coming, until the request timed out
        // and the operator was told "request timed out" -- while the driver had
        // already explained itself in plain language.
        //
        // Field case (Discord, 2026-09-08): an SVBony SV105 on indi_v4l2_ccd
        // asked for 2 s. The driver replied "Failed 2.000-second manual
        // exposure, out of device bounds [0.000,0.500]" and Polaris showed an
        // empty preview and a timeout. Now it fails at once, quoting that line.
        if (prop.Name == "CCD_EXPOSURE" && prop.State == IndiPropertyState.Alert && !_isStreaming) {
            var tcs = _exposureTcs;
            if (tcs != null && !tcs.Task.IsCompleted) {
                _exposureInFlight = false;
                _resendControls = true;
                var why = DriverComplaint();
                if (string.IsNullOrWhiteSpace(why)) why = prop.Message ?? "";
                var bounds = ExposureBounds();
                var range = bounds.HasValue
                    ? $" The driver advertises {bounds.Value.Min:0.###} to {bounds.Value.Max:0.###} s."
                    : "";
                tcs.TrySetException(new InvalidOperationException(
                    $"{DeviceName} refused the exposure"
                    + (string.IsNullOrWhiteSpace(why) ? "." : ": " + why)
                    + range));
            }
        }

        // UPLOAD_LOCAL fallback. Some indi_gphoto builds refuse UPLOAD_CLIENT
        // (the switch reverts to UPLOAD_LOCAL even when set manually), so the
        // captured frame is written to the server's filesystem instead of being
        // delivered as a BLOB — OnBlobReceived never fires and the capture times
        // out. When the driver saves locally it reports the absolute path in the
        // CCD_FILE_PATH text vector; read that file ourselves and complete the
        // pending exposure. Harmless when UPLOAD_CLIENT works (no FILE_PATH is
        // sent, and TrySetResult is idempotent if both arrive).
        if (prop.Name == "CCD_FILE_PATH" && prop is IndiTextProperty t && !_isStreaming) {
            string? path = null;
            if (t.Values.TryGetValue("FILE_PATH", out var p) && !string.IsNullOrWhiteSpace(p)) path = p;
            else foreach (var v in t.Values.Values) { if (!string.IsNullOrWhiteSpace(v)) { path = v; break; } }
            if (string.IsNullOrWhiteSpace(path) || path == _lastLocalFilePath) return;
            var tcs = _exposureTcs;
            if (tcs == null || tcs.Task.IsCompleted) return;
            _lastLocalFilePath = path;
            // Read + decode off the INDI read thread so a big CR2 + JPEG decode
            // doesn't stall property parsing for the rest of the session.
            _ = Task.Run(() => CompleteFromLocalFile(path!, tcs));
        }
    }

    /// <summary>Read a driver-saved capture from disk (UPLOAD_LOCAL path reported
    /// via CCD_FILE_PATH) and resolve the pending exposure with it. The local
    /// copy is a transfer artefact — Polaris keeps the bytes (IHasRawFile) and
    /// writes its own copy when the user asked to save — so we delete it after
    /// reading to keep the driver's upload dir from filling up.</summary>
    private void CompleteFromLocalFile(string path, TaskCompletionSource<IImageData> tcs) {
        try {
            byte[]? bytes = null;
            for (int attempt = 0; attempt < 5 && !tcs.Task.IsCompleted; attempt++) {
                try { bytes = File.ReadAllBytes(path); break; }
                catch (IOException) { Thread.Sleep(150); }   // still being written / locked
            }
            if (bytes == null || bytes.Length == 0) {
                tcs.TrySetException(new InvalidDataException(
                    $"INDI {DeviceName} reported a local file but it couldn't be read: {path}"));
                return;
            }
            var ext = Path.GetExtension(path).ToLowerInvariant();
            IImageData? img = (ext is ".fits" or ".fit" or ".fts")
                ? FITSReader.Read(bytes)
                : DecodeRawDslrBlob(bytes, string.IsNullOrEmpty(ext) ? ".cr2" : ext);
            if (img == null || img.Properties.Width <= 0 || img.Properties.Height <= 0) {
                tcs.TrySetException(new InvalidDataException(
                    $"INDI {DeviceName} local file '{path}' had no decodable image"));
                return;
            }
            img.MetaData.CreationTime = DateTime.UtcNow;
            img.MetaData.Camera.Name = DeviceName;
            img.MetaData.Camera.BinX = (short)BinX;
            img.MetaData.Camera.BinY = (short)BinY;
            img.MetaData.Camera.PixelSizeX = PixelSizeX;
            img.MetaData.Camera.PixelSizeY = PixelSizeY;
            img.MetaData.Camera.Iso = SelectedIso;
            tcs.TrySetResult(img);
            try { File.Delete(path); } catch { /* best effort cleanup */ }
        } catch (Exception ex) {
            tcs.TrySetException(ex);
        }
    }

    /// <summary>Detach from the shared IndiClient. The client outlives every
    /// camera object, so without this the instance stays in its delegate list
    /// for the process lifetime. That is worse than the memory: OnBlobReceived
    /// only filters on the device name, so after a driver recovery re-selects
    /// the same camera, every abandoned instance decodes the incoming frame
    /// alongside the live one.</summary>
    public void Dispose() {
        _client.BlobReceived -= OnBlobReceived;
        _client.PropertyChanged -= OnPropertyChanged;
        _streamSubscribers.Clear();
    }
}