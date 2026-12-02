// N.I.N.A. Polaris
// Copyright (C) 2024-2026 Daniel Wagner (DanWBR) and the N.I.N.A. Polaris contributors

using System.Net;
using System.Net.Sockets;
using System.Text;
using NINA.Image.Interfaces;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Alpaca;
using NUnit.Framework;

namespace NINA.Polaris.Test;

[TestFixture]
public class SafetyMonitorTests {
    private sealed class FakeMonitor : ISafetyMonitorDevice {
        public string DeviceName { get; set; } = "Monitor";
        public bool IsConnected { get; set; } = true;
        public bool? IsSafe { get; set; } = true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeWeather : IWeatherDevice {
        public string DeviceName { get; set; } = "Station";
        public bool IsConnected { get; set; } = true;
        public double Temperature => double.NaN;
        public double Humidity => double.NaN;
        public double DewPoint => double.NaN;
        public double WindSpeed => double.NaN;
        public double WindGust => double.NaN;
        public double Pressure => double.NaN;
        public double CloudCover => double.NaN;
        public double RainRate => double.NaN;
        public double SkyQuality => double.NaN;
        public bool? IsSafe { get; set; }
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    [Test]
    public void NothingSelected_IsNotUnsafe() {
        Assert.That(SafetyState.UnsafeReason(null, null), Is.Null);
    }

    [Test]
    public void MonitorSayingSafe_IsNotUnsafe() {
        Assert.That(SafetyState.UnsafeReason(new FakeMonitor(), null), Is.Null);
    }

    [Test]
    public void MonitorSayingUnsafe_IsUnsafe() {
        var reason = SafetyState.UnsafeReason(new FakeMonitor { IsSafe = false, DeviceName = "met.no" }, null);
        Assert.That(reason, Does.Contain("met.no").And.Contain("unsafe"));
    }

    [Test]
    public void MonitorThatStoppedAnswering_IsUnsafe() {
        var reason = SafetyState.UnsafeReason(new FakeMonitor { IsConnected = false, IsSafe = true }, null);
        Assert.That(reason, Does.Contain("not connected"));
    }

    [Test]
    public void MonitorBeforeItsFirstReading_IsNotUnsafe() {
        Assert.That(SafetyState.UnsafeReason(new FakeMonitor { IsSafe = null }, null), Is.Null);
    }

    [Test]
    public void WeatherStationInAlert_IsUnsafe() {
        Assert.That(SafetyState.UnsafeReason(null, new FakeWeather { IsSafe = false }), Does.Contain("Station"));
    }

    [Test]
    public void WeatherStationWithoutAVerdict_IsNotUnsafe() {
        Assert.That(SafetyState.UnsafeReason(null, new FakeWeather { IsSafe = null }), Is.Null);
    }

    [Test]
    public void DisconnectedWeatherStation_DoesNotCount() {
        Assert.That(SafetyState.UnsafeReason(null, new FakeWeather { IsSafe = false, IsConnected = false }), Is.Null);
    }

    [Test]
    public void WindSpeed_IsConvertedFromMetresPerSecondToKph() {
        Assert.That(AlpacaWeather.MetresPerSecondToKph(10), Is.EqualTo(36).Within(1e-9));
        Assert.That(double.IsNaN(AlpacaWeather.MetresPerSecondToKph(double.NaN)), Is.True);
    }

    [TestCase("192.168.1.20:11111", "192.168.1.20", 11111, 0)]
    [TestCase("pi.local:32323:2", "pi.local", 32323, 2)]
    public void DeviceId_ParsesHostPortAndDevice(string id, string host, int port, int dev) {
        Assert.That(AlpacaDeviceId.Parse(id), Is.EqualTo((host, port, dev)));
    }

    [TestCase("")]
    [TestCase("host")]
    [TestCase("host:0")]
    [TestCase("host:11111:-1")]
    public void DeviceId_RejectsMalformedIds(string id) {
        Assert.Throws<ArgumentException>(() => AlpacaDeviceId.Parse(id));
    }

    [Test]
    public void AlpacaMonitor_OneLostReadingKeepsTheVerdict_ThreeMakeItUnsafe() {
        var m = new AlpacaSafetyMonitor("127.0.0.1", 1);
        for (var i = 1; i < AlpacaSafetyMonitor.FailuresBeforeUnsafe; i++) {
            m.RecordFailure("timeout");
            Assert.That(m.IsSafe, Is.Not.False, $"after {i} failure(s)");
        }
        m.RecordFailure("timeout");
        Assert.That(m.IsSafe, Is.False);
        Assert.That(m.IsConnected, Is.False);
        Assert.That(m.LastError, Is.EqualTo("timeout"));
    }

    // ---- Against a fake Alpaca server ----

    private sealed class FakeAlpaca : IDisposable {
        private readonly HttpListener _listener = new();
        public int Port { get; }
        public bool IsSafe { get; set; } = true;

        public FakeAlpaca() {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync() {
            while (_listener.IsListening) {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { return; }
                var action = ctx.Request.Url!.AbsolutePath.TrimEnd('/').Split('/').Last();
                var body = action switch {
                    "connected" => "{\"Value\":true,\"ErrorNumber\":0,\"ErrorMessage\":\"\"}",
                    "name" => "{\"Value\":\"met.no\",\"ErrorNumber\":0,\"ErrorMessage\":\"\"}",
                    "issafe" => $"{{\"Value\":{(IsSafe ? "true" : "false")},\"ErrorNumber\":0,\"ErrorMessage\":\"\"}}",
                    "windspeed" => "{\"Value\":10.0,\"ErrorNumber\":0,\"ErrorMessage\":\"\"}",
                    "temperature" => "{\"Value\":4.5,\"ErrorNumber\":0,\"ErrorMessage\":\"\"}",
                    _ => "{\"Value\":0,\"ErrorNumber\":1024,\"ErrorMessage\":\"Not implemented\"}",
                };
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public void Dispose() { try { _listener.Stop(); _listener.Close(); } catch { } }
    }

    [Test]
    public async Task AlpacaMonitor_ReadsTheVerdictAndTheName() {
        using var server = new FakeAlpaca { IsSafe = false };
        using var m = new AlpacaSafetyMonitor("localhost", server.Port);
        await m.ConnectAsync();
        Assert.That(m.IsConnected, Is.True);
        Assert.That(m.IsSafe, Is.False);
        Assert.That(m.DeviceName, Is.EqualTo("met.no"));
        server.IsSafe = true;
        await m.RefreshAsync();
        Assert.That(m.IsSafe, Is.True);
    }

    [Test]
    public async Task AlpacaWeather_ConvertsWindAndLeavesMissingSensorsAsNaN() {
        using var server = new FakeAlpaca();
        using var w = new AlpacaWeather("localhost", server.Port);
        await w.ConnectAsync();
        Assert.That(w.IsConnected, Is.True);
        Assert.That(w.WindSpeed, Is.EqualTo(36).Within(1e-9));
        Assert.That(w.Temperature, Is.EqualTo(4.5).Within(1e-9));
        Assert.That(double.IsNaN(w.SkyQuality), Is.True);
        Assert.That(w.IsSafe, Is.Null);
    }
}
