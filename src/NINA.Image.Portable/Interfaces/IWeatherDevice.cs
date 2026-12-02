// N.I.N.A. Polaris
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
// As part of N.I.N.A. Polaris this file is additionally available under the
// GNU Affero General Public License v3.0 (see LICENSE.txt and NOTICE), at the
// recipient's option, pursuant to MPL-2.0 section 3.3.

namespace NINA.Image.Interfaces;

/// <summary>Common surface for weather stations (INDI weather drivers and
/// Alpaca ObservingConditions). Readings are cached and never perform I/O;
/// a value the station does not report reads as NaN.
///
/// Units: temperatures and dew point in °C, humidity and cloud cover in %,
/// pressure in hPa, wind speed and gust in km/h, rain rate in mm/h, sky
/// quality in mag/arcsec².</summary>
public interface IWeatherDevice {
    string DeviceName { get; }
    bool IsConnected { get; }

    double Temperature { get; }
    double Humidity { get; }
    double DewPoint { get; }
    double WindSpeed { get; }
    double WindGust { get; }
    double Pressure { get; }
    double CloudCover { get; }
    double RainRate { get; }
    double SkyQuality { get; }

    /// <summary>The station's own safe / unsafe verdict, or null when it
    /// doesn't give one (Alpaca ObservingConditions has no such property)
    /// or hasn't evaluated it yet.</summary>
    bool? IsSafe { get; }

    Task ConnectAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    /// <summary>Ask the station for fresh readings.</summary>
    Task RefreshAsync(CancellationToken ct = default);
}

/// <summary>A device whose only job is to say whether it is safe to keep the
/// observatory open (ASCOM ISafetyMonitor). The value is cached and never
/// performs I/O.</summary>
public interface ISafetyMonitorDevice {
    string DeviceName { get; }
    bool IsConnected { get; }

    /// <summary>True when the monitor says it is safe, false when it says it
    /// isn't or when it can't be read any more, null before the first
    /// reading.</summary>
    bool? IsSafe { get; }

    Task ConnectAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
    Task RefreshAsync(CancellationToken ct = default);
}
