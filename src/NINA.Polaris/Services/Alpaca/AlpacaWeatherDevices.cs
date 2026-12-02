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

using System.Globalization;
using NINA.Image.Interfaces;

namespace NINA.Polaris.Services.Alpaca;

/// <summary>Parses the <c>host:port[:deviceNumber]</c> identity that Alpaca
/// discovery stores in equipment profiles.</summary>
public static class AlpacaDeviceId {
    public static (string Host, int Port, int Device) Parse(string? deviceId) {
        var parts = (deviceId ?? "").Split(':');
        if (parts.Length is < 2 or > 3 || string.IsNullOrWhiteSpace(parts[0]))
            throw Invalid(deviceId);
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
            throw Invalid(deviceId);
        var dev = 0;
        if (parts.Length == 3
            && (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out dev) || dev < 0))
            throw Invalid(deviceId);
        return (parts[0], port, dev);
    }

    private static ArgumentException Invalid(string? deviceId) =>
        new($"Alpaca device id '{deviceId}' must be host:port[:deviceNumber].", nameof(deviceId));
}

/// <summary>Alpaca ObservingConditions exposed as an <see cref="IWeatherDevice"/>.
/// Alpaca doesn't push changes, so while the device is connected a background
/// loop reads every sensor every <see cref="PollInterval"/> and the properties
/// return the cached values. A sensor the station doesn't implement reads as
/// NaN. Alpaca reports wind in m/s; this class converts it to km/h, the unit
/// INDI uses and the rest of Polaris expects.</summary>
public sealed class AlpacaWeather : IWeatherDevice, IDisposable {
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    private readonly AlpacaClient _c;
    private readonly object _lock = new();
    private CancellationTokenSource? _poll;
    private string _name;
    private bool _connected;
    private double _temperature = double.NaN, _humidity = double.NaN, _dewPoint = double.NaN,
                   _windSpeed = double.NaN, _windGust = double.NaN, _pressure = double.NaN,
                   _cloudCover = double.NaN, _rainRate = double.NaN, _skyQuality = double.NaN;

    public AlpacaWeather(string host, int port, int device = 0) {
        _c = new AlpacaClient(host, port, "observingconditions", device);
        _name = $"Alpaca weather ({host}:{port})";
    }

    public static AlpacaWeather FromDeviceId(string deviceId) {
        var (host, port, dev) = AlpacaDeviceId.Parse(deviceId);
        return new AlpacaWeather(host, port, dev);
    }

    public string DeviceName { get { lock (_lock) return _name; } }
    public bool IsConnected { get { lock (_lock) return _connected; } }
    public double Temperature { get { lock (_lock) return _temperature; } }
    public double Humidity { get { lock (_lock) return _humidity; } }
    public double DewPoint { get { lock (_lock) return _dewPoint; } }
    public double WindSpeed { get { lock (_lock) return _windSpeed; } }
    public double WindGust { get { lock (_lock) return _windGust; } }
    public double Pressure { get { lock (_lock) return _pressure; } }
    public double CloudCover { get { lock (_lock) return _cloudCover; } }
    public double RainRate { get { lock (_lock) return _rainRate; } }
    public double SkyQuality { get { lock (_lock) return _skyQuality; } }
    /// <summary>ObservingConditions has no safe / unsafe verdict of its own.
    /// Pair the station with a safety monitor for that.</summary>
    public bool? IsSafe => null;

    /// <summary>Alpaca wind speed (m/s) to km/h. NaN stays NaN.</summary>
    public static double MetresPerSecondToKph(double v) => double.IsNaN(v) ? v : v * 3.6;

    public async Task ConnectAsync(CancellationToken ct = default) {
        await _c.PutAsync("connected", new() { ["Connected"] = "true" }, ct);
        await ReadAllAsync(ct);
        StartPolling();
    }

    public async Task DisconnectAsync(CancellationToken ct = default) {
        StopPolling();
        try {
            await _c.PutAsync("connected", new() { ["Connected"] = "false" }, ct);
        } finally {
            lock (_lock) _connected = false;
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default) {
        // Refresh is optional in ObservingConditions; a station that doesn't
        // implement it still gets its sensors read again.
        try { await _c.PutAsync("refresh", null, ct); } catch (Exception) when (!ct.IsCancellationRequested) { }
        await ReadAllAsync(ct);
    }

    private async Task ReadAllAsync(CancellationToken ct) {
        var connected = await _c.GetAsync<bool>("connected", ct);
        string? name = null;
        try { name = await _c.GetAsync<string>("name", ct); } catch (Exception) when (!ct.IsCancellationRequested) { }

        // One sensor at a time: small Alpaca servers (a Python script on a
        // Pi) drop requests when nine arrive at once.
        var temperature = await Read("temperature", Temperature, ct);
        var humidity = await Read("humidity", Humidity, ct);
        var dewPoint = await Read("dewpoint", DewPoint, ct);
        var windSpeed = MetresPerSecondToKph(await Read("windspeed", WindSpeed / 3.6, ct));
        var windGust = MetresPerSecondToKph(await Read("windgust", WindGust / 3.6, ct));
        var pressure = await Read("pressure", Pressure, ct);
        var cloudCover = await Read("cloudcover", CloudCover, ct);
        var rainRate = await Read("rainrate", RainRate, ct);
        var skyQuality = await Read("skyquality", SkyQuality, ct);

        lock (_lock) {
            _connected = connected;
            if (!string.IsNullOrWhiteSpace(name)) _name = name;
            _temperature = temperature;
            _humidity = humidity;
            _dewPoint = dewPoint;
            _windSpeed = windSpeed;
            _windGust = windGust;
            _pressure = pressure;
            _cloudCover = cloudCover;
            _rainRate = rainRate;
            _skyQuality = skyQuality;
        }
    }

    /// <summary>One sensor. NaN when the station answers with an Alpaca
    /// error (the sensor isn't implemented or has no value yet); the
    /// previous value when the request itself fails, so that one lost
    /// request doesn't blank a reading for a whole poll.</summary>
    private async Task<double> Read(string sensor, double previous, CancellationToken ct) {
        try { return await _c.GetAsync<double>(sensor, ct); }
        catch (InvalidOperationException) { return double.NaN; }
        catch (Exception) when (!ct.IsCancellationRequested) { return previous; }
    }

    private void StartPolling() {
        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_lock) { previous = _poll; _poll = cts; }
        previous?.Cancel();
        _ = PollLoopAsync(cts.Token);
    }

    private void StopPolling() {
        CancellationTokenSource? poll;
        lock (_lock) { poll = _poll; _poll = null; }
        poll?.Cancel();
    }

    private async Task PollLoopAsync(CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            try {
                await Task.Delay(PollInterval, ct);
                await ReadAllAsync(ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch {
                // The station is unreachable. Keep the last readings and say
                // it is disconnected until a later read succeeds.
                lock (_lock) _connected = false;
            }
        }
    }

    public void Dispose() => StopPolling();
}

/// <summary>Alpaca SafetyMonitor exposed as an <see cref="ISafetyMonitorDevice"/>.
/// While connected, a background loop reads IsSafe every
/// <see cref="PollInterval"/>. If the monitor reports that it is disconnected,
/// it is unsafe, as the ASCOM interface requires. If
/// <see cref="FailuresBeforeUnsafe"/> reads in a row fail, it is unsafe too,
/// so that a monitor that went away can't leave a run going under a sky it
/// no longer watches; one lost reading keeps the previous verdict.</summary>
public sealed class AlpacaSafetyMonitor : ISafetyMonitorDevice, IDisposable {
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    public const int FailuresBeforeUnsafe = 3;

    private readonly AlpacaClient _c;
    private readonly object _lock = new();
    private CancellationTokenSource? _poll;
    private string _name;
    private bool _connected;
    private bool? _isSafe;
    private int _failures;
    private string? _lastError;

    public AlpacaSafetyMonitor(string host, int port, int device = 0) {
        _c = new AlpacaClient(host, port, "safetymonitor", device);
        _name = $"Alpaca safety monitor ({host}:{port})";
    }

    public static AlpacaSafetyMonitor FromDeviceId(string deviceId) {
        var (host, port, dev) = AlpacaDeviceId.Parse(deviceId);
        return new AlpacaSafetyMonitor(host, port, dev);
    }

    public string DeviceName { get { lock (_lock) return _name; } }
    public bool IsConnected { get { lock (_lock) return _connected; } }
    public bool? IsSafe { get { lock (_lock) return _isSafe; } }
    /// <summary>Why the last reading failed, or null when it succeeded.</summary>
    public string? LastError { get { lock (_lock) return _lastError; } }

    public async Task ConnectAsync(CancellationToken ct = default) {
        await _c.PutAsync("connected", new() { ["Connected"] = "true" }, ct);
        try {
            var name = await _c.GetAsync<string>("name", ct);
            if (!string.IsNullOrWhiteSpace(name)) lock (_lock) _name = name;
        } catch (Exception) when (!ct.IsCancellationRequested) { }
        await ReadAsync(ct);
        StartPolling();
    }

    public async Task DisconnectAsync(CancellationToken ct = default) {
        StopPolling();
        try {
            await _c.PutAsync("connected", new() { ["Connected"] = "false" }, ct);
        } finally {
            lock (_lock) { _connected = false; _isSafe = null; _failures = 0; _lastError = null; }
        }
    }

    public Task RefreshAsync(CancellationToken ct = default) => ReadAsync(ct);

    private async Task ReadAsync(CancellationToken ct) {
        var connected = await _c.GetAsync<bool>("connected", ct);
        var safe = connected && await _c.GetAsync<bool>("issafe", ct);
        lock (_lock) {
            _connected = connected;
            _isSafe = safe;
            _failures = 0;
            _lastError = null;
        }
    }

    /// <summary>Record a failed reading. Public for the tests.</summary>
    public void RecordFailure(string error) {
        lock (_lock) {
            _failures++;
            _lastError = error;
            if (_failures >= FailuresBeforeUnsafe) {
                _isSafe = false;
                _connected = false;
            }
        }
    }

    private void StartPolling() {
        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_lock) { previous = _poll; _poll = cts; }
        previous?.Cancel();
        _ = PollLoopAsync(cts.Token);
    }

    private void StopPolling() {
        CancellationTokenSource? poll;
        lock (_lock) { poll = _poll; _poll = null; }
        poll?.Cancel();
    }

    private async Task PollLoopAsync(CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            try {
                await Task.Delay(PollInterval, ct);
                await ReadAsync(ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                RecordFailure(ex.Message);
            }
        }
    }

    public void Dispose() => StopPolling();
}
