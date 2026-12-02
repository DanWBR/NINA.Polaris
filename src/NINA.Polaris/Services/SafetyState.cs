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

namespace NINA.Polaris.Services;

/// <summary>The rig's own safe / unsafe verdict, from the safety monitor and
/// from the weather station's status, for the sequencer's Safety trigger and
/// Loop While Safe condition.</summary>
public static class SafetyState {
    /// <summary>Why it is unsafe, or null when it is safe or nothing gives a
    /// verdict.
    ///
    /// A selected safety monitor that has lost its connection is unsafe: it
    /// was chosen to watch the sky and it doesn't any more. A weather station
    /// only counts when it is connected and gives a verdict of its own (an
    /// INDI WEATHER_STATUS in Alert); Alpaca ObservingConditions doesn't have
    /// one.</summary>
    public static string? UnsafeReason(ISafetyMonitorDevice? monitor, IWeatherDevice? weather) {
        if (monitor != null) {
            if (!monitor.IsConnected)
                return $"Safety monitor '{monitor.DeviceName}' is not connected";
            if (monitor.IsSafe == false)
                return $"Safety monitor '{monitor.DeviceName}' reports unsafe";
        }
        if (weather != null && weather.IsConnected && weather.IsSafe == false)
            return $"Weather station '{weather.DeviceName}' reports unsafe";
        return null;
    }

    public static string? UnsafeReason(EquipmentManager equipment)
        => UnsafeReason(equipment.SafetyMonitor, equipment.Weather);
}
