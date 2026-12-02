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

using NINA.Image.Interfaces;
using NINA.INDI.Client;
using NINA.INDI.Devices;
using NINA.Polaris.Services.Alpaca;
using NINA.Polaris.Services.Simulator.Gear;

namespace NINA.Polaris.Services;

public class EquipmentManager : IDisposable {
    private readonly IndiClient _indiClient;
    private readonly ILogger<EquipmentManager> _logger;
    private readonly AlpacaDiscoveryCache _alpacaCache;
    private readonly SimGearService _simGear;

    /// <summary>Currently-selected camera, regardless of backend.
    /// Concrete implementations are <see cref="IndiCamera"/> for
    /// astronomy CCDs over INDI and the per-vendor DSLR drivers
    /// (CanonEdsdkCamera, NikonSdkCamera, SonySdkCamera) when those
    /// land. The capture endpoints and status broadcaster only depend
    /// on the <see cref="ICamera"/> contract.</summary>
    public ICamera? Camera { get; private set; }

    /// <summary>Camera driver kind currently bound to <see cref="Camera"/>.
    /// Mirrors <c>EquipmentProfile.CameraDriver</c>. Null when no
    /// camera is selected.</summary>
    public string? CameraDriver { get; private set; }

    /// <summary>Driver-specific device id the imaging <see cref="Camera"/> was
    /// selected with (the same value saved as <c>EquipmentProfile.Camera</c>
    /// and used as the RIGS dropdown option value). Tracked so vendor-SDK
    /// discovery can return the live camera without re-enumerating the USB bus,
    /// which on SVBony/ASI-class SDKs resets an already-open handle and silently
    /// disconnects the connected camera. Null when no camera is selected.</summary>
    public string? CameraDeviceId { get; private set; }

    /// <summary>Currently-selected mount, regardless of backend.
    /// Today only <see cref="IndiTelescope"/> implements it; direct
    /// WiFi / Bluetooth drivers (SynScan UDP, NexStar TCP, LX200 TCP)
    /// plug in here without touching the capture / sequencing code.
    /// See <c>docs/mounts-wifi.md</c> for the open driver work.</summary>
    public ITelescope? Telescope { get; private set; }
    /// <summary>Mount driver kind currently bound to <see cref="Telescope"/>.
    /// Mirrors <c>EquipmentProfile.TelescopeDriver</c>. Null when no
    /// mount is selected.</summary>
    public string? TelescopeDriver { get; private set; }
    public IFocuser? Focuser { get; private set; }
    /// <summary>Driver kind currently bound to <see cref="Focuser"/>.
    /// "indi" (default) or "ascom-com" (Windows-only ASCOM Platform).
    /// Mirrors <c>EquipmentProfile.FocuserDriver</c>.</summary>
    public string? FocuserDriver { get; private set; }
    public IFilterWheel? FilterWheel { get; private set; }
    /// <summary>Driver kind currently bound to <see cref="FilterWheel"/>.
    /// Mirrors <c>EquipmentProfile.FilterWheelDriver</c>.</summary>
    public string? FilterWheelDriver { get; private set; }
    public IRotator? Rotator { get; private set; }
    /// <summary>Driver kind currently bound to <see cref="Rotator"/>.
    /// Either <c>indi</c> or <c>alpaca</c>.</summary>
    public string? RotatorDriver { get; private set; }
    public IndiFlatDevice? FlatDevice { get; private set; }
    public IndiDome? Dome { get; private set; }
    /// <summary>Weather station: an INDI weather driver or an Alpaca
    /// ObservingConditions device.</summary>
    public IWeatherDevice? Weather { get; private set; }
    /// <summary>Driver kind currently bound to <see cref="Weather"/>:
    /// <c>indi</c> or <c>alpaca</c>.</summary>
    public string? WeatherDriver { get; private set; }
    /// <summary>Safety monitor (ASCOM ISafetyMonitor over Alpaca). Null when
    /// none is selected.</summary>
    public ISafetyMonitorDevice? SafetyMonitor { get; private set; }
    /// <summary>Driver kind currently bound to <see cref="SafetyMonitor"/>.</summary>
    public string? SafetyMonitorDriver { get; private set; }
    /// <summary>Currently-selected power box / switch hub (ISwitchV2
    /// semantics). Multi-driver like the filter wheel: INDI power drivers,
    /// ASCOM-COM ISwitchV2, or Alpaca <c>/switch/</c>.</summary>
    public ISwitchDevice? Switch { get; private set; }
    /// <summary>Driver kind currently bound to <see cref="Switch"/>. Mirrors
    /// <c>EquipmentProfile.SwitchDriver</c>. Null when none is selected.</summary>
    public string? SwitchDriver { get; private set; }

    // FILTERNAME: optional so the 15 test call-sites that construct EquipmentManager
    // directly keep compiling; DI supplies it in the running app. When present, the
    // selected filter wheel is wrapped in EffectiveFilterWheel so the rig's saved
    // filter names overlay the driver's for every consumer.
    private readonly ProfileService? _profiles;

    public EquipmentManager(IndiClient indiClient, ILogger<EquipmentManager> logger,
                            AlpacaDiscoveryCache alpacaCache, SimGearService simGear,
                            ProfileService? profiles = null) {
        _indiClient = indiClient;
        _logger = logger;
        _alpacaCache = alpacaCache;
        _simGear = simGear;
        _profiles = profiles;
        _indiClient.DeviceFound += OnDeviceFound;
        CameraClaims.HolderOf = name => IndiCameraHolding(_indiClient, name);
    }

    /// <summary>The connected INDI camera device that is the camera a native
    /// SDK knows as <paramref name="nativeName"/>, or null.</summary>
    internal static string? IndiCameraHolding(IndiClient indi, string nativeName) {
        foreach (var device in indi.GetDeviceNames()) {
            if (!CameraClaims.SameModel(device, nativeName)) continue;
            if (indi.GetProperty(device, "CCD_EXPOSURE") == null) continue;
            if (indi.GetSwitch(device, "CONNECTION", "CONNECT")) return device;
        }
        return null;
    }

    public IEnumerable<string> GetDeviceNames() => _indiClient.GetDeviceNames();

    /// <summary>INDI devices that may be bound to the rotator slot.</summary>
    public IEnumerable<string> GetIndiRotatorNames()
        => GetDeviceNames().Where(n => IndiRotator.NotARotator(_indiClient, n) == null);

    /// <summary>Legacy entry-point, assumes the INDI driver. Kept
    /// for backwards compatibility with the existing capture-endpoint
    /// route <c>POST /api/camera/select/{deviceName}</c>.</summary>
    public ICamera SelectCamera(string deviceName)
        => SelectCamera("indi", deviceName);

    /// <summary>Select a camera by driver kind + driver-specific
    /// device id. INDI cameras are addressed by INDI device name;
    /// Alpaca cameras are addressed by <c>host:port:devnum</c>;
    /// vendor SDK cameras (Canon/Nikon/Sony) are addressed by the
    /// serial number reported by the SDK enumeration call.</summary>
    public ICamera SelectCamera(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        var previousCamera = Camera;
        Camera = CreateCamera(driver, deviceId);
        ReleaseReplacedDevice(previousCamera);
        CameraDriver = driver;
        CameraDeviceId = deviceId;
        // Defensive: if this device was previously the guide camera its
        // CCD_EXPOSURE writes were demoted to Debug — the imaging camera's
        // frame requests should log normally again.
        if (driver == "indi") _indiClient.SetQuietGuideLogging(deviceId, false);
        _logger.LogInformation("Camera selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return Camera;
    }

    /// <summary>Construct an <see cref="ICamera"/> for the given driver kind
    /// without binding it to the imaging slot. Shared by
    /// <see cref="SelectCamera(string,string)"/> and
    /// <see cref="SelectGuideCamera"/> so both paths instantiate every
    /// backend identically. Caller normalises <paramref name="driver"/>.</summary>
    private ICamera CreateCamera(string driver, string deviceId) {
        return driver switch {
            "indi" => new IndiCamera(_indiClient, deviceId),
            "canon-edsdk" => CreateCanonCamera(deviceId),
            "nikon-sdk"   => CreateNikonCamera(deviceId),
            "sony-sdk"    => new NINA.Camera.SonySdk.SonySdkCamera(deviceId),
            "svbony-sdk"  => CreateSvbonyCamera(deviceId),
            "zwo-sdk"     => CreateZwoCamera(deviceId),
            "playerone-sdk" => CreatePlayerOneCamera(deviceId),
            "qhy-sdk"       => CreateQhyCamera(deviceId),
            "touptek-sdk"   => CreateToupTekCamera(deviceId),
            "altair-sdk"    => CreateAltairCamera(deviceId),
            "ascom-com"   => CreateAscomCamera(deviceId),
            "alpaca"      => AlpacaCamera.FromDeviceId(deviceId),
            "sim"         => new SimGuideCamera(_simGear),
            _ => throw new NotSupportedException(
                $"Camera driver '{driver}' is not implemented yet. " +
                "Use 'indi', 'alpaca', or install the matching vendor SDK."),
        };
    }

    /// <summary>Currently-selected guide camera for the native autoguider.
    /// Separate slot from <see cref="Camera"/> so a rig can run native
    /// guiding on its own dedicated guide cam while the imaging cam shoots
    /// lights. Null when no guide camera is bound. PHD2-driven rigs leave
    /// this unused (PHD2 owns its own guide camera).</summary>
    public ICamera? GuideCamera { get; private set; }

    /// <summary>Driver kind bound to <see cref="GuideCamera"/>. Mirrors
    /// <c>EquipmentProfile.GuideCameraDriver</c>. Null when unset.</summary>
    public string? GuideCameraDriver { get; private set; }

    /// <summary>Driver-specific device id the <see cref="GuideCamera"/> was
    /// selected with. Tracked for the same vendor-SDK rescan guard as
    /// <see cref="CameraDeviceId"/>. Null when no guide camera is selected.</summary>
    public string? GuideCameraDeviceId { get; private set; }

    /// <summary>Select the native guider's guide camera. Reuses
    /// <see cref="CreateCamera"/> so the full backend matrix is available.
    /// Rejects selecting the same device the imaging camera is bound to only
    /// when the imaging camera is actually connected, so a single sensor isn't
    /// driven from two loops at once. When the imaging camera is disconnected
    /// the device is free, allowing e.g. a single CCD Simulator to be used for
    /// both during testing.</summary>
    public ICamera SelectGuideCamera(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        if (Camera != null && Camera.IsConnected && CameraDriver == driver &&
            string.Equals(Camera.DeviceName, deviceId, StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidOperationException(
                "Guide camera must differ from the imaging camera while it is connected. "
                + "Disconnect the imaging camera first to share one device.");
        }
        // Guide-cam frame requests fire every ~1-3 s all night; demote the
        // INDI CCD_EXPOSURE write log for THIS device to Debug so it stops
        // drowning the LOG panel. Un-quiet the previous guide device first
        // so a swapped camera goes back to normal logging.
        if (GuideCameraDriver == "indi" && !string.IsNullOrEmpty(GuideCameraDeviceId))
            _indiClient.SetQuietGuideLogging(GuideCameraDeviceId, false);
        var previousGuideCamera = GuideCamera;
        GuideCamera = CreateCamera(driver, deviceId);
        ReleaseReplacedDevice(previousGuideCamera);
        GuideCameraDriver = driver;
        GuideCameraDeviceId = deviceId;
        if (driver == "indi") _indiClient.SetQuietGuideLogging(deviceId, true);
        _logger.LogInformation("Guide camera selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return GuideCamera;
    }

    /// <summary>Currently-selected auxiliary (second) imaging camera. Rides the
    /// same mount with different optics; captures on its own cadence and only
    /// saves frames. Separate slot from <see cref="Camera"/> and
    /// <see cref="GuideCamera"/>. Null when no aux camera is bound.</summary>
    public ICamera? AuxCamera { get; private set; }

    /// <summary>Driver kind bound to <see cref="AuxCamera"/>. Mirrors
    /// <c>EquipmentProfile.AuxCameraDriver</c>. Null when unset.</summary>
    public string? AuxCameraDriver { get; private set; }

    /// <summary>Driver-specific device id the <see cref="AuxCamera"/> was
    /// selected with (same vendor-SDK rescan-guard role as
    /// <see cref="CameraDeviceId"/>). Null when no aux camera is selected.</summary>
    public string? AuxCameraDeviceId { get; private set; }

    /// <summary>Select the auxiliary camera. Reuses <see cref="CreateCamera"/>
    /// so the full backend matrix is available. Rejects sharing the connected
    /// imaging camera's device (same rule as <see cref="SelectGuideCamera"/>).</summary>
    public ICamera SelectAuxCamera(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        if (Camera != null && Camera.IsConnected && CameraDriver == driver &&
            string.Equals(Camera.DeviceName, deviceId, StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidOperationException(
                "Aux camera must differ from the imaging camera while it is connected.");
        }
        var previousAuxCamera = AuxCamera;
        AuxCamera = CreateCamera(driver, deviceId);
        ReleaseReplacedDevice(previousAuxCamera);
        AuxCameraDriver = driver;
        AuxCameraDeviceId = deviceId;
        _logger.LogInformation("Aux camera selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return AuxCamera;
    }

    // ----- STAGE2: additional imaging cameras (main=0, aux=1, extras=2+) -----
    // Runtime counterpart of EquipmentProfile.ExtraImagers. The main and aux
    // slots keep their dedicated properties above; new imagers live in this list
    // and are addressed by an imager index so N-camera code stays uniform.

    private sealed class ImagerSlot {
        public ICamera? Camera;
        public string? Driver;
        public string? DeviceId;
        // Each imaging train can carry its own focuser + filter wheel.
        public IFocuser? Focuser;
        public string? FocuserDriver;
        public IFilterWheel? FilterWheel;
        public string? FilterWheelDriver;
    }
    private readonly List<ImagerSlot> _extraImagers = new();

    /// <summary>Number of extra imaging cameras bound beyond the main+aux pair.</summary>
    public int ExtraImagerCount => _extraImagers.Count;

    /// <summary>The imaging camera at slot <paramref name="index"/>: 0 = main
    /// <see cref="Camera"/>, 1 = <see cref="AuxCamera"/>, 2+ = an extra imager.
    /// Null when nothing is bound to that slot.</summary>
    public ICamera? GetImager(int index) {
        if (index <= 0) return Camera;
        if (index == 1) return AuxCamera;
        var i = index - 2;
        return i >= 0 && i < _extraImagers.Count ? _extraImagers[i].Camera : null;
    }

    /// <summary>Select the imaging camera for slot <paramref name="index"/>.
    /// Slots 0 and 1 delegate to <see cref="SelectCamera(string,string)"/> and
    /// <see cref="SelectAuxCamera"/> so their existing behavior is preserved;
    /// 2+ bind an extra imager (growing the list). Rejects sharing the connected
    /// main camera's device, same rule as the aux slot.</summary>
    public ICamera SelectImager(int index, string driver, string deviceId) {
        if (index <= 0) return SelectCamera(driver, deviceId);
        if (index == 1) return SelectAuxCamera(driver, deviceId);
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        if (Camera != null && Camera.IsConnected && CameraDriver == driver &&
            string.Equals(Camera.DeviceName, deviceId, StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidOperationException(
                "An imaging camera must differ from the main camera while it is connected.");
        }
        var i = index - 2;
        while (_extraImagers.Count <= i) _extraImagers.Add(new ImagerSlot());
        var slot = _extraImagers[i];
        var previous = slot.Camera;
        slot.Camera = CreateCamera(driver, deviceId);
        ReleaseReplacedDevice(previous);
        slot.Driver = driver;
        slot.DeviceId = deviceId;
        _logger.LogInformation("Imager {Index} selected: driver={Driver}, id={DeviceId}", index, driver, deviceId);
        return slot.Camera!;
    }

    /// <summary>Ordered runtime view over every imaging-camera slot: main (0),
    /// aux (1), then extras. Roles match <c>EquipmentProfile.Imagers</c>
    /// ("main"/"aux"/"imager-N") and double as the DitherBarrier participant ids.</summary>
    public IReadOnlyList<ImagerSlotInfo> EnumerateImagers() {
        var list = new List<ImagerSlotInfo> {
            new(0, "main", Camera, CameraDriver, CameraDeviceId),
            new(1, "aux", AuxCamera, AuxCameraDriver, AuxCameraDeviceId),
        };
        for (int i = 0; i < _extraImagers.Count; i++) {
            var s = _extraImagers[i];
            list.Add(new(i + 2, $"imager-{i + 3}", s.Camera, s.Driver, s.DeviceId));
        }
        return list;
    }

    /// <summary>Focuser bound to imager slot <paramref name="index"/>: 0 = main
    /// <see cref="Focuser"/>, 1 = <see cref="AuxFocuser"/>, 2+ = an extra
    /// imager's focuser. Null when none is bound.</summary>
    public IFocuser? GetImagerFocuser(int index) {
        if (index <= 0) return Focuser;
        if (index == 1) return AuxFocuser;
        var i = index - 2;
        return i >= 0 && i < _extraImagers.Count ? _extraImagers[i].Focuser : null;
    }

    /// <summary>Bind a focuser to imager slot <paramref name="index"/>. Slots 0/1
    /// delegate to the main/aux focuser selectors; 2+ bind an extra imager's
    /// focuser (growing the list).</summary>
    public IFocuser SelectImagerFocuser(int index, string driver, string deviceId) {
        if (index <= 0) return SelectFocuser(driver, deviceId);
        if (index == 1) return SelectAuxFocuser(driver, deviceId);
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        var i = index - 2;
        while (_extraImagers.Count <= i) _extraImagers.Add(new ImagerSlot());
        var slot = _extraImagers[i];
        var previous = slot.Focuser;
        slot.Focuser = CreateFocuser(driver, deviceId);
        ReleaseReplacedDevice(previous);
        slot.FocuserDriver = driver;
        _logger.LogInformation("Imager {Index} focuser selected: driver={Driver}, id={DeviceId}", index, driver, deviceId);
        return slot.Focuser;
    }

    /// <summary>Filter wheel bound to imager slot <paramref name="index"/>:
    /// 0 = main <see cref="FilterWheel"/>, 2+ = an extra imager's wheel. Null
    /// when none. (The aux slot has no filter wheel yet — today the aux is
    /// filter-less.)</summary>
    public IFilterWheel? GetImagerFilterWheel(int index) {
        if (index <= 0) return FilterWheel;
        var i = index - 2;
        return i >= 0 && i < _extraImagers.Count ? _extraImagers[i].FilterWheel : null;
    }

    /// <summary>Bind a filter wheel to imager slot <paramref name="index"/>.
    /// Slot 0 delegates to the main <see cref="SelectFilterWheel(string,string)"/>
    /// (applying the rig's saved filter names); 2+ bind an extra imager's wheel
    /// with the raw adapter.</summary>
    public IFilterWheel SelectImagerFilterWheel(int index, string driver, string deviceId) {
        if (index <= 0) return SelectFilterWheel(driver, deviceId);
        if (index == 1)
            throw new NotSupportedException(
                "The aux camera has no filter wheel slot yet; use the main camera or an extra imager.");
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        var i = index - 2;
        while (_extraImagers.Count <= i) _extraImagers.Add(new ImagerSlot());
        var slot = _extraImagers[i];
        var previous = slot.FilterWheel;
        slot.FilterWheel = CreateFilterWheelAdapter(driver, deviceId);
        ReleaseReplacedDevice(previous);
        slot.FilterWheelDriver = driver;
        _logger.LogInformation("Imager {Index} filter wheel selected: driver={Driver}, id={DeviceId}", index, driver, deviceId);
        return slot.FilterWheel;
    }

    /// <summary>Remove the extra imager at slot <paramref name="index"/> (2+):
    /// drop the slot and dispose its camera/focuser/filter wheel. Higher slots
    /// shift down by one, so the caller must remove the matching config entry
    /// (<c>ExtraImagers[index-2]</c>) in the same operation to keep the runtime
    /// list and the persisted config index-aligned. Callers should disconnect the
    /// devices first (this only releases them). No-op for an out-of-range slot.</summary>
    public void RemoveImager(int index) {
        if (index < 2)
            throw new InvalidOperationException("Only extra imagers (index >= 2) can be removed.");
        var i = index - 2;
        if (i < 0 || i >= _extraImagers.Count) return;
        var slot = _extraImagers[i];
        // Remove from the list BEFORE releasing so the ReleaseReplacedDevice
        // "still referenced by a slot" guard lets these actually dispose.
        _extraImagers.RemoveAt(i);
        ReleaseReplacedDevice(slot.Camera);
        ReleaseReplacedDevice(slot.Focuser);
        ReleaseReplacedDevice(slot.FilterWheel);
        _logger.LogInformation("Imager {Index} removed", index);
    }

    private static ICamera CreateCanonCamera(string deviceId) {
        if (!OperatingSystem.IsWindows()) {
            throw new NotSupportedException(
                "Canon EDSDK only runs on Windows. On Linux, use the INDI " +
                "gphoto driver instead, see docs/dslr-linux.md.");
        }
        return new NINA.Camera.CanonEdsdk.CanonEdsdkCamera(deviceId);
    }

    private static ICamera CreateNikonCamera(string deviceId) {
        if (!OperatingSystem.IsWindows()) {
            throw new NotSupportedException(
                "Nikon SDK only runs on Windows. On Linux, use the INDI " +
                "gphoto driver instead, see docs/dslr-linux.md.");
        }
        return new NINA.Camera.NikonSdk.NikonSdkCamera(deviceId);
    }

    /// <summary>ASCOM Camera (ICameraV3) over native COM. Windows-only,
    /// requires the ASCOM Platform installed on the host. Lets Polaris
    /// reach ASCOM hardware without routing through ASCOM Remote or
    /// the Alpaca Omni Simulator.</summary>
    private static ICamera CreateAscomCamera(string progId) {
        if (!OperatingSystem.IsWindows()) {
            throw new NotSupportedException(
                "ASCOM COM drivers only run on Windows. On Linux / macOS, " +
                "use 'indi' or 'alpaca' instead.");
        }
        return new NINA.Ascom.Com.AscomComCamera(progId);
    }

    /// <summary>SVBony camera over the native USB SDK (libSVBCameraSDK).
    /// Cross-platform (Linux arm64/x64 + Windows x64); the native lib is
    /// bundled in the per-RID app output. Bypasses INDI for high-fps video.</summary>
    private static ICamera CreateSvbonyCamera(string deviceId) {
        try {
            return new NINA.Camera.SvbonySdk.SvbonySdkCamera(deviceId);
        } catch (DllNotFoundException ex) {
            throw new NotSupportedException(
                "SVBony SDK native library not found for this platform/arch. " +
                "Reinstall the Polaris package, or use the INDI driver instead.", ex);
        }
    }

    /// <summary>ZWO ASI camera over the native ASICamera2 SDK. Cross-
    /// platform; native lib bundled per-RID. The high-fps path for ZWO
    /// planetary cameras.</summary>
    private static ICamera CreateZwoCamera(string deviceId) {
        try {
            return new NINA.Camera.ZwoSdk.AsiSdkCamera(deviceId);
        } catch (DllNotFoundException ex) {
            throw new NotSupportedException(
                "ZWO ASI SDK native library not found for this platform/arch. " +
                "Reinstall the Polaris package, or use the INDI driver instead.", ex);
        }
    }

    /// <summary>PlayerOne camera over the native PlayerOneCamera SDK. Cross-
    /// platform (Linux arm64/arm32/x64/x86 + Windows x64); native lib bundled
    /// per-RID. The high-fps path for PlayerOne planetary cameras.</summary>
    private static ICamera CreatePlayerOneCamera(string deviceId) {
        try {
            return new NINA.Camera.PlayerOneSdk.PlayerOneSdkCamera(deviceId);
        } catch (DllNotFoundException ex) {
            throw new NotSupportedException(
                "PlayerOne SDK native library not found for this platform/arch. " +
                "Reinstall the Polaris package, or use the INDI driver instead.", ex);
        }
    }

    /// <summary>QHY camera over the native QHYCCD SDK. Nothing is bundled:
    /// Linux takes libqhyccd from the INDI libqhy package, Windows takes
    /// qhyccd.dll from the QHYCCD driver installer. Still capture only, no
    /// native video stream yet.</summary>
    private static ICamera CreateQhyCamera(string deviceId) {
        try {
            return new NINA.Camera.QhySdk.QhySdkCamera(deviceId);
        } catch (DllNotFoundException ex) {
            throw new NotSupportedException(
                "QHYCCD SDK native library not found. On Linux install the libqhy " +
                "package; on Windows install the QHYCCD driver package (AllInOne). " +
                "Or use the INDI driver instead.", ex);
        }
    }

    /// <summary>ToupTek camera over the native toupcam SDK. Cross-platform
    /// (Linux arm64/x64 + Windows x64); native lib bundled per-RID. The
    /// high-fps path for ToupTek planetary cameras.</summary>
    private static ICamera CreateToupTekCamera(string deviceId) {
        try {
            return new NINA.Camera.ToupTekSdk.ToupTekSdkCamera(deviceId);
        } catch (DllNotFoundException ex) {
            throw new NotSupportedException(
                "ToupTek SDK native library not found for this platform/arch. " +
                "Reinstall the Polaris package, or use the INDI driver instead.", ex);
        }
    }

    /// <summary>Altair camera over the native altaircam SDK (a ToupTek-family
    /// OEM rebrand: same API, different prefix/lib). Cross-platform (Linux
    /// arm64/x64 + Windows x64); native lib bundled per-RID. High-fps path for
    /// Altair planetary cameras.</summary>
    private static ICamera CreateAltairCamera(string deviceId) {
        try {
            return new NINA.Camera.AltairSdk.AltairSdkCamera(deviceId);
        } catch (DllNotFoundException ex) {
            throw new NotSupportedException(
                "Altair SDK native library not found for this platform/arch. " +
                "Reinstall the Polaris package, or use the INDI driver instead.", ex);
        }
    }

    /// <summary>List of camera driver kinds the host can offer. Always
    /// includes <c>indi</c>; vendor SDK drivers are listed only when
    /// the matching native dependency is present on the current OS.</summary>
    public IReadOnlyList<CameraDriverInfo> GetAvailableCameraDrivers() {
        var alpacaCount = _alpacaCache.ByType("Camera").Count;
        var list = new List<CameraDriverInfo> {
            new("indi", "INDI", Available: true,
                Description: "Standard astronomy cameras via INDI server."),
            new("alpaca", "Alpaca (ASCOM)", Available: alpacaCount > 0,
                Description: alpacaCount > 0
                    ? $"ASCOM-over-HTTP cameras. {alpacaCount} discovered."
                    : "Run Alpaca Discover in RIGS first to populate this list."),
            new("sim", "Simulator", Available: true,
                Description: "Built-in synthetic guide camera (PHD2-style star field with periodic error, drift, seeing). Pair with the Simulator mount to test the native guider offline."),
        };
        if (OperatingSystem.IsWindows()) {
            // Direct ASCOM Platform COM-interop. Available iff the
            // ASCOM Platform is installed AND at least one Camera
            // driver is registered. No native dependency to download
            // beyond ASCOM Platform itself.
            var ascomCount = ProbeAscomDriverCount(
                NINA.Ascom.Com.AscomComRegistry.DeviceType.Camera);
            list.Add(new("ascom-com", "ASCOM (COM, direct)",
                Available: ascomCount > 0,
                Description: ascomCount > 0
                    ? $"Direct COM-interop, no ASCOM Remote in the way. {ascomCount} driver(s) registered."
                    : "Install the ASCOM Platform + a camera driver from https://ascom-standards.org/"));
            // Canon EDSDK + Nikon MAID/Imaging SDKs are Windows-only.
            // Probe each so the UI can show a green check when the
            // native DLLs are reachable on the search path or a
            // "download" banner when they aren't.
            list.Add(new("canon-edsdk", "Canon EOS (EDSDK)",
                Available: NINA.Camera.CanonEdsdk.CanonEdsdkRegistry.IsAvailable,
                Description: "Canon DSLR / mirrorless. Requires EDSDK DLLs."));
            list.Add(new("nikon-sdk", "Nikon (MAID SDK)",
                Available: NINA.Camera.NikonSdk.NikonSdkRegistry.IsAvailable,
                Description: "Nikon DSLR / Z mirrorless. Skeleton driver, " +
                    "see docs/dslr-windows-nikon.md to wire up the actual SDK."));
        }
        // Sony Camera Remote SDK ships native binaries for both
        // Windows and Linux, so it shows up on every OS, including
        // Raspberry Pi via the SDK's linux-arm64 build.
        list.Add(new("sony-sdk", "Sony α series",
            Available: NINA.Camera.SonySdk.SonySdkRegistry.IsAvailable,
            Description: "Sony α series. Skeleton driver, see " +
                "docs/dslr-windows-sony.md (two complementary paths: " +
                "Wi-Fi Camera Remote API for older bodies, USB SCRSDK " +
                "v2.x for current bodies)."));
        // SVBony native USB SDK. Cross-platform (Linux arm64/x64 + Windows
        // x64); bypasses INDI for high-fps planetary video. Available when
        // the bundled native lib loads on this host/arch.
        var svbAvailable = NINA.Camera.SvbonySdk.SvbonyRegistry.IsAvailable;
        // When the SDK is held back deliberately, say so here rather than
        // letting the driver disappear with no explanation. The one reason
        // that exists is a missing libusb, and the SDK would take the whole
        // server down rather than fail politely, so being absent is the
        // correct outcome and the operator still deserves the sentence.
        var svbWhy = NINA.Camera.SvbonySdk.SvbonyRegistry.UnavailableReason;
        list.Add(new("svbony-sdk", "SVBony (SDK, native)",
            Available: svbAvailable,
            Description: svbWhy != null
                ? "SVBony cameras via the native USB SDK. Unavailable: " + svbWhy
                : "SVBony cameras via the native USB SDK. Direct, " +
                  "low-overhead path for high-fps video (bypasses INDI)."));
        // ZWO ASI native USB SDK. Cross-platform; the high-fps path for ZWO
        // planetary cameras (ASI462/678 etc).
        list.Add(new("zwo-sdk", "ZWO ASI (SDK, native)",
            Available: NINA.Camera.ZwoSdk.ZwoRegistry.IsAvailable,
            Description: "ZWO ASI cameras via the native ASICamera2 SDK. " +
                "Direct, low-overhead path for high-fps video (bypasses INDI)."));
        // PlayerOne native USB SDK. Cross-platform (Linux arm64/arm32/x64/x86
        // + Windows x64); the high-fps path for PlayerOne planetary cameras.
        list.Add(new("playerone-sdk", "PlayerOne (SDK, native)",
            Available: NINA.Camera.PlayerOneSdk.PlayerOneRegistry.IsAvailable,
            Description: "PlayerOne cameras via the native PlayerOneCamera SDK. " +
                "Direct, low-overhead path for high-fps video (bypasses INDI)."));
        // QHYCCD native SDK. Not bundled: libqhy (Linux) or the QHYCCD driver
        // installer (Windows) provides it. Stills only for now.
        var qhyAvailable = NINA.Camera.QhySdk.QhyRegistry.IsAvailable;
        var qhyVersion = NINA.Camera.QhySdk.QhyRegistry.SdkVersion;
        list.Add(new("qhy-sdk", "QHY (SDK, native)",
            Available: qhyAvailable,
            Description: "QHY cameras via the native QHYCCD SDK" +
                (qhyAvailable && qhyVersion != null ? $" ({qhyVersion})" : "") +
                ". Direct still capture with cooling (bypasses INDI); no native video stream yet. " +
                "Needs the libqhy package on Linux or the QHYCCD driver installer on Windows.",
            Quarantined: NINA.Camera.QhySdk.QhyRegistry.QuarantineReason));
        // ToupTek native SDK. Cross-platform (Linux arm64/x64 + Windows x64);
        // the high-fps path for ToupTek planetary cameras.
        list.Add(new("touptek-sdk", "ToupTek (SDK, native)",
            Available: NINA.Camera.ToupTekSdk.ToupTekRegistry.IsAvailable,
            Description: "ToupTek cameras via the native toupcam SDK. " +
                "Direct, low-overhead path for high-fps video (bypasses INDI).",
            Quarantined: NINA.Camera.ToupTekSdk.ToupTekRegistry.QuarantineReason));
        // Altair native SDK (ToupTek-family OEM rebrand). Same cross-platform
        // coverage; high-fps path for Altair planetary cameras.
        list.Add(new("altair-sdk", "Altair (SDK, native)",
            Available: NINA.Camera.AltairSdk.AltairRegistry.IsAvailable,
            Description: "Altair cameras via the native altaircam SDK. " +
                "Direct, low-overhead path for high-fps video (bypasses INDI)."));
        return list;
    }

    /// <summary>Enumerate available cameras for a given driver kind.
    /// Returns INDI device names for INDI; vendor-specific discovery
    /// for the SDK drivers; empty list when the driver isn't
    /// supported on the current platform.</summary>
    public IReadOnlyList<DiscoveredCamera> GetDiscoveredCamerasFor(string driver) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        var found = DiscoverCameras(driver);
        // A full scan is the truth about what is plugged in: it replaces the
        // memory, so a camera unplugged since drops out of the list.
        if (RemembersSeenCameras(driver) && found.All(c => c.Detail != "connected"))
            _seenCameras[driver] = new(found.Where(c => !string.IsNullOrEmpty(c.Id))
                .GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First()), StringComparer.Ordinal);
        return found;
    }

    // ---- Cameras seen by a vendor-SDK scan ----
    //
    // A vendor SDK is not rescanned while one of its cameras is open (the
    // rescan resets the open handle, see DiscoverCameras). The live-only
    // answer that guard gave listed the connected camera and nothing else, so
    // with the guide camera connected the main camera picker offered only the
    // guide camera, and the way out was to disconnect it and switch drivers
    // back and forth (field report, two SVBony cameras). The cameras the last
    // full scan found are kept per driver and listed with the live ones.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,
        System.Collections.Concurrent.ConcurrentDictionary<string, DiscoveredCamera>> _seenCameras = new();

    internal static bool RemembersSeenCameras(string driver) =>
        driver is not ("indi" or "alpaca" or "sim" or "zwo-sdk" or "ascom-com");

    internal void RememberSeen(string driver, IEnumerable<DiscoveredCamera> cams) {
        var map = _seenCameras.GetOrAdd(driver, _ => new(StringComparer.Ordinal));
        foreach (var c in cams) if (!string.IsNullOrEmpty(c.Id)) map[c.Id] = c;
    }

    /// <summary>What to list while a camera of <paramref name="driver"/> is
    /// open and the bus cannot be rescanned: the live cameras, every camera
    /// the last scan found, and the cameras this rig has saved for that
    /// driver, so the other picker still offers its camera.</summary>
    internal List<DiscoveredCamera> KnownCameras(string driver, List<DiscoveredCamera> live,
                                                 IEnumerable<string?> savedIds) {
        var list = new List<DiscoveredCamera>(live);
        bool Has(string id) => list.Any(c => string.Equals(c.Id, id, StringComparison.Ordinal));
        if (_seenCameras.TryGetValue(driver, out var seen))
            foreach (var c in seen.Values.OrderBy(c => c.Model, StringComparer.OrdinalIgnoreCase))
                if (!Has(c.Id)) list.Add(c);
        foreach (var id in savedIds)
            if (!string.IsNullOrEmpty(id) && !Has(id))
                list.Add(new DiscoveredCamera(id!, id!, "saved on this rig"));
        return list;
    }

    private IReadOnlyList<DiscoveredCamera> DiscoverCameras(string driver) {
        if (driver == "indi") {
            return GetDeviceNames()
                .Select(n => new DiscoveredCamera(n, n, n))
                .ToList();
        }
        if (driver == "sim") {
            return new List<DiscoveredCamera> {
                new("sim", "Simulator", "Built-in synthetic guide camera"),
            };
        }
        // Vendor-SDK rescan guard. SVBony/ASI-class SDKs re-enumerate the USB
        // bus on the "get number of connected cameras" call, which resets an
        // already-open device handle and silently disconnects the live camera.
        // The RIGS tab fires this discovery on every page load (to populate the
        // saved selection in the dropdown), so without this guard a refresh-
        // while-connected kicks the camera offline. When a camera of the
        // requested driver is already connected (imaging and/or guide slot),
        // skip the rescan and return those live cameras using the id each was
        // selected with, so the dropdown's :selected match and the saved rig
        // selection still line up. INDI/Alpaca/sim don't open a USB handle, so
        // they fall through to their normal (non-destructive) discovery.
        //
        // ascom-com is EXCLUDED too: its discovery reads the Windows registry
        // (DiscoverAscomDrivers, no COM instantiation, no USB), so it is
        // non-destructive. Leaving it in the guard meant that with the MAIN
        // camera connected as a COM driver, every COM discovery — including the
        // aux and extra-imager cards — short-circuited to only that one
        // connected camera instead of the full registered-driver list, so a
        // second imager could not pick a different ASCOM COM camera. The
        // connected camera still appears via the registry, so its saved
        // selection still lines up.
        //
        // ZWO is excluded as well: its SDK hides every other camera while one is
        // open, so a live-only answer here would show the guide picker nothing
        // but the imaging camera. ZwoDiscovery keeps a union of everything this
        // process has seen; the live ones are overlaid below.
        if (driver != "indi" && driver != "alpaca" && driver != "sim" && driver != "ascom-com" && driver != "zwo-sdk") {
            var live = new List<DiscoveredCamera>();
            if (Camera != null && Camera.IsConnected && CameraDriver == driver
                && !string.IsNullOrEmpty(CameraDeviceId)) {
                live.Add(new(CameraDeviceId, Camera.DeviceName, "connected"));
            }
            if (GuideCamera != null && GuideCamera.IsConnected && GuideCameraDriver == driver
                && !string.IsNullOrEmpty(GuideCameraDeviceId)
                && !live.Any(c => c.Id == GuideCameraDeviceId)) {
                live.Add(new(GuideCameraDeviceId, GuideCamera.DeviceName, "connected"));
            }
            if (AuxCamera != null && AuxCamera.IsConnected && AuxCameraDriver == driver
                && !string.IsNullOrEmpty(AuxCameraDeviceId)
                && !live.Any(c => c.Id == AuxCameraDeviceId)) {
                live.Add(new(AuxCameraDeviceId, AuxCamera.DeviceName, "connected"));
            }
            if (live.Count > 0) {
                RememberSeen(driver, live);
                var rig = _profiles?.ActiveEquipmentProfile;
                var saved = new List<string?>();
                if (rig != null) {
                    if (rig.CameraDriver == driver) saved.Add(rig.Camera);
                    if (rig.GuideCameraDriver == driver) saved.Add(rig.GuideCamera);
                    if (rig.AuxCameraDriver == driver) saved.Add(rig.AuxCamera);
                }
                return KnownCameras(driver, live, saved);
            }
        }
        if (driver == "canon-edsdk" && OperatingSystem.IsWindows()) {
            try {
                return EnumerateCanonCameras();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Canon EDSDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "nikon-sdk" && OperatingSystem.IsWindows()) {
            try {
                return EnumerateNikonCameras();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Nikon SDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "sony-sdk") {
            try {
                return NINA.Camera.SonySdk.SonySdkDiscovery.Enumerate()
                    .Select(e => new DiscoveredCamera(e.Id, e.Model, e.PortName))
                    .ToList();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Sony SDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "svbony-sdk") {
            try {
                return NINA.Camera.SvbonySdk.SvbonyDiscovery.Enumerate()
                    .Select(e => new DiscoveredCamera(e.Id, e.Model, e.Sn))
                    .ToList();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "SVBony SDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "zwo-sdk") {
            try {
                // A camera the SDK cannot see right now is still listed, with
                // the reason in the detail line. It is masked because this
                // process already holds another ZWO open, and the operator has
                // to be told that rather than handed a short list: the guide
                // picker came up without the second camera and no explanation
                // at all (field, 2026-08-13). See ZwoDiscovery for the measurement.
                var liveIds = new Dictionary<string, string>(StringComparer.Ordinal);
                if (Camera is { IsConnected: true } && CameraDriver == driver && !string.IsNullOrEmpty(CameraDeviceId))
                    liveIds[CameraDeviceId] = Camera.DeviceName;
                if (GuideCamera is { IsConnected: true } && GuideCameraDriver == driver && !string.IsNullOrEmpty(GuideCameraDeviceId))
                    liveIds.TryAdd(GuideCameraDeviceId, GuideCamera.DeviceName);
                if (AuxCamera is { IsConnected: true } && AuxCameraDriver == driver && !string.IsNullOrEmpty(AuxCameraDeviceId))
                    liveIds.TryAdd(AuxCameraDeviceId, AuxCamera.DeviceName);
                foreach (var kv in liveIds) NINA.Camera.ZwoSdk.ZwoDiscovery.Remember(kv.Key, kv.Value);
                // The rig's saved ZWO cameras too, so the other picker offers its
                // camera even when this process has not seen it on a full scan.
                var zwoRig = _profiles?.ActiveEquipmentProfile;
                if (zwoRig != null) {
                    if (zwoRig.CameraDriver == driver) NINA.Camera.ZwoSdk.ZwoDiscovery.Remember(zwoRig.Camera ?? "", null);
                    if (zwoRig.GuideCameraDriver == driver) NINA.Camera.ZwoSdk.ZwoDiscovery.Remember(zwoRig.GuideCamera ?? "", null);
                    if (zwoRig.AuxCameraDriver == driver) NINA.Camera.ZwoSdk.ZwoDiscovery.Remember(zwoRig.AuxCamera ?? "", null);
                }
                return NINA.Camera.ZwoSdk.ZwoDiscovery.Enumerate()
                    .Select(e => new DiscoveredCamera(
                        e.Id, liveIds.TryGetValue(e.Id, out var liveName) ? liveName : e.Model,
                        liveIds.ContainsKey(e.Id) ? "connected"
                            : e.Present ? e.Info
                            : "hidden by the SDK while another ZWO camera is open"))
                    .ToList();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "ZWO SDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "playerone-sdk") {
            try {
                return NINA.Camera.PlayerOneSdk.PlayerOneDiscovery.Enumerate()
                    .Select(e => new DiscoveredCamera(e.Id, e.Model, e.Info))
                    .ToList();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "PlayerOne SDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "qhy-sdk") {
            try {
                return NINA.Camera.QhySdk.QhyDiscovery.Enumerate()
                    .Select(e => new DiscoveredCamera(e.Id, e.Model, e.Info))
                    .ToList();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "QHY SDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "touptek-sdk") {
            try {
                return NINA.Camera.ToupTekSdk.ToupTekDiscovery.Enumerate()
                    .Select(e => new DiscoveredCamera(e.Id, e.Model, e.Info))
                    .ToList();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "ToupTek SDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "altair-sdk") {
            try {
                return NINA.Camera.AltairSdk.AltairDiscovery.Enumerate()
                    .Select(e => new DiscoveredCamera(e.Id, e.Model, e.Info))
                    .ToList();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Altair SDK discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        if (driver == "ascom-com" && OperatingSystem.IsWindows()) {
            return DiscoverAscomDrivers(
                NINA.Ascom.Com.AscomComRegistry.DeviceType.Camera);
        }
        if (driver == "alpaca") {
            // Pulls from the cache populated by /api/alpaca/discover.
            // DeviceId is canonical host:port:devnum so SelectCamera(driver,
            // deviceId) can reconstruct an AlpacaCamera without re-discovering.
            return _alpacaCache.ByType("Camera")
                .Select(d => new DiscoveredCamera(d.DeviceId, d.DeviceName, d.ServerName))
                .ToList();
        }
        return Array.Empty<DiscoveredCamera>();
    }

    /// <summary>Mirror of <see cref="GetDiscoveredCamerasFor"/> for the
    /// mount / telescope dropdown. Same Alpaca cache fed by
    /// /api/alpaca/discover; INDI returns the INDI device list filtered
    /// by interface type would be ideal but the existing endpoints don't
    /// do that yet, so for now INDI/synscan/lx200 paths short-circuit to
    /// empty and the user types the device id manually.</summary>
    public IReadOnlyList<DiscoveredCamera> GetDiscoveredTelescopesFor(string driver) {
        driver = (driver ?? "").Trim().ToLowerInvariant();
        if (driver == "sim") {
            return new List<DiscoveredCamera> {
                new("sim", "Simulator", "Built-in simulated GEM mount"),
            };
        }
        if (driver == "alpaca") {
            return _alpacaCache.ByType("Telescope")
                .Select(d => new DiscoveredCamera(d.DeviceId, d.DeviceName, d.ServerName))
                .ToList();
        }
        if (driver == "ascom-com" && OperatingSystem.IsWindows()) {
            return DiscoverAscomDrivers(
                NINA.Ascom.Com.AscomComRegistry.DeviceType.Telescope);
        }
        return Array.Empty<DiscoveredCamera>();
    }

    public IReadOnlyList<DiscoveredCamera> GetDiscoveredFocusersFor(string driver) {
        driver = (driver ?? "").Trim().ToLowerInvariant();
        if (driver == "alpaca") {
            return _alpacaCache.ByType("Focuser")
                .Select(d => new DiscoveredCamera(d.DeviceId, d.DeviceName, d.ServerName))
                .ToList();
        }
        if (driver == "ascom-com" && OperatingSystem.IsWindows()) {
            return DiscoverAscomDrivers(
                NINA.Ascom.Com.AscomComRegistry.DeviceType.Focuser);
        }
        return Array.Empty<DiscoveredCamera>();
    }

    public IReadOnlyList<DiscoveredCamera> GetDiscoveredFilterWheelsFor(string driver) {
        driver = (driver ?? "").Trim().ToLowerInvariant();
        if (driver == "alpaca") {
            return _alpacaCache.ByType("FilterWheel")
                .Select(d => new DiscoveredCamera(d.DeviceId, d.DeviceName, d.ServerName))
                .ToList();
        }
        if (driver == "ascom-com" && OperatingSystem.IsWindows()) {
            return DiscoverAscomDrivers(
                NINA.Ascom.Com.AscomComRegistry.DeviceType.FilterWheel);
        }
        if (driver == "qhy-sdk") {
            try {
                return NINA.Camera.QhySdk.QhyDiscovery.EnumerateFilterWheels()
                    .Select(e => new DiscoveredCamera(e.Id, e.Model, e.Info))
                    .ToList();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "QHY SDK filter wheel discovery failed");
                return Array.Empty<DiscoveredCamera>();
            }
        }
        return Array.Empty<DiscoveredCamera>();
    }

    /// <summary>Alpaca rotators discovered by the shared RIGS discovery pass.</summary>
    public IReadOnlyList<DiscoveredCamera> GetDiscoveredRotatorsFor(string driver) {
        driver = (driver ?? "").Trim().ToLowerInvariant();
        return driver == "alpaca"
            ? _alpacaCache.ByType("Rotator")
                .Select(d => new DiscoveredCamera(d.DeviceId, d.DeviceName, d.ServerName))
                .ToList()
            : Array.Empty<DiscoveredCamera>();
    }

    public IReadOnlyList<DiscoveredCamera> GetDiscoveredSwitchesFor(string driver) {
        driver = (driver ?? "").Trim().ToLowerInvariant();
        if (driver == "alpaca") {
            return _alpacaCache.ByType("Switch")
                .Select(d => new DiscoveredCamera(d.DeviceId, d.DeviceName, d.ServerName))
                .ToList();
        }
        if (driver == "ascom-com" && OperatingSystem.IsWindows()) {
            return DiscoverAscomDrivers(
                NINA.Ascom.Com.AscomComRegistry.DeviceType.Switch);
        }
        return Array.Empty<DiscoveredCamera>();
    }

    /// <summary>Count of registered ASCOM drivers for a given device
    /// type. Used by the driver-catalogue endpoints to decide whether
    /// to advertise the "ascom-com" entry as available. Returns 0 on
    /// non-Windows hosts.</summary>
    private static int ProbeAscomDriverCount(NINA.Ascom.Com.AscomComRegistry.DeviceType type) {
        if (!OperatingSystem.IsWindows()) return 0;
        try { return EnumerateAscomDrivers(type).Count; } catch { return 0; }
    }

    /// <summary>The registered ASCOM drivers, projected onto the shared
    /// discovery shape. Its own method because the projection runs inside a
    /// lambda, and CA1416's flow analysis does not carry the caller's
    /// OperatingSystem.IsWindows() guard across that boundary: every caller
    /// below is guarded, so the attribute states what is already true rather
    /// than suppressing the rule.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyList<DiscoveredCamera> DiscoverAscomDrivers(
            NINA.Ascom.Com.AscomComRegistry.DeviceType type)
        => EnumerateAscomDrivers(type)
            .Select(d => new DiscoveredCamera(d.ProgId, d.Description, d.ProgId))
            .ToList();

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyList<NINA.Ascom.Com.AscomComRegistry.AscomDriver>
        EnumerateAscomDrivers(NINA.Ascom.Com.AscomComRegistry.DeviceType type)
        => NINA.Ascom.Com.AscomComRegistry.Enumerate(type);

    /// <summary>Windows-only inner helper so the platform analyzer
    /// is satisfied, the OS guard in the caller is implicit here via
    /// the attribute.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyList<DiscoveredCamera> EnumerateCanonCameras()
        => NINA.Camera.CanonEdsdk.CanonEdsdkDiscovery.Enumerate()
            .Select(e => new DiscoveredCamera(e.Id, e.Model, e.PortName))
            .ToList();

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyList<DiscoveredCamera> EnumerateNikonCameras()
        => NINA.Camera.NikonSdk.NikonSdkDiscovery.Enumerate()
            .Select(e => new DiscoveredCamera(e.Id, e.Model, e.PortName))
            .ToList();

    /// <summary>Legacy entry-point, assumes the INDI driver. Kept
    /// for backwards compatibility with the existing
    /// <c>POST /api/telescope/select/{deviceName}</c> route.</summary>
    public ITelescope SelectTelescope(string deviceName)
        => SelectTelescope("indi", deviceName);

    /// <summary>Select a mount by driver kind + driver-specific
    /// device id. INDI mounts are addressed by INDI device name;
    /// direct WiFi drivers (SynScan UDP, NexStar TCP, LX200 TCP)
    /// take a <c>host:port</c> string. Vendor SDK drivers are
    /// addressed by serial / id.</summary>
    public ITelescope SelectTelescope(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        Telescope = driver switch {
            "indi" => new IndiTelescope(_indiClient, deviceId),
            "synscan-wifi" => new NINA.Mount.SynScanWifi.SynScanWifiTelescope(deviceId),
            "ascom-com" => CreateAscomTelescope(deviceId),
            "alpaca" => AlpacaTelescope.FromDeviceId(deviceId),
            "sim" => new SimMount(_simGear),
            // NexStar TCP + LX200 TCP still pending, see
            // docs/mounts-wifi.md for the backlog.
            _ => throw new NotSupportedException(
                $"Mount driver '{driver}' is not implemented yet. " +
                "Use 'indi', 'alpaca', 'synscan-wifi', or 'ascom-com'."),
        };
        TelescopeDriver = driver;
        _logger.LogInformation("Telescope selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return Telescope;
    }

    /// <summary>Available mount drivers on this host. Always includes
    /// <c>indi</c>; the WiFi / Alpaca entries are advertised as
    /// "not installed" until their backend lands.</summary>
    public IReadOnlyList<CameraDriverInfo> GetAvailableMountDrivers() {
        // Reusing CameraDriverInfo here, the shape is identical
        // (id / name / available / description) and a separate
        // record would just be ceremony.
        var list = new List<CameraDriverInfo> {
            new("indi", "INDI", Available: true,
                Description: "Any mount the running INDI server exposes, covers most WiFi mounts via indi_skywatcherAltAzMount / indi_celestron_aux / indi_ioptron_v3 / indi_lx200gps."),
            new("alpaca", "Alpaca (ASCOM)",
                Available: _alpacaCache.ByType("Telescope").Count > 0,
                Description: _alpacaCache.ByType("Telescope").Count > 0
                    ? $"ASCOM-over-HTTP mounts. {_alpacaCache.ByType("Telescope").Count} discovered."
                    : "Run Alpaca Discover in RIGS first to populate this list."),
            new("synscan-wifi", "Sky-Watcher SynScan (Wi-Fi UDP)", Available: true,
                Description: "Direct UDP to the mount's own Wi-Fi (AZ-GTi, or the SynScan Wi-Fi adapter on EQ6-R Pro / EQ8-R Pro / AZ-EQ6), Sky-Watcher motor protocol on port 11880. Equatorial mode only: an AZ-GTi must be in EQ mode on a wedge. Disconnect the SynScan App first. Device id format: host[:port], defaults to 192.168.4.1:11880 (factory AP)."),
            new("sim", "Simulator", Available: true,
                Description: "Built-in simulated GEM mount with pulse-guide support. Pair with the Simulator camera to test the native guider offline."),
            new("nexstar-wifi", "Celestron NexStar (Wi-Fi TCP)", Available: false,
                Description: "Direct TCP to SkyPortal Wi-Fi accessory / StarSense Explorer Wi-Fi. Driver pending, see docs/mounts-wifi.md."),
            new("lx200-tcp", "Meade / LX200 (TCP)", Available: false,
                Description: "Direct TCP wrapping the LX200 serial protocol. Driver pending, see docs/mounts-wifi.md."),
        };
        if (OperatingSystem.IsWindows()) {
            var n = ProbeAscomDriverCount(NINA.Ascom.Com.AscomComRegistry.DeviceType.Telescope);
            list.Add(new("ascom-com", "ASCOM (COM, direct)",
                Available: n > 0,
                Description: n > 0
                    ? $"Direct COM-interop, no ASCOM Remote in the way. {n} driver(s) registered."
                    : "Install the ASCOM Platform + a telescope driver from https://ascom-standards.org/"));
        }
        return list;
    }

    /// <summary>List of registered ASCOM drivers for a device type.
    /// Used by the per-driver discovery endpoints. Empty on non-
    /// Windows hosts.</summary>
    public IReadOnlyList<DiscoveredCamera> GetAscomDrivers(
            NINA.Ascom.Com.AscomComRegistry.DeviceType type) {
        if (!OperatingSystem.IsWindows()) return Array.Empty<DiscoveredCamera>();
        try {
            return DiscoverAscomDrivers(type);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "ASCOM {Type} discovery failed", type);
            return Array.Empty<DiscoveredCamera>();
        }
    }

    private static ITelescope CreateAscomTelescope(string progId) {
        if (!OperatingSystem.IsWindows()) {
            throw new NotSupportedException(
                "ASCOM COM drivers only run on Windows.");
        }
        return new NINA.Ascom.Com.AscomComTelescope(progId);
    }

    /// <summary>Legacy entry-point, assumes the INDI driver. Kept for
    /// backwards compatibility with the existing
    /// <c>POST /api/focuser/select/{deviceName}</c> route.</summary>
    public IFocuser SelectFocuser(string deviceName)
        => SelectFocuser("indi", deviceName);

    public IFocuser SelectFocuser(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        Focuser = CreateFocuser(driver, deviceId);
        FocuserDriver = driver;
        _logger.LogInformation("Focuser selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return Focuser;
    }

    /// <summary>Construct an <see cref="IFocuser"/> for the given driver kind
    /// without binding it to a slot. Shared by <see cref="SelectFocuser(string,string)"/>
    /// and <see cref="SelectAuxFocuser"/>. Caller normalises <paramref name="driver"/>.</summary>
    private IFocuser CreateFocuser(string driver, string deviceId) => driver switch {
        "indi" => new IndiFocuser(_indiClient, deviceId, _logger),
        "ascom-com" => CreateAscomFocuser(deviceId),
        "alpaca" => AlpacaFocuser.FromDeviceId(deviceId),
        _ => throw new NotSupportedException(
            $"Focuser driver '{driver}' is not implemented yet. " +
            "Use 'indi', 'alpaca', or 'ascom-com'."),
    };

    /// <summary>Currently-selected auxiliary focuser (for the aux camera's
    /// optical train). Separate slot from <see cref="Focuser"/>; enables manual
    /// focusing of the aux camera. Null when no aux focuser is bound.</summary>
    public IFocuser? AuxFocuser { get; private set; }

    /// <summary>Driver kind bound to <see cref="AuxFocuser"/>. Mirrors
    /// <c>EquipmentProfile.AuxFocuserDriver</c>. Null when unset.</summary>
    public string? AuxFocuserDriver { get; private set; }

    public IFocuser SelectAuxFocuser(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        AuxFocuser = CreateFocuser(driver, deviceId);
        AuxFocuserDriver = driver;
        _logger.LogInformation("Aux focuser selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return AuxFocuser;
    }

    /// <summary>Currently-selected guide-scope focuser. Separate slot from
    /// <see cref="Focuser"/> and <see cref="AuxFocuser"/>; enables manual focusing
    /// of a motorised guide scope. Null when no guide focuser is bound.</summary>
    public IFocuser? GuideFocuser { get; private set; }

    /// <summary>Driver kind bound to <see cref="GuideFocuser"/>. Mirrors
    /// <c>EquipmentProfile.GuideFocuserDriver</c>. Null when unset.</summary>
    public string? GuideFocuserDriver { get; private set; }

    public IFocuser SelectGuideFocuser(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        GuideFocuser = CreateFocuser(driver, deviceId);
        GuideFocuserDriver = driver;
        _logger.LogInformation("Guide focuser selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return GuideFocuser;
    }

    private static IFocuser CreateAscomFocuser(string progId) {
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException("ASCOM COM drivers only run on Windows.");
        return new NINA.Ascom.Com.AscomComFocuser(progId);
    }

    public IFilterWheel SelectFilterWheel(string deviceName)
        => SelectFilterWheel("indi", deviceName);

    public IFilterWheel SelectFilterWheel(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        var adapter = CreateFilterWheelAdapter(driver, deviceId);
        // FILTERNAME: overlay the rig's saved filter names on top of the driver's
        // so read-only wheels (ASCOM/Alpaca) can still be renamed in Polaris.
        FilterWheel = _profiles != null ? new EffectiveFilterWheel(adapter, _profiles) : adapter;
        FilterWheelDriver = driver;
        _logger.LogInformation("Filter wheel selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return FilterWheel;
    }

    /// <summary>Build a raw filter-wheel adapter for a driver+id (no name
    /// overlay). Shared by the main <see cref="SelectFilterWheel(string,string)"/>
    /// (which wraps it in an <see cref="EffectiveFilterWheel"/>) and the
    /// per-imager filter wheels. Caller normalises <paramref name="driver"/>.</summary>
    private IFilterWheel CreateFilterWheelAdapter(string driver, string deviceId) => driver switch {
        "indi" => new IndiFilterWheel(_indiClient, deviceId),
        "ascom-com" => CreateAscomFilterWheel(deviceId),
        "alpaca" => AlpacaFilterWheel.FromDeviceId(deviceId),
        // A QHY wheel is driven through its camera; the id is the camera's.
        "qhy-sdk" => new NINA.Camera.QhySdk.QhyFilterWheel(deviceId),
        _ => throw new NotSupportedException(
            $"Filter wheel driver '{driver}' is not implemented yet. " +
            "Use 'indi', 'alpaca', 'ascom-com' or 'qhy-sdk'."),
    };

    private static IFilterWheel CreateAscomFilterWheel(string progId) {
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException("ASCOM COM drivers only run on Windows.");
        // WINEXIT-2: run the ASCOM wheel driver out-of-process, in a minimal
        // self-relaunched child (DriverAccess on an STA + message pump). An old
        // WinForms/.NET driver that fast-fails on connect inside the loaded
        // server process connects fine in the clean child, and if it crashes
        // anyway only the child dies — the server surfaces a clean error and
        // stays up. Zero extra packaging (the child is this same exe).
        return new NINA.Ascom.Com.AscomComFilterWheelHosted(progId);
    }

    /// <summary>Select a power box / switch hub by driver kind +
    /// driver-specific device id. Multi-driver like the filter wheel:
    /// INDI (any power driver the server exposes), ASCOM-COM (ISwitchV2,
    /// Windows-only), or Alpaca (<c>host:port[:devnum]</c>).</summary>
    public ISwitchDevice SelectSwitch(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        Switch = driver switch {
            "indi" => new IndiSwitch(_indiClient, deviceId),
            "ascom-com" => CreateAscomSwitch(deviceId),
            "alpaca" => AlpacaSwitch.FromDeviceId(deviceId),
            _ => throw new NotSupportedException(
                $"Power box driver '{driver}' is not implemented yet. " +
                "Use 'indi', 'alpaca', or 'ascom-com'."),
        };
        SwitchDriver = driver;
        _logger.LogInformation("Power box selected: driver={Driver}, id={DeviceId}",
            driver, deviceId);
        return Switch;
    }

    private static ISwitchDevice CreateAscomSwitch(string progId) {
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException("ASCOM COM drivers only run on Windows.");
        return new NINA.Ascom.Com.AscomComSwitch(progId);
    }

    public IRotator SelectRotator(string deviceName)
        => SelectRotator("indi", deviceName);

    public IRotator SelectRotator(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        if (driver == "indi" && IndiRotator.NotARotator(_indiClient, deviceId) is string notRotator)
            throw new InvalidOperationException(notRotator);
        var previousRotator = Rotator;
        Rotator = driver switch {
            "indi" => new IndiRotator(_indiClient, deviceId),
            "alpaca" => AlpacaRotator.FromDeviceId(deviceId),
            _ => throw new NotSupportedException(
                $"Rotator driver '{driver}' is not implemented yet. Use 'indi' or 'alpaca'."),
        };
        ReleaseReplacedDevice(previousRotator);
        RotatorDriver = driver;
        _logger.LogInformation("Rotator selected: driver={Driver}, id={DeviceId}", driver, deviceId);
        return Rotator;
    }

    public IndiFlatDevice SelectFlatDevice(string deviceName) {
        var previousFlatDevice = FlatDevice;
        FlatDevice = new IndiFlatDevice(_indiClient, deviceName);
        ReleaseReplacedDevice(previousFlatDevice);
        _logger.LogInformation("Flat device selected: {Name}", deviceName);
        return FlatDevice;
    }

    public IndiDome SelectDome(string deviceName) {
        var previousDome = Dome;
        Dome = new IndiDome(_indiClient, deviceName);
        ReleaseReplacedDevice(previousDome);
        _logger.LogInformation("Dome selected: {Name}", deviceName);
        return Dome;
    }

    public IWeatherDevice SelectWeather(string deviceName)
        => SelectWeather("indi", deviceName);

    /// <summary>Select a weather station by driver kind: an INDI device name,
    /// or an Alpaca ObservingConditions <c>host:port[:devnum]</c>.</summary>
    public IWeatherDevice SelectWeather(string driver, string deviceId) {
        driver = (driver ?? "indi").Trim().ToLowerInvariant();
        var previousWeather = Weather;
        Weather = driver switch {
            "indi" => new IndiWeather(_indiClient, deviceId),
            "alpaca" => AlpacaWeather.FromDeviceId(deviceId),
            _ => throw new NotSupportedException(
                $"Weather driver '{driver}' is not implemented yet. Use 'indi' or 'alpaca'."),
        };
        WeatherDriver = driver;
        ReleaseReplacedDevice(previousWeather);
        _logger.LogInformation("Weather selected: driver={Driver}, id={DeviceId}", driver, deviceId);
        return Weather;
    }

    /// <summary>Select a safety monitor. Only Alpaca is implemented: INDI
    /// has no separate safety device, and its weather drivers' status is
    /// read from the weather station instead.</summary>
    public ISafetyMonitorDevice SelectSafetyMonitor(string driver, string deviceId) {
        driver = (driver ?? "alpaca").Trim().ToLowerInvariant();
        var previous = SafetyMonitor;
        SafetyMonitor = driver switch {
            "alpaca" => AlpacaSafetyMonitor.FromDeviceId(deviceId),
            _ => throw new NotSupportedException(
                $"Safety monitor driver '{driver}' is not implemented yet. Use 'alpaca'."),
        };
        SafetyMonitorDriver = driver;
        ReleaseReplacedDevice(previous);
        _logger.LogInformation("Safety monitor selected: driver={Driver}, id={DeviceId}", driver, deviceId);
        return SafetyMonitor;
    }

    /// <summary>Forget the safety monitor, so that a monitor the user
    /// disconnected on purpose doesn't read as one that went away.</summary>
    public void ClearSafetyMonitor() {
        var previous = SafetyMonitor;
        SafetyMonitor = null;
        SafetyMonitorDriver = null;
        ReleaseReplacedDevice(previous);
    }

    public IReadOnlyList<DiscoveredCamera> GetDiscoveredWeatherFor(string driver) {
        driver = (driver ?? "").Trim().ToLowerInvariant();
        return driver == "alpaca"
            ? _alpacaCache.ByType("ObservingConditions")
                .Select(d => new DiscoveredCamera(d.DeviceId, d.DeviceName, d.ServerName))
                .ToList()
            : Array.Empty<DiscoveredCamera>();
    }

    public IReadOnlyList<DiscoveredCamera> GetDiscoveredSafetyMonitorsFor(string driver) {
        driver = (driver ?? "").Trim().ToLowerInvariant();
        return driver == "alpaca"
            ? _alpacaCache.ByType("SafetyMonitor")
                .Select(d => new DiscoveredCamera(d.DeviceId, d.DeviceName, d.ServerName))
                .ToList()
            : Array.Empty<DiscoveredCamera>();
    }

    public Dictionary<string, object> GetEquipmentStatus() {
        var status = new Dictionary<string, object>();

        status["indi"] = new {
            connected = _indiClient.IsConnected,
            host = _indiClient.Host,
            port = _indiClient.Port,
            deviceCount = _indiClient.Devices.Count
        };

        if (Camera != null) {
            // Sensor dimensions: pixel size is in micrometres, resolution in
            // pixels. width_mm = MaxX * PixelSizeX / 1000.
            var pxX = Camera.PixelSizeX;
            var pxY = Camera.PixelSizeY;
            var sensorWmm = Camera.MaxX > 0 && pxX > 0 ? Camera.MaxX * pxX / 1000.0 : 0;
            var sensorHmm = Camera.MaxY > 0 && pxY > 0 ? Camera.MaxY * pxY / 1000.0 : 0;

            status["camera"] = new {
                name = Camera.DeviceName,
                connected = Camera.IsConnected,
                // Set when the adapter dropped the link on its own (the SDK
                // reported the device removed, or raised a disconnect event).
                // Null on a healthy camera and after a deliberate disconnect,
                // so the client can tell "you unplugged it" from "it fell off".
                disconnectReason = Camera.DisconnectReason,
                state = Camera.State.ToString(),
                temperature = Safe(Camera.Temperature),
                coolerOn = Camera.CoolerOn,
                coolerPower = Safe(Camera.CoolerPower),
                supportsCooler = Camera.Capabilities.SupportsCooler,
                // Anti-dew heater, null when the camera has none.
                antiDew = SafeAntiDew(Camera),
                // DSLR signal (gphoto exposes CCD_ISO) so the UI's isDslrCamera
                // works from the always-present WS status, not just the
                // on-demand /api/camera/status capability probe.
                supportsIso = Camera.Capabilities.SupportsIso,
                binX = Camera.BinX,
                binY = Camera.BinY,
                gain = Camera.Gain,
                gainMin = Camera.GainMin,
                gainMax = Camera.GainMax,
                bitDepth = Camera.BitDepth,
                maxX = Camera.MaxX,
                maxY = Camera.MaxY,
                pixelSizeX = Safe(pxX),
                pixelSizeY = Safe(pxY),
                sensorWidthMm = Safe(sensorWmm),
                sensorHeightMm = Safe(sensorHmm)
            };
        }

        if (GuideCamera != null) {
            // Same shape as the imaging-camera block above so the RIGS
            // guide-camera card can render with the same template. Only
            // populated when a native guide camera is selected.
            var gpxX = GuideCamera.PixelSizeX;
            var gpxY = GuideCamera.PixelSizeY;
            status["guideCamera"] = new {
                name = GuideCamera.DeviceName,
                connected = GuideCamera.IsConnected,
                state = GuideCamera.State.ToString(),
                temperature = Safe(GuideCamera.Temperature),
                coolerOn = GuideCamera.CoolerOn,
                coolerPower = Safe(GuideCamera.CoolerPower),
                binX = GuideCamera.BinX,
                binY = GuideCamera.BinY,
                gain = GuideCamera.Gain,
                gainMin = GuideCamera.GainMin,
                gainMax = GuideCamera.GainMax,
                bitDepth = GuideCamera.BitDepth,
                maxX = GuideCamera.MaxX,
                maxY = GuideCamera.MaxY,
                pixelSizeX = Safe(gpxX),
                pixelSizeY = Safe(gpxY)
            };
        }

        if (AuxCamera != null) {
            // Same shape as the imaging-camera block so the RIGS aux-camera
            // card renders with the same template.
            var apxX = AuxCamera.PixelSizeX;
            var apxY = AuxCamera.PixelSizeY;
            status["auxCamera"] = new {
                name = AuxCamera.DeviceName,
                connected = AuxCamera.IsConnected,
                state = AuxCamera.State.ToString(),
                temperature = Safe(AuxCamera.Temperature),
                coolerOn = AuxCamera.CoolerOn,
                coolerPower = Safe(AuxCamera.CoolerPower),
                antiDew = SafeAntiDew(AuxCamera),
                binX = AuxCamera.BinX,
                binY = AuxCamera.BinY,
                gain = AuxCamera.Gain,
                gainMin = AuxCamera.GainMin,
                gainMax = AuxCamera.GainMax,
                bitDepth = AuxCamera.BitDepth,
                maxX = AuxCamera.MaxX,
                maxY = AuxCamera.MaxY,
                pixelSizeX = Safe(apxX),
                pixelSizeY = Safe(apxY),
                // DSLR signal for the UI: gphoto exposes CCD_ISO, astro cams
                // don't. Lets the aux card show the DSLR pixel/brand/model
                // pickers + ISO only when a DSLR is actually on the aux port.
                supportsIso = AuxCamera.Capabilities.SupportsIso,
                // Cooler signal: a cooled astro cam on the aux port (e.g.
                // SV605CC) should show temperature/cooler controls.
                supportsCooler = AuxCamera.Capabilities.SupportsCooler
            };
        }

        if (Telescope != null) {
            // Capabilities sub-object gates per-button UI affordances
            // (Park / Find Home / pier-side indicator). Sent every
            // tick so a hot-plug rig switch flips the buttons without
            // a UI reload.
            var caps = Telescope.Capabilities;
            // Slew-rate snapshot: empty when the driver hard-codes a
            // single rate (ASCOM mounts, some Alpaca). The slider in
            // the mount panel + VIDEO sidebar shows/hides based on
            // this being non-empty.
            var slewRates = Telescope.GetSlewRates();
            var (scopeAlt, scopeAz) = MountHorizontal.Of(Telescope,
                _profiles?.Active.Latitude ?? 0, _profiles?.Active.Longitude ?? 0, DateTime.UtcNow);
            status["telescope"] = new {
                name = Telescope.DeviceName,
                connected = Telescope.IsConnected,
                ra = Safe(Telescope.RightAscension),
                dec = Safe(Telescope.Declination),
                alt = Safe(scopeAlt),
                az = Safe(scopeAz),
                tracking = Telescope.IsTracking,
                slewing = Telescope.IsSlewing,
                parked = Telescope.IsParked,
                pierSide = Telescope.SideOfPier.ToString(),
                slewRates = slewRates.Select(r => new {
                    name = r.Name, label = r.Label, active = r.Active
                }).ToArray(),
                // What the mount holds for its site and clock, and when
                // Polaris last sent them, for the comparison on the mount card.
                site = MountSiteStatus(Telescope),
                capabilities = new {
                    park = caps.SupportsPark,
                    trackingToggle = caps.SupportsTrackingToggle,
                    sync = caps.SupportsSync,
                    pierSide = caps.SupportsPierSide,
                    manualJog = caps.SupportsManualJog,
                    findHome = caps.SupportsFindHome,
                    setSiteLocation = caps.SupportsSetSiteLocation,
                    setSiteTime = caps.SupportsSetSiteTime,
                    trackingModes = caps.SupportsTrackingModes
                }
            };
        }

        if (Focuser != null) {
            // Capabilities gate per-control UI affordances (Sync /
            // Reverse / Backlash buttons in the Focuser card). Sent
            // every tick so a rig swap with a different driver
            // reflects immediately.
            var fcaps = Focuser.Capabilities;
            status["focuser"] = new {
                name = Focuser.DeviceName,
                connected = Focuser.IsConnected,
                position = Focuser.Position,
                temperature = Safe(Focuser.Temperature),
                maxPosition = Focuser.MaxPosition,
                moving = Focuser.IsMoving,
                capabilities = new {
                    sync        = fcaps.SupportsSync,
                    reverse     = fcaps.SupportsReverse,
                    backlash    = fcaps.SupportsBacklash,
                    temperature = fcaps.SupportsTemperature
                }
            };
        }

        if (AuxFocuser != null) {
            var afcaps = AuxFocuser.Capabilities;
            status["auxFocuser"] = new {
                name = AuxFocuser.DeviceName,
                connected = AuxFocuser.IsConnected,
                position = AuxFocuser.Position,
                temperature = Safe(AuxFocuser.Temperature),
                maxPosition = AuxFocuser.MaxPosition,
                moving = AuxFocuser.IsMoving,
                capabilities = new {
                    sync        = afcaps.SupportsSync,
                    reverse     = afcaps.SupportsReverse,
                    backlash    = afcaps.SupportsBacklash,
                    temperature = afcaps.SupportsTemperature
                }
            };
        }

        if (GuideFocuser != null) {
            var gfcaps = GuideFocuser.Capabilities;
            status["guideFocuser"] = new {
                name = GuideFocuser.DeviceName,
                connected = GuideFocuser.IsConnected,
                position = GuideFocuser.Position,
                temperature = Safe(GuideFocuser.Temperature),
                maxPosition = GuideFocuser.MaxPosition,
                moving = GuideFocuser.IsMoving,
                capabilities = new {
                    sync        = gfcaps.SupportsSync,
                    reverse     = gfcaps.SupportsReverse,
                    backlash    = gfcaps.SupportsBacklash,
                    temperature = gfcaps.SupportsTemperature
                }
            };
        }

        if (FilterWheel != null) {
            // FILTERNAME: editNames now means "the operator can rename filters",
            // which Polaris supports for EVERY driver by storing names on the rig
            // (EffectiveFilterWheel) and only pushing into the driver when it
            // accepts them. So the edit surface is offered whenever a wheel is
            // connected, not just for INDI's writable FILTER_NAME vector.
            var fwBackend = (FilterWheel as EffectiveFilterWheel)?.Inner as NINA.INDI.Devices.IndiFilterWheel;
            var fwRange = fwBackend?.SlotRange ?? (0, 0);
            var fwNames = FilterWheel.FilterNames ?? Array.Empty<string>();
            var fwVerdict = FilterWheelHealth.Judge(
                FilterWheel.Position, fwRange.Min, fwRange.Max, fwNames.Length);
            status["filterWheel"] = new {
                name = FilterWheel.DeviceName,
                connected = FilterWheel.IsConnected,
                position = FilterWheel.Position,
                currentFilter = FilterWheel.CurrentFilterName,
                filters = FilterWheel.FilterNames,
                moving = FilterWheel.IsMoving,
                // What the DRIVER says the wheel has, and the names the rig
                // configured that there was no slot for. A wheel that
                // misreports its own slot count (an 8-position EFW claiming 4)
                // used to look exactly like a correctly reported small wheel.
                slotCount = (FilterWheel as EffectiveFilterWheel)?.SlotCount
                            ?? FilterWheel.FilterNames.Length,
                namesBeyondSlots = (FilterWheel as EffectiveFilterWheel)?.NamesBeyondSlots
                                   ?? Array.Empty<string>(),
                // The driver's own slot range, and the two states where the
                // number on screen would otherwise be a lie: a wheel that does
                // not know where it is, and a slot count that disagrees with the
                // names. Only INDI publishes a range; 0 means it did not say.
                slotMin = fwRange.Min,
                slotMax = fwRange.Max,
                needsCalibration = fwVerdict.NeedsCalibration,
                namesShortOfSlots = fwVerdict.NamesShortOfSlots,
                healthMessage = fwVerdict.Message,
                supportsCalibrate = fwBackend?.SupportsCalibration == true,
                capabilities = new {
                    editNames = true
                }
            };
        }

        if (Rotator != null) {
            status["rotator"] = new {
                name = Rotator.DeviceName,
                driver = RotatorDriver,
                connected = Rotator.IsConnected,
                position = Safe(Rotator.Position),
                moving = Rotator.IsMoving,
                reversed = Rotator.IsReversed
            };
        }

        if (Switch != null) {
            // Same channel shape as GET /api/switch/status, deliberately: the
            // RIGS panel reads its channels from THIS block, not from the REST
            // one, and every field the panel needs has to be here. Key and
            // displayName were missing, so the panel bound every rename box to
            // channels[undefined] (one shared slot: typing in one row filled
            // them all) and could never show an operator-assigned name.
            var switchNames = _profiles?.ActiveEquipmentProfile?.SwitchChannelNames
                              ?? new Dictionary<string, string>();
            status["powerBox"] = new {
                name = Switch.DeviceName,
                connected = Switch.IsConnected,
                driver = SwitchDriver,
                channels = Switch.Channels.Select(c => new {
                    id = c.Id,
                    name = c.Name,
                    // Stable identity (PROPERTY.ELEMENT over INDI): what names
                    // are stored against, and what a write addresses.
                    key = c.Key,
                    displayName = (!string.IsNullOrEmpty(c.Key)
                                   && switchNames.TryGetValue(c.Key, out var friendly)
                                   && !string.IsNullOrWhiteSpace(friendly))
                                  ? friendly : c.Name,
                    boolean = c.Boolean,
                    value = Safe(c.Value),
                    min = Safe(c.Min),
                    max = Safe(c.Max),
                    step = Safe(c.Step),
                    writable = c.Writable,
                    // Selector (OneOfMany >2): options + the active index, so the
                    // UI shows one dropdown instead of a wall of toggles.
                    options = c.Options,
                    selected = c.Selected,
                    // Physical-port group (-1 = ungrouped), so the UI can gather
                    // a port's role/outlet/dew channels under one heading.
                    group = c.Group,
                    // Read-only channel == a measurement (input voltage, current
                    // draw, temperature, dew point), not an outlet to flip.
                    sensor = !c.Writable
                }).ToList()
            };
        }

        if (FlatDevice != null) {
            status["flatDevice"] = new {
                name = FlatDevice.DeviceName,
                connected = FlatDevice.IsConnected,
                lightOn = FlatDevice.IsLightOn,
                brightness = FlatDevice.Brightness,
                coverOpen = FlatDevice.IsCoverOpen,
                coverMoving = FlatDevice.IsCoverMoving,
                hasCover = FlatDevice.HasCover
            };
        }

        if (Dome != null) {
            status["dome"] = new {
                name = Dome.DeviceName,
                connected = Dome.IsConnected,
                azimuth = Safe(Dome.Azimuth),
                moving = Dome.IsMoving,
                parked = Dome.IsParked,
                slaved = Dome.IsSlaved,
                rollOff = Dome.IsRollOffRoof,
                shutter = Dome.ShutterStatus.ToString()
            };
        }

        if (Weather != null) {
            status["weather"] = new {
                name = Weather.DeviceName,
                connected = Weather.IsConnected,
                temperature = Safe(Weather.Temperature),
                humidity = Safe(Weather.Humidity),
                dewPoint = Safe(Weather.DewPoint),
                windSpeed = Safe(Weather.WindSpeed),
                windGust = Safe(Weather.WindGust),
                pressure = Safe(Weather.Pressure),
                cloudCover = Safe(Weather.CloudCover),
                rainRate = Safe(Weather.RainRate),
                skyQuality = Safe(Weather.SkyQuality),
                safe = Weather.IsSafe,
                driver = WeatherDriver
            };
        }

        if (SafetyMonitor != null) {
            status["safety"] = new {
                name = SafetyMonitor.DeviceName,
                connected = SafetyMonitor.IsConnected,
                safe = SafetyMonitor.IsSafe,
                driver = SafetyMonitorDriver,
                error = (SafetyMonitor as AlpacaSafetyMonitor)?.LastError
            };
        }

        return status;
    }

    static double? Safe(double v) => double.IsNaN(v) || double.IsInfinity(v) ? null : v;

    /// <summary>The mount card's "mount vs Polaris" block: the site and clock
    /// the driver reports, and when Polaris last sent each to this mount. A
    /// driver that throws while reading leaves the block empty rather than
    /// taking the status message down.</summary>
    static object MountSiteStatus(ITelescope scope) {
        MountSiteReport? r = null;
        try { r = scope.SiteReport; } catch { /* reported as unknown */ }
        var device = scope.DeviceName;
        var timeSent = MountSiteLedger.For(MountSiteLedger.TimeSent, device);
        var locationSent = MountSiteLedger.For(MountSiteLedger.LocationSent, device);
        static double? Finite(double? v) => v is { } d && double.IsFinite(d) ? d : null;
        return new {
            latitude = Finite(r?.Latitude),
            longitude = Finite(r?.Longitude),
            elevation = Finite(r?.Elevation),
            utc = r?.Utc,
            utcReadAt = r?.UtcReadAt,
            utcOffsetHours = Finite(r?.UtcOffsetHours),
            utcIsLive = r?.UtcIsLive ?? false,
            timeSentAt = timeSent?.AtUtc,
            locationSentAt = locationSent?.AtUtc
        };
    }

    /// <summary>The heater state for the status block; a backend that throws
    /// while reading it must not take the whole status message down.</summary>
    static CameraAntiDew? SafeAntiDew(ICamera cam) {
        try { return cam.IsConnected ? cam.AntiDew : null; } catch { return null; }
    }

    private void OnDeviceFound(string deviceName) {
        _logger.LogInformation("INDI device discovered: {Name}", deviceName);
    }

    /// <summary>Release the device object a Select* call just replaced.
    ///
    /// Selecting a device builds a new adapter and overwrites the slot. The old
    /// one is unreachable from here but not dead: the INDI adapters hold event
    /// subscriptions on the shared IndiClient, and the native SDK backends hold
    /// a driver handle. Neither goes away on its own, so a night of driver
    /// recoveries piles up adapters that still react to every frame.
    ///
    /// Call this AFTER the slot has been assigned: the guards below read the
    /// current slots to avoid disposing an object another slot still uses (one
    /// sensor can legitimately serve as both imaging and guide camera).</summary>
    private void ReleaseReplacedDevice(object? previous) {
        if (previous == null) return;
        if (ReferenceEquals(previous, Camera)
            || ReferenceEquals(previous, GuideCamera)
            || ReferenceEquals(previous, AuxCamera)
            || _extraImagers.Any(s => ReferenceEquals(previous, s.Camera)
                || ReferenceEquals(previous, s.Focuser) || ReferenceEquals(previous, s.FilterWheel))
            || ReferenceEquals(previous, Rotator)
            || ReferenceEquals(previous, FlatDevice)
            || ReferenceEquals(previous, Dome)
            || ReferenceEquals(previous, Weather)
            || ReferenceEquals(previous, SafetyMonitor)) return;

        if (previous is IDisposable disposable) {
            try {
                disposable.Dispose();
            } catch (Exception ex) {
                // A driver that objects to being closed must not take the
                // selection down with it: the new device is already in place.
                _logger.LogDebug(ex, "Releasing the replaced device failed");
            }
        }
    }

    public void Dispose() {
        _indiClient.DeviceFound -= OnDeviceFound;
        foreach (var s in _extraImagers) {
            if (s.Camera is IDisposable dc) { try { dc.Dispose(); } catch { } }
            if (s.Focuser is IDisposable df) { try { df.Dispose(); } catch { } }
            if (s.FilterWheel is IDisposable dw) { try { dw.Dispose(); } catch { } }
        }
    }
}

/// <summary>STAGE2: one imaging-camera slot in <see cref="EquipmentManager.EnumerateImagers"/>.
/// Index 0 = main, 1 = aux, 2+ = extras; Role is the stable id ("main"/"aux"/
/// "imager-N") shared with the profile and the DitherBarrier.</summary>
public record ImagerSlotInfo(int Index, string Role, NINA.Image.Interfaces.ICamera? Camera, string? Driver, string? DeviceId);

/// <summary>Describes one camera-driver kind exposed by the host.
/// Used by <c>GET /api/camera/drivers</c> so the UI can populate the
/// driver dropdown with the matching availability badges.</summary>
/// <param name="Quarantined">Why the driver's native SDK is switched off after
/// it crashed Polaris (<see cref="NINA.Image.NativeLibs.NativeCallGuard"/>), or
/// null.</param>
public record CameraDriverInfo(string Id, string Name, bool Available, string Description,
    string? Quarantined = null);

/// <summary>One row in the per-driver camera-discovery dropdown. Id
/// is what the UI passes back to <c>POST /api/camera/select</c>; the
/// rest is display-only.</summary>
public record DiscoveredCamera(string Id, string Model, string Detail);
