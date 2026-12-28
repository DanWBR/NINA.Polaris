// Copyright (C) 2016-2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This file is derived from N.I.N.A. - Nighttime Imaging 'N' Astronomy.
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// As part of N.I.N.A. Polaris this file is additionally available under the
// GNU Affero General Public License v3.0 (see LICENSE.txt and NOTICE), at the
// recipient's option, pursuant to MPL-2.0 section 3.3.

// Copyright (C) 2016-2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This file is derived from N.I.N.A. - Nighttime Imaging 'N' Astronomy.
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// As part of N.I.N.A. Polaris this file is additionally available under the
// GNU Affero General Public License v3.0 (see LICENSE.txt and NOTICE), at the
// recipient's option, pursuant to MPL-2.0 section 3.3.

using NINA.Core.Enum;

namespace NINA.Image.Interfaces;

/// <summary>
/// Common contract every mount backend honours so the rest of Polaris
/// (EquipmentManager, status broadcaster, Slew &amp; Center workflow,
/// Sequencer, meridian-flip service) can stay backend-agnostic.
///
/// <para>
/// Today the only implementation is <c>IndiTelescope</c> which talks to
/// any mount the running INDI server exposes (covers most WiFi mounts
/// already, Sky-Watcher SynScan via <c>indi_skywatcherAltAzMount</c>,
/// Celestron via <c>indi_celestron_aux</c>, iOptron via
/// <c>indi_ioptron_v3</c>, etc.). Direct WiFi / Bluetooth drivers
/// (SynScan UDP, NexStar TCP, ...) plug in here without touching the
/// existing capture / sequencing code.
/// </para>
///
/// <para>
/// Capability flags on <see cref="Capabilities"/> let the UI hide
/// features that don't apply to a given mount (e.g. pier-flip
/// notifications, GPS readout, slew-rate selection).
/// </para>
/// </summary>
public interface ITelescope {
    string DeviceName { get; }
    bool IsConnected { get; }

    /// <summary>Current pointing in J2000 equatorial coordinates, the frame
    /// of the catalogs, the SKY map and plate solving. RA in hours (0..24),
    /// Dec in degrees (-90..+90). A backend whose mount works of date (JNow:
    /// INDI's EQUATORIAL_EOD_COORD, an ASCOM driver whose EquatorialSystem is
    /// topocentric) converts at its own boundary with
    /// <c>NINA.Core.Utility.EquatorialEpoch</c>, so nothing above the backend
    /// ever handles JNow. Code that needs the frame of date (hour angle,
    /// altitude, meridian) converts from these explicitly.</summary>
    double RightAscension { get; }
    double Declination { get; }

    /// <summary>Current pointing in topocentric horizontal coordinates.
    /// Altitude + azimuth in degrees. Backends that can't derive these
    /// directly may return NaN; the status broadcaster recomputes from
    /// RA / Dec + observer location when that happens.</summary>
    double Altitude { get; }
    double Azimuth { get; }

    bool IsTracking { get; }
    bool IsParked { get; }
    bool IsSlewing { get; }

    /// <summary>Pier side for GEM mounts. <see cref="PierSide.pierUnknown"/>
    /// for alt-az / fork mounts and for drivers that don't expose it.</summary>
    PierSide SideOfPier { get; }

    /// <summary>Which optional features the backend supports. Drives
    /// UI affordances (Park button hidden when the driver can't park,
    /// pier-side indicator hidden when SideOfPier is always unknown,
    /// etc.).</summary>
    MountCapabilities Capabilities { get; }

    Task ConnectAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);

    /// <summary>Slew to the given J2000 coordinates and start tracking
    /// at the mount's current tracking rate (typically sidereal).</summary>
    Task SlewAsync(double ra, double dec, CancellationToken ct = default);

    /// <summary>Sync, tell the mount that its current physical pointing
    /// equals the given J2000 coordinates. Used by the plate-solve
    /// Slew &amp; Center loop after a successful solve.</summary>
    Task SyncAsync(double ra, double dec, CancellationToken ct = default);

    Task ParkAsync(CancellationToken ct = default);
    Task UnparkAsync(CancellationToken ct = default);
    Task SetTrackingAsync(bool enabled, CancellationToken ct = default);

    /// <summary>Cancel any in-progress slew. Tracking state is
    /// backend-dependent, most mounts leave the tracking switch
    /// untouched on abort.</summary>
    Task AbortSlewAsync(CancellationToken ct = default);

    // Manual jog, N/S/E/W. The button stays pressed until the
    // corresponding "stop" overload is called (or StopMotion which
    // halts every axis at once). Most UIs use mouse-down + mouse-up
    // bindings on top of these.
    Task MoveNorthAsync(CancellationToken ct = default);
    Task MoveSouthAsync(CancellationToken ct = default);
    Task MoveEastAsync(CancellationToken ct = default);
    Task MoveWestAsync(CancellationToken ct = default);
    Task StopMotionAsync(CancellationToken ct = default);

    /// <summary>End the jog on one direction's axis and leave every
    /// other motion the mount has in flight alone. This is what a
    /// d-pad release calls: a global abort would also cancel a GoTo
    /// the user started before reaching for the arrows, and on
    /// LX200-class drivers (ZWO AM3 / AM5) it drops tracking with it.
    /// Backends without a per-axis stop inherit the all-axes
    /// <see cref="StopMotionAsync(CancellationToken)"/>.</summary>
    Task StopMotionAsync(MountJogDirection direction, CancellationToken ct = default)
        => StopMotionAsync(ct);

    /// <summary>Send the mount to its mechanical home position. Most
    /// GoTo mounts have a defined "home" pose (CW down, RA/Dec hard
    /// stops) used for unattended power-up, dawn dew-cap close, polar
    /// alignment routines, etc. Default impl throws so that the
    /// endpoint surfaces a clean 501 on backends without home support
    /// rather than silently no-op; UI checks
    /// <see cref="MountCapabilities.SupportsFindHome"/> before showing
    /// the button.</summary>
    Task FindHomeAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("FindHome not supported by this mount driver");

    /// <summary>Push the observer's geographic position into the mount.
    /// Critical for GoTo accuracy: every mount internally converts
    /// RA/Dec → alt/az using its own configured lat/long, so a wrong
    /// site location causes systematic slew errors that look like
    /// alignment drift but are actually coordinate-system bias.
    ///
    /// Latitude in degrees (+N / -S), longitude in degrees
    /// (+E / -W per IAU; INDI uses 0..360 but accepts negatives),
    /// elevation in metres above sea level. Default impl throws so
    /// backends opt in by overriding; UI checks
    /// <see cref="MountCapabilities.SupportsSetSiteLocation"/> before
    /// showing the button.</summary>
    Task SetSiteLocationAsync(double latitudeDeg, double longitudeDeg,
            double elevationMetres, CancellationToken ct = default) =>
        throw new NotSupportedException(
            "SetSiteLocation not supported by this mount driver");

    /// <summary>Push UTC time + offset-from-UTC into the mount.
    /// Companion to <see cref="SetSiteLocationAsync"/>: mounts use
    /// (lat, lon, utc) together to compute local sidereal time, which
    /// drives every RA → alt/az conversion. A correct location with a
    /// stale clock causes the same systematic GoTo error as a wrong
    /// location with a correct clock — both inputs need to be right.
    ///
    /// utc is the wall clock in UTC; offsetHoursFromUtc is the local
    /// timezone offset in hours east of UTC (INDI standard, e.g.
    /// -3.0 for Brasília UTC-3, +1.0 for CET).</summary>
    Task SetSiteTimeAsync(DateTime utc, double offsetHoursFromUtc,
            CancellationToken ct = default) =>
        throw new NotSupportedException(
            "SetSiteTime not supported by this mount driver");

    /// <summary>The site and the date and time the mount holds, as far as
    /// the driver reports them, so the operator can compare them with
    /// Polaris's. Null when the driver doesn't report any of them. Reading
    /// it never moves or changes the mount.</summary>
    MountSiteReport? SiteReport => null;

    /// <summary>Select the tracking rate model. Sidereal follows the
    /// stars (default), Lunar follows the Moon's mean motion, Solar
    /// follows the Sun. Required by some INDI drivers BEFORE
    /// <see cref="SetTrackingAsync"/> can actually engage — without
    /// a mode selected they silently ignore TRACK_ON. Throws on
    /// backends without the capability; UI checks
    /// <see cref="MountCapabilities.SupportsTrackingModes"/>.</summary>
    Task SetTrackingModeAsync(TrackingMode mode, CancellationToken ct = default) =>
        throw new NotSupportedException(
            "SetTrackingMode not supported by this mount driver");

    /// <summary>Discover the slew-rate steps advertised by the driver.
    /// INDI's <c>TELESCOPE_SLEW_RATE</c> is a OneOfMany switch whose
    /// element names vary by mount (LX200 spec: SLEW_GUIDE / SLEW_CENTERING
    /// / SLEW_FIND / SLEW_MAX; ZWO AM3 + others may add SLEW_2X / SLEW_4X
    /// / etc). Default impl returns empty so the UI hides the slider on
    /// backends without rate selection (e.g. ASCOM mounts where rate
    /// is set via a different API). Order in the returned list is the
    /// order the driver reported — typically slow-to-fast, which matches
    /// what a left-to-right slider expects.</summary>
    IReadOnlyList<SlewRateStep> GetSlewRates() => Array.Empty<SlewRateStep>();

    /// <summary>Set the slew-rate switch to the requested element.
    /// The <paramref name="elementName"/> must match one of the names
    /// returned by <see cref="GetSlewRates"/> exactly (case-sensitive
    /// per INDI spec; ZWO/PlayerOne drivers use upper-snake-case).
    /// Throws on a mismatch so the UI surfaces a clear error if the
    /// dropdown ever drifts out of sync with the live property.</summary>
    Task SetSlewRateAsync(string elementName, CancellationToken ct = default) =>
        throw new NotSupportedException(
            "SetSlewRate not supported by this mount driver");

    /// <summary>True while a guide pulse is in progress (best-effort; most
    /// drivers fire-and-forget so this is informational).</summary>
    bool IsPulseGuiding => false;

    /// <summary>How fast a guide pulse turns each axis, in arcsec per second,
    /// or null when the driver doesn't say.</summary>
    (double Ra, double Dec)? GuideRateArcsecPerSec => null;

    /// <summary>Issue a timed guide pulse on one axis. Drives the native
    /// autoguider's corrections. <paramref name="direction"/> is the mount
    /// axis/direction, <paramref name="durationMs"/> the pulse length in
    /// milliseconds. Fire-and-forget per INDI semantics. Default impl throws
    /// so the native guider surfaces a clear error on mounts without it; the
    /// guider checks <see cref="MountCapabilities.SupportsPulseGuide"/> first.</summary>
    Task PulseGuideAsync(GuideDirections direction, int durationMs, CancellationToken ct = default) =>
        throw new NotSupportedException("PulseGuide not supported by this mount driver");
}

/// <summary>One discrete step of a mount's <c>TELESCOPE_SLEW_RATE</c>
/// OneOfMany switch. <see cref="Name"/> is the canonical element name
/// the driver advertises (e.g. <c>SLEW_FIND</c>) and is what the
/// <see cref="ITelescope.SetSlewRateAsync"/> caller passes back.
/// <see cref="Label"/> is the human-readable label the driver attached
/// (sometimes localised, e.g. "Find") — preferred for UI display when
/// non-empty, falls back to Name otherwise. <see cref="Active"/> is
/// the live state read from the property snapshot at call time.</summary>
public record SlewRateStep(string Name, string Label, bool Active);

/// <summary>One arrow of the manual-jog d-pad. North/South ride the
/// declination axis (INDI <c>TELESCOPE_MOTION_NS</c>), East/West the
/// right-ascension one (<c>TELESCOPE_MOTION_WE</c>), which is why a
/// per-direction stop can halt one axis without touching the
/// other.</summary>
public enum MountJogDirection {
    North,
    South,
    East,
    West
}

/// <summary>Tracking rate models defined by the INDI
/// TELESCOPE_TRACK_MODE standard property.</summary>
public enum TrackingMode {
    Sidereal,
    Solar,
    Lunar
}

/// <summary>Optional-feature flags. Used by the UI to decide which
/// controls to render for the currently-selected mount.</summary>
public record MountCapabilities(
    bool SupportsPark,
    bool SupportsTrackingToggle,
    bool SupportsSync,
    bool SupportsPierSide,
    bool SupportsManualJog,
    bool SupportsFindHome = false,
    bool SupportsSetSiteLocation = false,
    bool SupportsSetSiteTime = false,
    bool SupportsTrackingModes = false,
    bool SupportsPulseGuide = false) {
    /// <summary>Typical equatorial GEM profile (INDI / ASCOM / direct
    /// WiFi serial-protocol mounts), everything available.
    /// FindHome defaults true here -- most GEM mounts expose it via
    /// TELESCOPE_HOME (INDI) or CanFindHome (ASCOM). Backends that
    /// can't honour it will surface 501 from the endpoint, which the
    /// UI shows as an actionable toast.</summary>
    public static readonly MountCapabilities GermanEquatorial = new(
        SupportsPark: true, SupportsTrackingToggle: true,
        SupportsSync: true, SupportsPierSide: true, SupportsManualJog: true,
        SupportsFindHome: true, SupportsSetSiteLocation: true,
        SupportsSetSiteTime: true, SupportsTrackingModes: true);

    /// <summary>Typical alt-az / fork profile (Sky-Watcher AZ-GTi,
    /// Celestron NexStar SE, iOptron MiniTower). No pier side; the
    /// rest applies.</summary>
    public static readonly MountCapabilities AltAz = new(
        SupportsPark: true, SupportsTrackingToggle: true,
        SupportsSync: true, SupportsPierSide: false, SupportsManualJog: true,
        SupportsFindHome: true, SupportsSetSiteLocation: true,
        SupportsSetSiteTime: true, SupportsTrackingModes: true);
}

/// <summary>The site and clock a mount holds (<see cref="ITelescope.SiteReport"/>).
/// Each part is null when the driver doesn't report it.</summary>
/// <param name="Latitude">Degrees, north positive.</param>
/// <param name="Longitude">Degrees east, -180..+180.</param>
/// <param name="Elevation">Metres above sea level.</param>
/// <param name="Utc">The mount's date and time, in UTC.</param>
/// <param name="UtcReadAt">The host's UTC when Polaris got <paramref name="Utc"/>.
/// <c>Utc - UtcReadAt</c> is how far the mount's clock was from the host's
/// at that moment.</param>
/// <param name="UtcOffsetHours">The local time offset the mount holds, in hours east of UTC.</param>
/// <param name="UtcIsLive">True when the driver reads the mount's running
/// clock (Alpaca, ASCOM). False when it holds the last date and time it was
/// sent or read when it connected (INDI's TIME_UTC).</param>
public sealed record MountSiteReport(double? Latitude, double? Longitude, double? Elevation,
    DateTime? Utc, DateTime? UtcReadAt, double? UtcOffsetHours, bool UtcIsLive);
