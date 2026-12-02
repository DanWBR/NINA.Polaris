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

using NINA.Polaris.Services;
using NINA.Polaris.Services.Alpaca;

namespace NINA.Polaris.Endpoints;

/// <summary>The RIGS Safety Monitor card: pick an Alpaca SafetyMonitor,
/// connect it, read its verdict. The sequencer's Safety trigger and Loop
/// While Safe condition read the same device through <see cref="SafetyState"/>.</summary>
public static class SafetyMonitorEndpoints {
    public static void MapSafetyMonitorEndpoints(this WebApplication app) {
        var group = app.MapGroup("/api/safety");

        group.MapGet("/status", (EquipmentManager equip) => {
            var m = equip.SafetyMonitor;
            return Results.Ok(new {
                selected = m != null,
                connected = m?.IsConnected ?? false,
                name = m?.DeviceName,
                safe = m?.IsSafe,
                driver = equip.SafetyMonitorDriver,
                error = (m as AlpacaSafetyMonitor)?.LastError,
                unsafeReason = SafetyState.UnsafeReason(equip)
            });
        });

        group.MapGet("/discover", (EquipmentManager equip, string? driver) =>
            Results.Ok(equip.GetDiscoveredSafetyMonitorsFor(driver ?? "alpaca")));

        group.MapPost("/select/{deviceId}", (EquipmentManager equip, string deviceId, string? driver) => {
            try {
                equip.SelectSafetyMonitor(driver ?? "alpaca", deviceId);
                return Results.Ok(new { selected = deviceId, driver = driver ?? "alpaca" });
            } catch (Exception ex) when (ex is NotSupportedException or ArgumentException) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        group.MapPost("/connect", async (EquipmentManager equip) => {
            var m = equip.SafetyMonitor;
            if (m == null)
                return Results.BadRequest(new { error = "No safety monitor selected" });
            try {
                return await DeviceConnectGuard.RunAsync(
                    "connect", m.DeviceName,
                    ct => m.ConnectAsync(ct),
                    () => Results.Ok(new { status = "connected", device = m.DeviceName, safe = m.IsSafe }));
            } finally {
                // A monitor that never connected stays unselected, so it
                // can't read as one that went away and stop a sequence.
                if (!m.IsConnected && ReferenceEquals(equip.SafetyMonitor, m)) equip.ClearSafetyMonitor();
            }
        });

        group.MapPost("/disconnect", async (EquipmentManager equip) => {
            var m = equip.SafetyMonitor;
            if (m == null)
                return Results.Ok(new { status = "disconnected" });
            try {
                return await DeviceConnectGuard.RunAsync(
                    "disconnect", m.DeviceName,
                    ct => m.DisconnectAsync(ct),
                    () => Results.Ok(new { status = "disconnected" }));
            } finally {
                // Disconnecting on purpose means "don't watch any more", which
                // is different from a monitor that dropped off the network.
                if (ReferenceEquals(equip.SafetyMonitor, m)) equip.ClearSafetyMonitor();
            }
        });

        group.MapPost("/refresh", async (EquipmentManager equip, CancellationToken ct) => {
            var m = equip.SafetyMonitor;
            if (m == null)
                return Results.BadRequest(new { error = "No safety monitor selected" });
            try {
                await m.RefreshAsync(ct);
                return Results.Ok(new { safe = m.IsSafe, connected = m.IsConnected });
            } catch (Exception ex) when (!ct.IsCancellationRequested) {
                return Results.Problem($"Safety monitor read failed: {ex.Message}");
            }
        });
    }
}
