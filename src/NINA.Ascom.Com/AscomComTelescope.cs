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

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NINA.Core.Enum;
using NINA.Image.Interfaces;

namespace NINA.Ascom.Com;

/// <summary>
/// ASCOM Platform Telescope (ITelescopeV3) adapter exposed through
/// <see cref="ITelescope"/>. Late-binds via dynamic COM; no compile-
/// time reference to the ASCOM Platform.
///
/// <para>Covers the surface Polaris's slew &amp; center, meridian-flip,
/// polar-alignment, and sequencer features actually call: connect,
/// RA/Dec/Alt/Az readout, slew, sync, tracking toggle, park /
/// unpark, pier side, manual jog (PulseGuide via MoveAxis), abort.
/// Out of scope for v1: GPS readout, alignment-mode reporting,
/// custom tracking rates, equatorial-system selection.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AscomComTelescope : ITelescope, IDisposable {
    private readonly string _progId;
    private readonly AscomComStaDispatcher _disp;
    private dynamic? _driver;
    private string _deviceName = "ASCOM Telescope";
    private bool _canPark, _canUnpark, _canSync, _canSetTracking,
                 _canPierSide, _canMoveAxis, _canPulseGuide;
    // The driver's EquatorialSystem, read at connect: of date (JNow, nearly
    // every driver) or J2000. Polaris speaks J2000 (ITelescope), so positions
    // are converted here when the driver is JNow.
    private bool _mountIsJNow = true;

    public AscomComTelescope(string progId) {
        _progId = progId ?? throw new ArgumentNullException(nameof(progId));
        _disp = new AscomComStaDispatcher($"ASCOM-Telescope-{progId}");
    }

    public string DeviceName => _deviceName;
    public bool IsConnected => _driver != null
        && _disp.Invoke<bool>(() => SafeGet(() => (bool)_driver!.Connected)).Result;

    public double RightAscension => PointingJ2000().RaHours;
    public double Declination    => PointingJ2000().DecDeg;

    private (double RaHours, double DecDeg) PointingJ2000() {
        var ra = Read(() => (double)_driver!.RightAscension, double.NaN);
        var dec = Read(() => (double)_driver!.Declination, double.NaN);
        return NINA.Core.Utility.EquatorialEpoch.FromMount(ra, dec, _mountIsJNow);
    }
    public double Altitude       => Read(() => (double)_driver!.Altitude, double.NaN);
    public double Azimuth        => Read(() => (double)_driver!.Azimuth, double.NaN);
    public bool IsTracking       => Read(() => (bool)_driver!.Tracking);
    public bool IsParked         => Read(() => (bool)_driver!.AtPark);
    public bool IsSlewing        => Read(() => (bool)_driver!.Slewing);

    public PierSide SideOfPier {
        get {
            if (!_canPierSide) return PierSide.pierUnknown;
            var v = Read(() => (int)_driver!.SideOfPier, -1);
            return v switch { 0 => PierSide.pierEast, 1 => PierSide.pierWest, _ => PierSide.pierUnknown };
        }
    }

    public MountCapabilities Capabilities => new(
        SupportsPark: _canPark,
        SupportsTrackingToggle: _canSetTracking,
        SupportsSync: _canSync,
        SupportsPierSide: _canPierSide,
        SupportsManualJog: _canMoveAxis,
        SupportsSetSiteLocation: true,
        SupportsSetSiteTime: true,
        SupportsPulseGuide: _canPulseGuide);

    public Task ConnectAsync(CancellationToken ct = default) => _disp.Invoke(() => {
        var t = Type.GetTypeFromProgID(_progId)
            ?? throw new InvalidOperationException(
                $"ASCOM driver '{_progId}' is not registered.");
        _driver = Activator.CreateInstance(t)
            ?? throw new InvalidOperationException(
                $"ASCOM driver '{_progId}' failed to instantiate.");
        _driver!.Connected = true;
        try { _deviceName = (string)_driver.Name; } catch { _deviceName = _progId; }
        _canPark         = SafeGet(() => (bool)_driver.CanPark);
        _canUnpark       = SafeGet(() => (bool)_driver.CanUnpark);
        _canSync         = SafeGet(() => (bool)_driver.CanSync);
        _canSetTracking  = SafeGet(() => (bool)_driver.CanSetTracking);
        _canPierSide     = SafeGet(() => (bool)_driver.CanPulseGuide); // proxy
        _canMoveAxis     = SafeGet(() => (bool)_driver.CanMoveAxis(0));
        _canPulseGuide   = SafeGet(() => (bool)_driver.CanPulseGuide);
        try {
            _mountIsJNow = NINA.Core.Utility.EquatorialEpoch.AscomSystemIsJNow((int)_driver.EquatorialSystem);
        } catch { _mountIsJNow = true; }
    });

    public Task DisconnectAsync(CancellationToken ct = default) => _disp.Invoke(() => {
        if (_driver == null) return;
        try { _driver.Connected = false; } catch { }
        try { Marshal.FinalReleaseComObject(_driver); } catch { }
        _driver = null;
    });

    public Task SlewAsync(double ra, double dec, CancellationToken ct = default)
        => _disp.Invoke(() => {
            if (_driver == null) return;
            // SlewToCoordinatesAsync returns immediately; the mount
            // sets Slewing=true and clears it when the move completes.
            // Polaris's slew-center loop polls IsSlewing so we don't
            // need to block here.
            SafeSet(() => _driver!.Tracking = true);
            var (mRa, mDec) = NINA.Core.Utility.EquatorialEpoch.ToMount(ra, dec, _mountIsJNow);
            _driver!.SlewToCoordinatesAsync(mRa, mDec);
        });

    public Task SyncAsync(double ra, double dec, CancellationToken ct = default)
        => _disp.Invoke(() => {
            if (!_canSync || _driver == null) return;
            var (mRa, mDec) = NINA.Core.Utility.EquatorialEpoch.ToMount(ra, dec, _mountIsJNow);
            _driver!.SyncToCoordinates(mRa, mDec);
        });

    public Task ParkAsync(CancellationToken ct = default) => _disp.Invoke(() => {
        if (!_canPark || _driver == null) return;
        _driver!.Park();
    });

    public Task UnparkAsync(CancellationToken ct = default) => _disp.Invoke(() => {
        if (!_canUnpark || _driver == null) return;
        _driver!.Unpark();
    });

    public Task SetTrackingAsync(bool enabled, CancellationToken ct = default)
        => _disp.Invoke(() => {
            if (!_canSetTracking || _driver == null) return;
            _driver!.Tracking = enabled;
        });

    public Task AbortSlewAsync(CancellationToken ct = default) => _disp.Invoke(() => {
        if (_driver == null) return;
        try { _driver.AbortSlew(); } catch { /* state-dependent */ }
    });

    /// <summary>Writes SiteLatitude, SiteLongitude and SiteElevation. ASCOM
    /// longitude is degrees east (-180..+180), the same convention Polaris
    /// uses. All three are written even if one fails, because some drivers
    /// keep elevation read-only; the first failure is thrown afterwards.</summary>
    public Task SetSiteLocationAsync(double latitudeDeg, double longitudeDeg,
            double elevationMetres, CancellationToken ct = default)
        => _disp.Invoke(() => {
            var drv = _driver ?? throw new InvalidOperationException("The mount is not connected.");
            Exception? first = null;
            foreach (var (name, value) in new[] {
                         ("SiteLatitude", latitudeDeg),
                         ("SiteLongitude", longitudeDeg),
                         ("SiteElevation", elevationMetres) }) {
                try { ComMember.Set(drv, name, value); }
                catch (Exception ex) { first ??= DriverError(name, ex); }
            }
            _siteReadAt = DateTime.MinValue;
            if (first != null) throw first;
        });

    /// <summary>Writes UTCDate. ASCOM mounts keep UTC and don't take a
    /// timezone offset, so <paramref name="offsetHoursFromUtc"/> is ignored.</summary>
    public Task SetSiteTimeAsync(DateTime utc, double offsetHoursFromUtc,
            CancellationToken ct = default)
        => _disp.Invoke(() => {
            var drv = _driver ?? throw new InvalidOperationException("The mount is not connected.");
            try {
                ComMember.Set(drv, "UTCDate", DateTime.SpecifyKind(utc.ToUniversalTime(), DateTimeKind.Unspecified));
            } catch (Exception ex) {
                throw DriverError("UTCDate", ex);
            }
            _siteReadAt = DateTime.MinValue;
        });

    // ASCOM's PropertyNotImplementedException / MethodNotImplementedException
    // reach COM clients as HRESULT 0x80040400.
    private const int AscomNotImplemented = unchecked((int)0x80040400);

    private static Exception DriverError(string property, Exception ex) {
        var inner = ex is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : ex;
        return inner.HResult == AscomNotImplemented
            ? new NotSupportedException($"The ASCOM driver doesn't let Polaris set {property}.", inner)
            : new InvalidOperationException($"The ASCOM driver refused {property}: {inner.Message}", inner);
    }

    /// <summary>Site and clock from the driver's SiteLatitude, SiteLongitude,
    /// SiteElevation and UTCDate, cached for 15 s so the status feed doesn't
    /// make four COM calls on every tick.</summary>
    public MountSiteReport? SiteReport {
        get {
            if (_driver == null) return null;
            if (DateTime.UtcNow - _siteReadAt < TimeSpan.FromSeconds(15)) return _siteReport;
            _siteReadAt = DateTime.UtcNow;
            double? lat = Read<double?>(() => (double)_driver!.SiteLatitude, null);
            double? lon = Read<double?>(() => (double)_driver!.SiteLongitude, null);
            double? elev = Read<double?>(() => (double)_driver!.SiteElevation, null);
            DateTime? utc = Read<DateTime?>(() => DateTime.SpecifyKind((DateTime)_driver!.UTCDate, DateTimeKind.Utc), null);
            var readAt = DateTime.UtcNow;
            _siteReport = (lat == null && lon == null && utc == null) ? null
                : new MountSiteReport(lat, lon, elev, utc, utc != null ? readAt : null, null, UtcIsLive: true);
            return _siteReport;
        }
    }
    private MountSiteReport? _siteReport;
    private DateTime _siteReadAt = DateTime.MinValue;

    public bool IsPulseGuiding => _driver != null
        && _disp.Invoke<bool>(() => SafeGet(() => (bool)_driver!.IsPulseGuiding)).Result;

    /// <summary>ASCOM reports the guide rates in degrees per second.</summary>
    public (double Ra, double Dec)? GuideRateArcsecPerSec => _driver == null || !_canPulseGuide ? null
        : _disp.Invoke<(double, double)?>(() => {
            try { return ((double)_driver!.GuideRateRightAscension * 3600, (double)_driver.GuideRateDeclination * 3600); }
            catch { return null; }   // optional in ASCOM
        }).Result;

    /// <summary>ASCOM PulseGuide(GuideDirections, int ms). The ASCOM
    /// GuideDirections enum values (0=N,1=S,2=E,3=W) match ours exactly, so we
    /// pass the int through. Used by the native autoguider.</summary>
    public Task PulseGuideAsync(GuideDirections direction, int durationMs, CancellationToken ct = default)
        => _disp.Invoke(() => {
            if (_driver == null) return;
            if (!_canPulseGuide)
                throw new NotSupportedException("ASCOM driver reports CanPulseGuide=false.");
            _driver.PulseGuide((int)direction, durationMs);
        });

    // ICameraV3.MoveAxis takes an axis index (0=Primary/RA, 1=Secondary/Dec)
    // and a rate in deg/s. Polaris jog uses the mount's tracking rate
    // as a default, ~1× sidereal ≈ 0.00417 deg/s on Primary.
    private const double JogRate = 0.5;            // half-degree per second

    public Task MoveNorthAsync(CancellationToken ct = default) => Jog(1, +JogRate);
    public Task MoveSouthAsync(CancellationToken ct = default) => Jog(1, -JogRate);
    public Task MoveEastAsync (CancellationToken ct = default) => Jog(0, +JogRate);
    public Task MoveWestAsync (CancellationToken ct = default) => Jog(0, -JogRate);
    public Task StopMotionAsync(CancellationToken ct = default) => _disp.Invoke(() => {
        // Read the field once: a concurrent Disconnect can null it between
        // the check and the call.
        var drv = _driver;
        if (!_canMoveAxis || drv is null) return;
        try { drv.MoveAxis(0, 0.0); } catch { }
        try { drv.MoveAxis(1, 0.0); } catch { }
    });

    /// <summary>Rate 0 on the one axis that direction jogs, so the other
    /// axis (and any slew or tracking) keeps running. ASCOM defines
    /// MoveAxis(axis, 0) as exactly "stop this axis".</summary>
    public Task StopMotionAsync(MountJogDirection direction, CancellationToken ct = default)
        => Jog(direction is MountJogDirection.North or MountJogDirection.South ? 1 : 0, 0.0);

    private Task Jog(int axis, double rate) => _disp.Invoke(() => {
        var drv = _driver;
        if (!_canMoveAxis || drv is null) return;
        try { drv.MoveAxis(axis, rate); } catch { }
    });

    public void Dispose() {
        try { DisconnectAsync().GetAwaiter().GetResult(); } catch { }
        _disp.Dispose();
    }

    private T Read<T>(Func<T> read, T fallback = default!) =>
        _driver == null ? fallback
        : _disp.Invoke(() => SafeGet(read, fallback)).GetAwaiter().GetResult();

    private static T SafeGet<T>(Func<T> read, T fallback = default!) {
        try { return read(); } catch { return fallback; }
    }
    private static void SafeSet(Action write) { try { write(); } catch { } }
}