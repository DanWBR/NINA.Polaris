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

using NINA.Polaris.Services.Alpaca;

namespace NINA.Polaris.Endpoints;

public static class AlpacaEndpoints {
    public static void MapAlpacaEndpoints(this WebApplication app) {
        var group = app.MapGroup("/api/alpaca");

        // ---- Discovery ----
        group.MapGet("/discover", async (AlpacaDiscovery disc, AlpacaDiscoveryCache cache,
                                          int? timeoutMs, bool? autoConnect) => {
            var to = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs ?? 3000, 200, 15000));
            var servers = await disc.DiscoverServersAsync(to);

            // Flatten + cache so EquipmentManager can offer Alpaca devices
            // in the per-card driver dropdowns without re-broadcasting.
            var flat = new List<AlpacaDiscoveredDevice>();
            foreach (var s in servers) {
                foreach (var d in s.Devices ?? new()) {
                    flat.Add(new AlpacaDiscoveredDevice(
                        Host: s.Host,
                        Port: s.Port,
                        ServerName: s.ServerName ?? "",
                        DeviceType: d.DeviceType,
                        DeviceName: d.DeviceName,
                        DeviceNumber: d.DeviceNumber,
                        UniqueId: d.UniqueID
                    ));
                }
            }
            cache.Replace(flat);

            // autoConnect is true only for an explicit user "Discover"
            // click (the boot-time per-client discovery passes false — see
            // discoverAlpaca in app.js). PUT connected=true on each device
            // so they're warm when the user picks one in a card dropdown.
            // Truly idempotent: read `connected` first and skip the PUT if
            // the device is already online. Connection state is host-owned,
            // so re-toggling a device the host (or another client) already
            // connected can make some drivers re-initialise and disturb a
            // live session. Errors are reported but don't block discovery.
            var autoConnected = new List<object>();
            if (autoConnect != false) {
                var tasks = flat.Select(async d => {
                    try {
                        var http = new AlpacaClient(d.Host, d.Port,
                            d.DeviceType.ToLowerInvariant(), d.DeviceNumber);
                        bool already;
                        try { already = await http.GetAsync<bool>("connected"); }
                        catch { already = false; }
                        if (!already) {
                            await http.PutAsync("connected",
                                new Dictionary<string, string> { ["Connected"] = "true" });
                        }
                        return new { device = d, ok = true, error = (string?)null };
                    } catch (Exception ex) {
                        return new { device = d, ok = false, error = (string?)ex.Message };
                    }
                });
                var results = await Task.WhenAll(tasks);
                foreach (var r in results) {
                    autoConnected.Add(new {
                        host = r.device.Host, port = r.device.Port,
                        deviceType = r.device.DeviceType,
                        deviceNumber = r.device.DeviceNumber,
                        deviceName = r.device.DeviceName,
                        ok = r.ok, error = r.error
                    });
                }
            }

            // Project to camelCase so the frontend can read .devices[].deviceName /
            // .deviceType. AlpacaConfiguredDevice carries [JsonPropertyName] PascalCase
            // attributes (needed to PARSE the response from the Alpaca server upstream
            // -- Alpaca spec is PascalCase), so without this projection the SAME
            // attributes flip ASP.NET's output to PascalCase too and the UI's
            // d.deviceName binding lands on undefined. Same projection in /devices
            // below; keep them in sync.
            return Results.Ok(new {
                count = servers.Count,
                totalDevices = flat.Count,
                autoConnected,
                servers = servers.Select(s => new {
                    host = s.Host,
                    port = s.Port,
                    serverName = s.ServerName,
                    manufacturer = s.Manufacturer,
                    manufacturerVersion = s.ManufacturerVersion,
                    location = s.Location,
                    devices = (s.Devices ?? new()).Select(d => new {
                        deviceName = d.DeviceName,
                        deviceType = d.DeviceType,
                        deviceNumber = d.DeviceNumber,
                        uniqueID = d.UniqueID
                    })
                })
            });
        });

        // ---- Cached discovered devices, by type ----
        // Frontend pulls this when the user picks "Alpaca" in a card's
        // driver dropdown to populate the device-select. Fresh per Discover
        // click; empty after server restart until next Discover.
        group.MapGet("/cached/{deviceType}", (AlpacaDiscoveryCache cache, string deviceType) => {
            var devices = cache.ByType(deviceType).Select(d => new {
                host = d.Host,
                port = d.Port,
                serverName = d.ServerName,
                deviceType = d.DeviceType,
                deviceName = d.DeviceName,
                deviceNumber = d.DeviceNumber,
                deviceId = d.DeviceId,
                uniqueId = d.UniqueId
            });
            return Results.Ok(new {
                deviceType,
                updatedAt = cache.UpdatedAt,
                devices
            });
        });

        // ---- Manual server query (skip discovery, useful behind NAT / for tests) ----
        group.MapGet("/devices", async (string host, int port) => {
            // Reject obvious garbage upfront so the user sees a clean
            // 400 with an actionable message instead of a generic 500
            // wrapping a SocketException. Common typo: "1270.0.0.1"
            // (extra zero) — DNS won't resolve, .NET surfaces a
            // System.Net.Sockets.SocketException which isn't useful
            // to a non-technical user. Same logic as the JS
            // _isValidHostOrIp helper, kept here as defence-in-depth
            // for callers that bypass the UI (curl / scripts / future
            // mobile clients).
            if (string.IsNullOrWhiteSpace(host)) {
                return Results.BadRequest(new { error = "Missing host." });
            }
            if (port < 1 || port > 65535) {
                return Results.BadRequest(new { error = $"Invalid port {port}; must be 1-65535." });
            }
            // System.Uri rejects malformed hostnames + Uri.CheckHostName
            // returns Unknown for "1270.0.0.1" etc.
            var hostKind = Uri.CheckHostName(host);
            if (hostKind == UriHostNameType.Unknown) {
                return Results.BadRequest(new {
                    error = $"'{host}' is not a valid IP address or hostname.",
                    hint = "Check for typos — '1270.0.0.1' is invalid (octet > 255); use '127.0.0.1'."
                });
            }

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var url = $"http://{host}:{port}/management/v1/configureddevices";
            try {
                var resp = await http.GetFromJsonAsync<AlpacaResponse<List<AlpacaConfiguredDevice>>>(url);
                // Project to camelCase keys (see /discover for the why).
                return Results.Ok(new {
                    host, port,
                    devices = (resp?.Value ?? new()).Select(d => new {
                        deviceName = d.DeviceName,
                        deviceType = d.DeviceType,
                        deviceNumber = d.DeviceNumber,
                        uniqueID = d.UniqueID
                    })
                });
            } catch (HttpRequestException ex) {
                // Connection refused / DNS / timeout — server not reachable.
                // 502 Bad Gateway is the right status: our endpoint is up
                // but the upstream Alpaca server isn't.
                return Results.Json(new {
                    error = $"Could not reach Alpaca server at {host}:{port}.",
                    detail = ex.Message,
                    hint = "Confirm the host + port are correct and the Alpaca server is running."
                }, statusCode: 502);
            } catch (TaskCanceledException) {
                return Results.Json(new {
                    error = $"Timeout reading from {host}:{port}.",
                    hint = "Alpaca server is reachable but took longer than 5s to respond."
                }, statusCode: 504);
            } catch (System.Text.Json.JsonException ex) {
                return Results.Json(new {
                    error = $"Alpaca server at {host}:{port} returned invalid JSON.",
                    detail = ex.Message
                }, statusCode: 502);
            } catch (Exception ex) {
                return Results.Problem($"Unexpected error querying {host}:{port}: {ex.Message}");
            }
        });

        // ---- Camera info probe ----
        // Uses AlpacaClient directly (lightweight, no per-property cache
        // setup that the full ICamera adapter does at Connect time) -- this
        // endpoint is meant for the "browse before pairing" UI flow where
        // we don't want side effects of toggling Connected.
        group.MapGet("/camera/info", async (string host, int port, int? device) => {
            var c = new AlpacaClient(host, port, "camera", device ?? 0);
            async Task<T> Safe<T>(string a, T fb) { try { return await c.GetAsync<T>(a) ?? fb; } catch { return fb; } }
            try {
                return Results.Ok(new {
                    name = await Safe<string>("name", ""),
                    description = await Safe<string>("description", ""),
                    connected = await Safe<bool>("connected", false),
                    width = await Safe<int>("cameraxsize", 0),
                    height = await Safe<int>("cameraysize", 0),
                    pixelSizeX = await Safe<double>("pixelsizex", 0d),
                    pixelSizeY = await Safe<double>("pixelsizey", 0d),
                    coolerOn = await Safe<bool>("cooleron", false),
                    ccdTemp = await Safe<double>("ccdtemperature", 0d),
                    setTemp = await Safe<double>("setccdtemperature", 0d),
                    binX = await Safe<int>("binx", 1),
                    maxBinX = await Safe<int>("maxbinx", 1)
                });
            } catch (Exception ex) {
                return Results.Problem($"Alpaca camera query failed: {ex.Message}");
            }
        });

        group.MapPost("/camera/connect", async (string host, int port, int? device, bool connect) => {
            var c = new AlpacaClient(host, port, "camera", device ?? 0);
            try {
                await c.PutAsync("connected",
                    new Dictionary<string, string> { ["Connected"] = connect ? "true" : "false" });
                var nowConnected = await c.GetAsync<bool>("connected");
                return Results.Ok(new { connected = nowConnected });
            } catch (Exception ex) {
                return Results.Problem($"Alpaca camera connect failed: {ex.Message}");
            }
        });

        // ---- Telescope info probe ----
        group.MapGet("/telescope/info", async (string host, int port, int? device) => {
            var scope = new AlpacaTelescope(host, port, device ?? 0);
            try {
                return Results.Ok(new {
                    name = await scope.GetNameAsync(),
                    connected = await scope.GetConnectedAsync(),
                    ra = await scope.GetRightAscensionAsync(),
                    dec = await scope.GetDeclinationAsync(),
                    alt = await scope.GetAltitudeAsync(),
                    az = await scope.GetAzimuthAsync(),
                    slewing = await scope.GetSlewingAsync(),
                    atPark = await scope.GetAtParkAsync(),
                    tracking = await scope.GetTrackingAsync()
                });
            } catch (Exception ex) {
                return Results.Problem($"Alpaca telescope query failed: {ex.Message}");
            }
        });

        group.MapPost("/telescope/connect", async (string host, int port, int? device, bool connect) => {
            var scope = new AlpacaTelescope(host, port, device ?? 0);
            try {
                await scope.SetConnectedAsync(connect);
                return Results.Ok(new { connected = await scope.GetConnectedAsync() });
            } catch (Exception ex) {
                return Results.Problem($"Alpaca telescope connect failed: {ex.Message}");
            }
        });

        // ---- Focuser ----
        group.MapGet("/focuser/info", async (string host, int port, int? device) => {
            var f = new AlpacaFocuser(host, port, device ?? 0);
            try {
                return Results.Ok(new {
                    name = await f.GetNameAsync(),
                    connected = await f.GetConnectedAsync(),
                    position = await f.GetPositionAsync(),
                    maxStep = await f.GetMaxStepAsync(),
                    isMoving = await f.GetIsMovingAsync(),
                    temperature = await f.GetTemperatureAsync(),
                    absolute = await f.GetAbsoluteAsync()
                });
            } catch (Exception ex) { return Results.Problem($"Alpaca focuser query failed: {ex.Message}"); }
        });
        group.MapPost("/focuser/connect", async (string host, int port, int? device, bool connect) => {
            var f = new AlpacaFocuser(host, port, device ?? 0);
            try { await f.SetConnectedAsync(connect); return Results.Ok(new { connected = await f.GetConnectedAsync() }); }
            catch (Exception ex) { return Results.Problem($"Alpaca focuser connect failed: {ex.Message}"); }
        });
        group.MapPost("/focuser/move", async (string host, int port, int? device, int position) => {
            var f = new AlpacaFocuser(host, port, device ?? 0);
            try { await f.MoveAsync(position); return Results.Ok(new { moved = true, target = position }); }
            catch (Exception ex) { return Results.Problem($"Alpaca focuser move failed: {ex.Message}"); }
        });

        // ---- FilterWheel ----
        group.MapGet("/filterwheel/info", async (string host, int port, int? device) => {
            var fw = new AlpacaFilterWheel(host, port, device ?? 0);
            try {
                return Results.Ok(new {
                    name = await fw.GetNameAsync(),
                    connected = await fw.GetConnectedAsync(),
                    position = await fw.GetPositionAsync(),
                    names = await fw.GetNamesAsync(),
                    focusOffsets = await fw.GetFocusOffsetsAsync()
                });
            } catch (Exception ex) { return Results.Problem($"Alpaca filterwheel query failed: {ex.Message}"); }
        });
        group.MapPost("/filterwheel/connect", async (string host, int port, int? device, bool connect) => {
            var fw = new AlpacaFilterWheel(host, port, device ?? 0);
            try { await fw.SetConnectedAsync(connect); return Results.Ok(new { connected = await fw.GetConnectedAsync() }); }
            catch (Exception ex) { return Results.Problem($"Alpaca filterwheel connect failed: {ex.Message}"); }
        });
        group.MapPost("/filterwheel/position", async (string host, int port, int? device, int slot) => {
            var fw = new AlpacaFilterWheel(host, port, device ?? 0);
            try { await fw.SetPositionAsync(slot); return Results.Ok(new { position = slot }); }
            catch (Exception ex) { return Results.Problem($"Alpaca filterwheel position failed: {ex.Message}"); }
        });

        // ---- Rotator ----
        group.MapGet("/rotator/info", async (string host, int port, int? device) => {
            var r = new AlpacaRotator(host, port, device ?? 0);
            try {
                return Results.Ok(new {
                    name = await r.GetNameAsync(),
                    connected = await r.GetConnectedAsync(),
                    position = await r.GetPositionAsync(),
                    targetPosition = await r.GetTargetPositionAsync(),
                    isMoving = await r.GetIsMovingAsync(),
                    reverse = await r.GetReverseAsync()
                });
            } catch (Exception ex) { return Results.Problem($"Alpaca rotator query failed: {ex.Message}"); }
        });
        group.MapPost("/rotator/connect", async (string host, int port, int? device, bool connect) => {
            var r = new AlpacaRotator(host, port, device ?? 0);
            try { await r.SetConnectedAsync(connect); return Results.Ok(new { connected = await r.GetConnectedAsync() }); }
            catch (Exception ex) { return Results.Problem($"Alpaca rotator connect failed: {ex.Message}"); }
        });
        group.MapPost("/rotator/move", async (string host, int port, int? device, double degrees) => {
            var r = new AlpacaRotator(host, port, device ?? 0);
            try { await r.MoveAbsoluteAsync(degrees); return Results.Ok(new { target = degrees }); }
            catch (Exception ex) { return Results.Problem($"Alpaca rotator move failed: {ex.Message}"); }
        });

        // ---- Dome ----
        group.MapGet("/dome/info", async (string host, int port, int? device) => {
            var d = new AlpacaDome(host, port, device ?? 0);
            try {
                return Results.Ok(new {
                    name = await d.GetNameAsync(),
                    connected = await d.GetConnectedAsync(),
                    azimuth = await d.GetAzimuthAsync(),
                    atPark = await d.GetAtParkAsync(),
                    atHome = await d.GetAtHomeAsync(),
                    slewing = await d.GetSlewingAsync(),
                    shutterStatus = await d.GetShutterStatusAsync(),
                    slaved = await d.GetSlavedAsync()
                });
            } catch (Exception ex) { return Results.Problem($"Alpaca dome query failed: {ex.Message}"); }
        });
        group.MapPost("/dome/connect", async (string host, int port, int? device, bool connect) => {
            var d = new AlpacaDome(host, port, device ?? 0);
            try { await d.SetConnectedAsync(connect); return Results.Ok(new { connected = await d.GetConnectedAsync() }); }
            catch (Exception ex) { return Results.Problem($"Alpaca dome connect failed: {ex.Message}"); }
        });
        group.MapPost("/dome/shutter/{action}", async (string action, string host, int port, int? device) => {
            var d = new AlpacaDome(host, port, device ?? 0);
            try {
                if (action == "open") await d.OpenShutterAsync();
                else if (action == "close") await d.CloseShutterAsync();
                else return Results.BadRequest(new { error = "action must be open or close" });
                return Results.Ok(new { shutter = action });
            } catch (Exception ex) { return Results.Problem($"Alpaca dome shutter failed: {ex.Message}"); }
        });
        group.MapPost("/dome/park", async (string host, int port, int? device) => {
            var d = new AlpacaDome(host, port, device ?? 0);
            try { await d.ParkAsync(); return Results.Ok(new { parked = true }); }
            catch (Exception ex) { return Results.Problem($"Alpaca dome park failed: {ex.Message}"); }
        });
        group.MapPost("/dome/slew", async (string host, int port, int? device, double azimuth) => {
            var d = new AlpacaDome(host, port, device ?? 0);
            try { await d.SlewToAzimuthAsync(azimuth); return Results.Ok(new { azimuth }); }
            catch (Exception ex) { return Results.Problem($"Alpaca dome slew failed: {ex.Message}"); }
        });

        // ---- CoverCalibrator (flat panel) ----
        // Alpaca's modern flat-panel interface is "covercalibrator". A separate
        // "Switch" device (power boxes) has its own routes further down.
        group.MapGet("/covercalibrator/info", async (string host, int port, int? device) => {
            var c = new AlpacaCoverCalibrator(host, port, device ?? 0);
            try {
                return Results.Ok(new {
                    name = await c.GetNameAsync(),
                    connected = await c.GetConnectedAsync(),
                    calibratorState = await c.GetCalibratorStateAsync(),
                    coverState = await c.GetCoverStateAsync(),
                    brightness = await c.GetBrightnessAsync(),
                    maxBrightness = await c.GetMaxBrightnessAsync()
                });
            } catch (Exception ex) { return Results.Problem($"Alpaca covercalibrator query failed: {ex.Message}"); }
        });
        group.MapPost("/covercalibrator/connect", async (string host, int port, int? device, bool connect) => {
            var c = new AlpacaCoverCalibrator(host, port, device ?? 0);
            try { await c.SetConnectedAsync(connect); return Results.Ok(new { connected = await c.GetConnectedAsync() }); }
            catch (Exception ex) { return Results.Problem($"Alpaca covercalibrator connect failed: {ex.Message}"); }
        });
        group.MapPost("/covercalibrator/cover/{action}", async (string action, string host, int port, int? device) => {
            var c = new AlpacaCoverCalibrator(host, port, device ?? 0);
            try {
                if (action == "open") await c.OpenCoverAsync();
                else if (action == "close") await c.CloseCoverAsync();
                else return Results.BadRequest(new { error = "action must be open or close" });
                return Results.Ok(new { cover = action });
            } catch (Exception ex) { return Results.Problem($"Alpaca covercalibrator cover failed: {ex.Message}"); }
        });
        group.MapPost("/covercalibrator/calibrator", async (string host, int port, int? device, int? brightness) => {
            var c = new AlpacaCoverCalibrator(host, port, device ?? 0);
            try {
                if (brightness.HasValue) await c.CalibratorOnAsync(brightness.Value);
                else await c.CalibratorOffAsync();
                return Results.Ok(new { brightness = brightness ?? 0, on = brightness.HasValue });
            } catch (Exception ex) { return Results.Problem($"Alpaca covercalibrator failed: {ex.Message}"); }
        });

        // ---- ObservingConditions (weather) ----
        group.MapGet("/observingconditions/info", async (string host, int port, int? device) => {
            var w = new AlpacaObservingConditions(host, port, device ?? 0);
            try {
                return Results.Ok(new {
                    name = await w.GetNameAsync(),
                    connected = await w.GetConnectedAsync(),
                    cloudCover = await w.GetCloudCoverAsync(),
                    dewPoint = await w.GetDewPointAsync(),
                    humidity = await w.GetHumidityAsync(),
                    pressure = await w.GetPressureAsync(),
                    rainRate = await w.GetRainRateAsync(),
                    skyBrightness = await w.GetSkyBrightnessAsync(),
                    skyQuality = await w.GetSkyQualityAsync(),
                    skyTemperature = await w.GetSkyTemperatureAsync(),
                    temperature = await w.GetTemperatureAsync(),
                    windDirection = await w.GetWindDirectionAsync(),
                    windGust = await w.GetWindGustAsync(),
                    windSpeed = await w.GetWindSpeedAsync()
                });
            } catch (Exception ex) { return Results.Problem($"Alpaca observingconditions query failed: {ex.Message}"); }
        });
        group.MapPost("/observingconditions/connect", async (string host, int port, int? device, bool connect) => {
            var w = new AlpacaObservingConditions(host, port, device ?? 0);
            try { await w.SetConnectedAsync(connect); return Results.Ok(new { connected = await w.GetConnectedAsync() }); }
            catch (Exception ex) { return Results.Problem($"Alpaca observingconditions connect failed: {ex.Message}"); }
        });

        // ---- SafetyMonitor ----
        // Probe and raw connect for the Alpaca Discover panel. The RIGS
        // Safety Monitor card binds the device through /api/safety/*.
        group.MapGet("/safetymonitor/info", async (string host, int port, int? device) => {
            var c = new AlpacaClient(host, port, "safetymonitor", device ?? 0);
            try {
                var connected = await c.GetAsync<bool>("connected");
                return Results.Ok(new {
                    name = await c.GetAsync<string>("name"),
                    connected,
                    isSafe = connected ? await c.GetAsync<bool>("issafe") : (bool?)null
                });
            } catch (Exception ex) { return Results.Problem($"Alpaca safetymonitor query failed: {ex.Message}"); }
        });
        group.MapPost("/safetymonitor/connect", async (string host, int port, int? device, bool connect) => {
            var c = new AlpacaClient(host, port, "safetymonitor", device ?? 0);
            try {
                await c.PutAsync("connected", new() { ["Connected"] = connect ? "true" : "false" });
                return Results.Ok(new { connected = await c.GetAsync<bool>("connected") });
            } catch (Exception ex) { return Results.Problem($"Alpaca safetymonitor connect failed: {ex.Message}"); }
        });

        // ---- Switch (power box / relay boards) ----
        // The Alpaca Discover panel offers a Connect/Probe button for any
        // discovered Switch device, so the raw-probe routes have to exist here
        // too (the equipment-card flow uses /api/switch/* instead). Thin wrapper
        // over AlpacaSwitch, same shape as the other device types above.
        group.MapGet("/switch/info", async (string host, int port, int? device) => {
            var s = new AlpacaSwitch(host, port, device ?? 0);
            try {
                return Results.Ok(new {
                    name = await s.GetNameAsync(),
                    connected = await s.GetConnectedAsync(),
                    switchCount = await s.GetMaxSwitchAsync()
                });
            } catch (Exception ex) { return Results.Problem($"Alpaca switch query failed: {ex.Message}"); }
        });
        group.MapPost("/switch/connect", async (string host, int port, int? device, bool connect) => {
            var s = new AlpacaSwitch(host, port, device ?? 0);
            try {
                if (connect) await s.ConnectAsync(); else await s.DisconnectAsync();
                return Results.Ok(new { connected = await s.GetConnectedAsync() });
            } catch (Exception ex) { return Results.Problem($"Alpaca switch connect failed: {ex.Message}"); }
        });
    }
}