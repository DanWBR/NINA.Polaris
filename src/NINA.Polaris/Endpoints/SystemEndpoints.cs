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

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using NINA.Polaris.Services;

namespace NINA.Polaris.Endpoints;

public static class SystemEndpoints {
    public static void MapSystemEndpoints(this WebApplication app) {
        var group = app.MapGroup("/api/system");

        // ----- USB re-enumeration -------------------------------------
        //
        // A device that drops off the bus mid session (a camera that stops
        // appearing, a focuser whose serial adapter renumbered) normally means
        // a trip to the telescope to replug a cable. This does it from here.
        // The listing comes from UsbScanService, which already knows how to
        // read the bus (and whether a driver bound to each device, which is
        // what tells a dead cable from a missing module).
        group.MapGet("/usb", (UsbResetService reset, UsbScanService scan) => {
            var s = scan.Scan();
            return Results.Ok(new {
                supported = reset.IsSupported,
                devices = s.Devices.Select(d => new {
                    id = d.Path, vendorProduct = d.VendorId + ":" + d.ProductId,
                    name = d.Product, manufacturer = d.Manufacturer,
                    speedMbps = d.SpeedMbps, driverBound = d.DriverBound
                }),
                serialPorts = s.SerialPorts.Select(p => new { byId = p.ByIdName, device = p.Device })
            });
        });

        group.MapPost("/usb/reset", async (UsbResetService usb, CancellationToken ct) => {
            var r = await usb.ResetAsync(ct);
            if (!r.Ok) return Results.BadRequest(new { error = r.Error });
            return Results.Ok(new {
                ok = true,
                method = r.Method,
                reset = r.Reset,
                skipped = r.Skipped,
                appeared = r.Appeared,
                disappeared = r.Disappeared,
                after = r.After,
                restartedDrivers = r.RestartedDrivers
            });
        });

        // Anonymous instance-identify endpoint for the mobile app's discovery
        // FALLBACK. On hotspot networks (the SBC's own AP, or the phone
        // tethering the SBC) mDNS multicast frequently never reaches the
        // phone, so ZeroConf finds nothing even though the server is one hop
        // away, the app then probes candidate addresses (known origins +
        // well-known hotspot gateways) with a plain fetch. CORS-open on
        // purpose: the Capacitor shell runs on https://localhost and must be
        // able to READ this reply cross-origin. Exposes only what the mDNS
        // TXT record already broadcasts to the whole LAN, no secrets, and
        // auth still gates everything else (exempted in AuthMiddleware).
        app.MapGet("/api/identify", (ProfileService profiles, MdnsService mdns, HttpContext ctx) => {
            ctx.Response.Headers.AccessControlAllowOrigin = "*";
            var friendly = profiles.Active.DeviceFriendlyName;
            if (string.IsNullOrWhiteSpace(friendly)) friendly = mdns.InstanceName;
            return Results.Ok(new {
                app = "polaris",
                instance = mdns.InstanceName,
                friendly,
                hostname = Environment.MachineName
            });
        });

        group.MapGet("/geocode", async (string query, int? limit, GeocodingService geo) => {
            if (string.IsNullOrWhiteSpace(query))
                return Results.BadRequest(new { error = "query parameter required" });
            try {
                var results = await geo.SearchAsync(query, limit ?? 5);
                return Results.Ok(new {
                    query,
                    count = results.Count,
                    results
                });
            } catch (TimeoutException ex) {
                return Results.Problem(ex.Message, statusCode: 504);
            } catch (InvalidOperationException ex) {
                return Results.Problem(ex.Message, statusCode: 502);
            }
        });

        // Towns inside a map window, biggest first, from the bundled index. The
        // Observatory map picker asks for these on every pan and zoom so the
        // operator has named places to steer by when there is no internet for
        // tiles. Cheap: a linear pass over 70,000 rows in memory.
        group.MapGet("/cities", (double south, double north, double west, double east, int? limit,
                                 CityGazetteer cities) => {
            if (double.IsNaN(south) || double.IsNaN(north) || double.IsNaN(west) || double.IsNaN(east)
                || south < -90 || north > 90 || south > north || west < -180 || east > 180)
                return Results.BadRequest(new { error = "south/north in -90..90, west/east in -180..180, south <= north" });
            var hits = cities.InBox(south, north, west, east, limit ?? 120);
            return Results.Ok(hits.Select(c => new {
                name = c.Name, admin1 = c.Admin1, country = c.Country,
                latitude = c.Latitude, longitude = c.Longitude, population = c.Population
            }));
        });

        group.MapGet("/relay", (RelayClient relay, ProfileService profiles) => {
            var p = profiles.Active;
            return Results.Ok(new {
                state = relay.State.ToString().ToLowerInvariant(),
                hostname = relay.AssignedHostname,
                lastError = relay.LastError,
                enabled = p?.RelayEnabled ?? false,
                serverUrl = p?.RelayServerUrl ?? "",
                // The token itself never leaves the host; the UI only needs to
                // know whether one is stored so it can show a placeholder.
                hasToken = !string.IsNullOrEmpty(p?.RelayToken)
            });
        });

        // Save the relay settings from the SETTINGS card and re-establish the
        // tunnel in place. Token semantics mirror the storage-push password:
        // null = keep the stored one, empty string = clear it.
        group.MapPost("/relay/config", async (RelayConfigRequest req,
            RelayClient relay, ProfileService profiles) => {
            var p = profiles.Active;
            if (p == null) return Results.Problem("no active profile", statusCode: 500);
            if (req.Enabled.HasValue) p.RelayEnabled = req.Enabled.Value;
            if (req.ServerUrl != null) p.RelayServerUrl = req.ServerUrl.Trim();
            if (req.Token != null) p.RelayToken = req.Token.Trim();
            profiles.Save();
            await relay.RestartAsync();
            return Results.Ok(new {
                state = relay.State.ToString().ToLowerInvariant(),
                hostname = relay.AssignedHostname,
                lastError = relay.LastError,
                enabled = p.RelayEnabled,
                serverUrl = p.RelayServerUrl,
                hasToken = !string.IsNullOrEmpty(p.RelayToken)
            });
        });

        // Which SBC config TUIs are installed, so the UI can offer an
        // "Optimize SBC" launcher (runs them via the Remote Terminal over SSH
        // to localhost; root is the user's own sudo). Linux-only; cheap path
        // probe, no subprocess.
        // ---- Clone this USB stick onto an internal disk -------------------
        //
        // Writing the image to the disk you want to boot from is the awkward
        // part of setting a mini PC up, so the image can install ITSELF: boot
        // from the stick, pick the SSD here, and the running system is cloned
        // onto it. The dangerous work lives in polaris-install-to-disk, the
        // same script an SSH user runs; these endpoints only enumerate and
        // launch it.
        group.MapGet("/install-targets", (DiskInstallService disk) =>
            Results.Ok(disk.GetTargets()));

        group.MapGet("/install-to-disk/status", (DiskInstallService disk) => Results.Ok(new {
            running = disk.IsRunning,
            succeeded = disk.LastSucceeded,
            log = disk.Log
        }));

        group.MapPost("/install-to-disk", (DiskInstallRequest req, DiskInstallService disk) => {
            var targets = disk.GetTargets();
            if (!targets.Available)
                return Results.BadRequest(new { error = targets.Reason ?? "not available here" });
            var chosen = targets.Targets.FirstOrDefault(t => t.Device == req.Device);
            if (chosen == null)
                return Results.BadRequest(new { error = "unknown device" });
            if (chosen.IsBootDisk)
                return Results.BadRequest(new { error = "that is the disk the system booted from" });
            if (!disk.Start(req.Device))
                return Results.Conflict(new { error = "an install is already running" });
            return Results.Ok(new { status = "started", device = req.Device });
        });

        // Host self-check. Read-only by design: it reports and never repairs.
        // `format=text` is what the boot-time dump writes to the boot partition
        // and what people paste into a bug report, so it has to be readable
        // with no tooling at all.
        group.MapGet("/diagnostics", async (DiagnosticsService diag, string? format,
                                            CancellationToken ct) => {
            var report = await diag.RunAsync(ct);
            return string.Equals(format, "text", StringComparison.OrdinalIgnoreCase)
                ? Results.Text(DiagnosticsService.ToText(report), "text/plain; charset=utf-8")
                : Results.Ok(report);
        });

        group.MapGet("/sbc-tools", () => {
            bool Has(params string[] paths) =>
                OperatingSystem.IsLinux() && paths.Any(System.IO.File.Exists);
            return Results.Ok(new {
                raspiConfig = Has("/usr/bin/raspi-config", "/usr/sbin/raspi-config"),
                armbianConfig = Has("/usr/bin/armbian-config", "/usr/sbin/armbian-config"),
                kind = HostInfo.Current.Kind
            });
        });

        // session=true adds what is going on: guiding, captures, focus, the
        // meridian. Left out by default, because the update page polls this
        // while the host restarts and only reads the version.
        group.MapGet("/status", (EquipmentManager equip, EquipmentSnapshotService snapshot, bool? session,
                                 NINA.Polaris.WebSocket.SessionSummary summary) => {
            var process = Process.GetCurrentProcess();
            // PA-7: surface the auto-incrementing 0.1.{days}.{seconds/2}
            // version that NINA.Polaris.csproj computes at build time.
            // GetExecutingAssembly() returns this DLL, the AssemblyVersion
            // and InformationalVersion attributes are both set to the
            // same VersionPrefix in csproj. UI banner reads `version`.
            var asm = Assembly.GetExecutingAssembly();
            var asmVer = asm.GetName().Version?.ToString() ?? "0.0.0.0";
            var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion ?? asmVer;
            // PA-7b: belt-and-suspenders, the csproj sets
            // IncludeSourceRevisionInInformationalVersion=false, but
            // some SDK versions / source-link configurations still
            // append "+{git-sha}". Strip anything past '+' so the UI
            // badge stays compact (the build hash is recoverable from
            // git log when needed).
            var plus = infoVer.IndexOf('+');
            if (plus > 0) infoVer = infoVer.Substring(0, plus);
            return Results.Ok(new {
                version = infoVer,
                versionParts = asmVer,
                platform = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                memoryMb = process.WorkingSet64 / (1024 * 1024),
                uptime = (DateTime.UtcNow - process.StartTime.ToUniversalTime()).ToString(@"d\.hh\:mm\:ss"),
                dotnetVersion = RuntimeInformation.FrameworkDescription,
                session = session == true ? summary.Build() : null,
                // The snapshot the status tick serves, refreshed every second
                // on its own thread, so a device that blocks a read (issue
                // #101: a camera mid-exposure) cannot hold up this request.
                equipment = snapshot.Latest ?? equip.GetEquipmentStatus()
            });
        });

        // GX-10: surface the HTTPS listener + cert metadata so the
        // Settings UI can render a "use this URL for WebGPU" banner +
        // a fingerprint the user can verify against Chrome's
        // cert-details dialog. Doesn't include anything sensitive
        // (the cert is self-signed; the PFX stays on the server).
        group.MapGet("/https-info",
            (IConfiguration cfg,
             SelfSignedCertService certSvc,
             HttpRequest req) => {
            var httpsEnabled = cfg.GetValue("Server:Https:Enabled", true);
            var httpPort  = cfg.GetValue("Server:Http:Port",  5080);
            var httpsPort = cfg.GetValue("Server:Https:Port", 5000);
            // Suggest concrete URLs the client can click on by mixing
            // the SAN-list names with the configured ports. We surface
            // the host the request came in on first (most relevant),
            // then a couple of LAN-friendly aliases.
            var sans = certSvc.SanEntries();
            string Decorate(string host, bool secure) {
                // IPv6 addresses need brackets in URL form. ":" present
                // and not at end → IPv6 literal.
                if (host.Contains(":") && !host.EndsWith(":")) host = "[" + host + "]";
                var port = secure ? httpsPort : httpPort;
                var defaultPort = secure ? 443 : 80;
                return (secure ? "https://" : "http://") + host
                    + (port == defaultPort ? "" : ":" + port);
            }
            return Results.Ok(new {
                httpsEnabled,
                httpPort,
                httpsPort,
                fingerprint = httpsEnabled ? certSvc.Fingerprint : null,
                // GX-12q2: SHA-256 is what modern browsers actually show
                // in their cert-details dialog. SHA-1 kept for legacy
                // tooling that might still query it.
                fingerprintSha256 = httpsEnabled ? certSvc.Fingerprint256 : null,
                // Names baked into the cert. Client picks the one
                // that matches what they typed into the address bar.
                hostnames = sans,
                requestHost = req.Host.Host,
                // Convenience: ready-to-click URLs for the top few hosts.
                exampleHttpUrls  = sans.Take(6).Select(s => Decorate(s, false)).ToArray(),
                exampleHttpsUrls = httpsEnabled
                    ? sans.Take(6).Select(s => Decorate(s, true)).ToArray()
                    : Array.Empty<string>()
            });
        });

        // GX-12q: Download the server's public certificate (PEM-encoded
        // DER, the format that Windows / macOS / iOS / Linux all accept
        // in their "import a root CA" dialogs). Stream it as
        // application/x-x509-ca-cert with a Content-Disposition so the
        // browser pops the save-or-install dialog instead of rendering
        // text. Public bytes only, the PFX with the private key
        // stays on the server and is never exposed.
        group.MapGet("/server-cert", (SelfSignedCertService certSvc) => {
            var cert = certSvc.GetOrCreate();
            var derBytes = cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert);
            // PEM wrapper makes desktop "double-click to install" work
            // reliably on every OS; raw DER would also work but Windows
            // sometimes opens it in Notepad instead of certmgr.
            var b64 = Convert.ToBase64String(derBytes,
                Base64FormattingOptions.InsertLineBreaks);
            var pem = "-----BEGIN CERTIFICATE-----\n"
                + b64 + "\n-----END CERTIFICATE-----\n";
            var bytes = System.Text.Encoding.ASCII.GetBytes(pem);
            return Results.File(bytes, "application/x-x509-ca-cert",
                fileDownloadName: "polaris-root.crt");
        });

        // Profiles
        group.MapGet("/profiles", (ProfileService profiles) => {
            var list = profiles.ListProfiles();
            return Results.Ok(new {
                active = profiles.Active.Name,
                profiles = list
            });
        });

        group.MapGet("/profile", (ProfileService profiles) => {
            return Results.Ok(profiles.Active);
        });

        // A PATCH, not a replace: a field the client leaves out keeps the value
        // the host already has.
        //
        // It used to bind a whole UserProfile and copy every field across, so
        // anything the body omitted arrived as its type's default and was
        // written as such. That is a loaded gun: a client that had not yet read
        // the profile, or a caller that only wanted to change one thing, would
        // silently reset the location to 0,0 and auto-connect to off. It fired
        // in the field on 2026-09-08. Four fields had already grown their own
        // "only if non-empty" guard, one bug at a time; this makes that the rule
        // for all of them instead.
        group.MapPut("/profile", (System.Text.Json.JsonElement body, ProfileService profiles) => {
            if (body.ValueKind != System.Text.Json.JsonValueKind.Object)
                return Results.BadRequest(new { error = "Expected a JSON object." });
            profiles.UpdateSettings(p => ApplyProfilePatch(body, p));
            return Results.Ok(new { message = "Profile saved" });
        });

        // Dedicated UI-language setter. Separate from PUT /profile (which binds
        // a full UserProfile and would clobber every other setting) so the
        // language picker can persist just this one field. The browser's
        // localStorage stays the source of truth; this only seeds a fresh
        // browser / the Android wrapper.
        group.MapPut("/ui-language", (UiLanguageRequest req, ProfileService profiles) => {
            var lang = (req?.Language ?? "").Trim();
            var allowed = new[] { "en", "pt-BR", "es", "fr", "de", "ru" };
            if (!allowed.Contains(lang)) return Results.BadRequest(new { error = "unsupported language" });
            profiles.UpdateSettings(p => p.UiLanguage = lang);
            return Results.Ok(new { language = lang });
        });

        group.MapPost("/profile/save-as", (SaveAsRequest request, ProfileService profiles) => {
            profiles.SaveAs(request.Name);
            return Results.Ok(new { message = $"Profile saved as '{request.Name}'" });
        });

        group.MapPost("/profile/load/{id}", (string id, ProfileService profiles) => {
            if (profiles.LoadProfile(id))
                return Results.Ok(new { message = "Profile loaded", name = profiles.Active.Name });
            return Results.NotFound(new { error = "Profile not found" });
        });

        // ---- Full-settings backup / restore (BACKUP-RESTORE) ----
        // Export the active profile verbatim (same shape as active.json) so the
        // user keeps a complete backup and never has to re-enter a whole rig or
        // the network-share credentials again. NOTE: this file contains saved
        // secrets (e.g. the SMB password) so the operator is told to keep it
        // safe; the whole point is that a restore brings those back.
        group.MapGet("/profile/export", (ProfileService profiles) => {
            return Results.Text(profiles.ExportActiveJson(), "application/json");
        });

        group.MapPost("/profile/import", async (HttpRequest request, ProfileService profiles,
                ILogger<ProfileService> logger) => {
            string json;
            using (var reader = new StreamReader(request.Body))
                json = await reader.ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(json))
                return Results.BadRequest(new { error = "Empty settings file" });
            try {
                profiles.ImportProfile(json);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Settings import failed");
                return Results.BadRequest(new { error = "Not a valid Polaris settings file: " + ex.Message });
            }
            return Results.Ok(new { message = "Settings restored", name = profiles.Active.Name });
        });

        // Factory reset: wipe ALL configuration back to a fresh
        // install so the operator can ship a clean distribution image
        // with none of their rigs, location, password, camera quirks,
        // or test data. The active profile (+ every named profile and
        // the auth sessions) is reset to defaults, and the sibling
        // cache dirs (studio frame index, on-disk debug logs, editor
        // sidecars) are removed best-effort. Captured images in the
        // operator's output folder are intentionally left alone --
        // that is data, not config. The client clears its own
        // localStorage + reloads after this returns.
        group.MapPost("/factory-reset", (ProfileService profiles, ILogger<ProfileService> logger) => {
            int removed;
            try {
                removed = profiles.FactoryReset();
            } catch (Exception ex) {
                logger.LogError(ex, "Factory reset: profile wipe failed");
                return Results.Problem("Factory reset failed: " + ex.Message);
            }

            // Best-effort wipe of sibling cache directories. Derive the
            // app root from the profile dir (.../NINA.Polaris/profiles
            // -> .../NINA.Polaris) and remove the studio index + logs.
            // Per-dir errors are swallowed so a locked file doesn't
            // abort the reset -- the profile is already gone by here.
            try {
                var appRoot = Directory.GetParent(profiles.DataDir)?.FullName;
                if (!string.IsNullOrEmpty(appRoot)) {
                    foreach (var sub in new[] { "studio", "logs" }) {
                        var dir = Path.Combine(appRoot, sub);
                        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                        catch (Exception ex) { logger.LogWarning(ex, "Factory reset: could not remove {Dir}", dir); }
                    }
                }
            } catch (Exception ex) {
                logger.LogWarning(ex, "Factory reset: cache cleanup skipped");
            }

            // Editor sidecars live under a separate LocalAppData root.
            try {
                var sidecars = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Polaris", "sidecars");
                if (Directory.Exists(sidecars)) Directory.Delete(sidecars, true);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Factory reset: could not remove editor sidecars");
            }

            logger.LogWarning("Factory reset done ({Count} config file(s) removed); "
                + "app is now at first-run defaults.", removed);
            return Results.Ok(new {
                message = "Factory reset complete. Reloading to first-run state.",
                filesRemoved = removed
            });
        });

        // CLOCK-1: client-driven wall-clock sync. The /clock GET is
        // cheap status (used by Settings + the activity-bar chip);
        // POST /clock/sync writes the client's UTC into the system
        // clock via timedatectl (Linux only, polkit-allowed for the
        // polaris user). Both are gated by AuthMiddleware like every
        // other /api/* route.
        group.MapGet("/clock", async (ClockSyncService clock, CancellationToken ct) => {
            var ntp = await clock.GetNtpStatusAsync(ct);
            return Results.Ok(new {
                serverUtcNow = clock.ServerUtcNow().ToString("o"),
                supported = clock.IsSupported,
                // What the host thinks its timezone is. A stock image says
                // "UTC", which is what made every saved FITS carry a DATE-LOC
                // equal to DATE-UTC until the browser pushed its own zone.
                timeZone = clock.CurrentTimeZoneId,
                ntp = new { available = ntp.Available, enabled = ntp.Enabled, synchronized = ntp.Synchronized }
            });
        });

        // Internet time (NTP) on or off, from Settings, Clock.
        group.MapPost("/clock/ntp", async (ClockSyncService clock, NtpRequest req, CancellationToken ct) => {
            if (req?.Enabled == null) return Results.BadRequest(new { error = "enabled (true or false) is required" });
            var (ntp, error) = await clock.SetNtpAsync(req.Enabled.Value, ct);
            var body = new {
                ok = error == null,
                error,
                ntp = new { available = ntp.Available, enabled = ntp.Enabled, synchronized = ntp.Synchronized }
            };
            return error == null ? Results.Ok(body) : Results.Json(body, statusCode: clock.IsSupported ? 500 : 501);
        });

        // Timezone on its own. Kept apart from /clock/sync because the two
        // have different risk: moving the zone does not move the instant, so
        // it is safe to apply without asking, while jumping the wall clock
        // mid-sequence wrecks frame timestamps and stays user-initiated.
        group.MapPost("/clock/timezone", async (ClockSyncService clock,
                TimeZoneRequest req, CancellationToken ct) => {
            if (req == null || string.IsNullOrWhiteSpace(req.TimeZone)) {
                return Results.BadRequest(new { error = "timeZone is required (IANA id)" });
            }
            if (!clock.IsSupported) {
                return Results.Json(new {
                    ok = false,
                    error = "Setting the timezone is Linux-only on this host. "
                          + "Use the OS date and time settings."
                }, statusCode: 501);
            }
            var applied = await clock.SetTimeZoneAsync(req.TimeZone, ct);
            if (applied == null) {
                return Results.Json(new {
                    ok = false,
                    error = $"Could not set the timezone to '{req.TimeZone}'. "
                          + "Check the host log for the timedatectl error.",
                    timeZone = clock.CurrentTimeZoneId
                }, statusCode: 500);
            }
            return Results.Ok(new { ok = true, timeZone = applied });
        });

        group.MapPost("/clock/sync", async (ClockSyncService clock,
                ClockSyncRequest req, CancellationToken ct) => {
            if (req == null || string.IsNullOrWhiteSpace(req.ClientUtc)) {
                return Results.BadRequest(new { error = "clientUtc is required (ISO-8601)" });
            }
            // DateTimeStyles.RoundtripKind is MUTUALLY EXCLUSIVE with
            // AssumeUniversal / AdjustToUniversal -- the runtime throws
            // ArgumentException when you combine them. Pre-fix the
            // call crashed every clock-sync request with a 500 because
            // of that. Drop RoundtripKind: AssumeUniversal +
            // AdjustToUniversal handles both ISO-8601 forms we care
            // about (the JS toISOString() always emits a trailing Z;
            // AssumeUniversal also covers the rare case where the
            // client sends a timezone-less string).
            if (!DateTime.TryParse(req.ClientUtc, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal
                    | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var parsed)) {
                return Results.BadRequest(new { error = "clientUtc must be ISO-8601" });
            }
            // Short-circuit on platforms that physically can't do it
            // (Windows / macOS). 501 Not Implemented is the right code:
            // the route exists but the host can't honour it. Previously
            // returned 500 which surfaced as a generic crash in the
            // browser console.
            if (!clock.IsSupported) {
                return Results.Json(new {
                    ok = false,
                    error = "Clock sync is Linux-only on this host. "
                          + "Use the OS clock settings or enable NTP."
                }, statusCode: 501);
            }
            var result = await clock.SetUtcAsync(parsed, req.ClientTimeZone, ct);
            if (!result.Ok) {
                return Results.Json(new {
                    ok = false,
                    error = result.Error,
                    serverUtcNow = result.ServerUtcNow.ToString("o")
                }, statusCode: 500);
            }
            return Results.Ok(new {
                ok = true,
                serverUtcNow = result.ServerUtcNow.ToString("o"),
                residualSkewSeconds = result.ResidualSkewSeconds,
                timeZone = result.TimeZoneId
            });
        });

        // ---- Power / lifecycle (PowerService) ----
        // Restart the Polaris process, reboot the whole device, and (on
        // Windows) toggle boot auto-start. All gated by AuthMiddleware like
        // every /api/* route; the actual restart/reboot happens ~700ms after
        // the response flushes so the browser sees the ack first.
        group.MapGet("/power", (PowerService power) => Results.Ok(power.GetInfo()));

        // OCL: SBC GPU (OpenCL) capability + which compute backend is active.
        // available/enabled/loaderPresent come from the cheap runtime probe;
        // backend/hardware reflect the resolved IGpuCompute (CPU vs OpenCL).
        group.MapGet("/gpu", (NINA.Image.Gpu.IGpuCompute gpu) => {
            // Force the lazy OpenCL init so first bring-up sees a real result:
            // device name on success, or the failure reason (incl. the OpenCL
            // build log) on failure.
            bool initialized = false;
            string? device = null, initError = null;
            bool? unifiedMemory = null;
            string[]? offloadedOps = null;
            if (gpu is NINA.Polaris.Services.OpenCl.OpenClGpuCompute ocl) {
                initialized = ocl.EnsureInitialized();
                device = ocl.Device;
                initError = ocl.InitError;
                unifiedMemory = ocl.HostUnifiedMemory;
                // Some kernels run on the CPU instead when the per-op probe at
                // init measured the GPU as slower (true on a discrete GPU, and
                // also on unified-memory stacks like Adreno that copy buffers);
                // expose which ops actually offload.
                offloadedOps = ocl.OffloadedOps.Select(o => o.ToString()).ToArray();
            }
            bool userEnabled = gpu is NINA.Polaris.Services.OpenCl.OpenClGpuCompute o2 ? o2.Enabled : false;
            return Results.Ok(new {
                available = NINA.Polaris.Services.OpenCl.OpenClRuntime.IsAvailable,
                enabled = NINA.Polaris.Services.OpenCl.OpenClRuntime.Enabled,
                loaderPresent = NINA.Polaris.Services.OpenCl.OpenClRuntime.LoaderPresent,
                userEnabled,
                backend = gpu.BackendName,
                hardware = gpu.IsHardware,
                initialized,
                device,
                initError,
                unifiedMemory,
                offloadedOps,
                diagnostics = NINA.Polaris.Services.OpenCl.OpenClRuntime.Diagnostics
            });
        });

        // OCL: enable/disable GPU (OpenCL) use at runtime + persist the choice.
        // Takes effect immediately (the backend gates each call on it); on boot
        // it's restored from UserProfile.UseGpuOpenCl.
        group.MapPost("/gpu", (NINA.Image.Gpu.IGpuCompute gpu, ProfileService profiles, GpuToggleRequest req) => {
            profiles.Active.UseGpuOpenCl = req.Enabled;
            profiles.Save();
            if (gpu is NINA.Polaris.Services.OpenCl.OpenClGpuCompute ocl) ocl.Enabled = req.Enabled;
            return Results.Ok(new { ok = true, enabled = req.Enabled, hardware = gpu.IsHardware });
        });

        // OCL: in-process GPU-vs-CPU kernel validation. Runs every kernel on
        // this machine's GPU and diffs against the CPU reference, so a board
        // with only the installed .deb (no test project) can still confirm its
        // GPU produces correct output. Returns per-kernel maxDiff + pass/fail.
        group.MapGet("/gpu/selftest", (NINA.Image.Gpu.IGpuCompute gpu) => {
            var results = NINA.Polaris.Services.OpenCl.GpuSelfTest.Run(gpu);
            return Results.Ok(new {
                backend = gpu.BackendName,
                hardware = gpu.IsHardware,
                allOk = results.All(r => r.Ok),
                kernels = results
            });
        });

        group.MapPost("/restart-app", (PowerService power) => {
            var r = power.ScheduleRestart();
            return r.Ok
                ? Results.Ok(new { ok = true, message = r.Message })
                : Results.Json(new { ok = false, error = r.Message }, statusCode: r.StatusCode);
        });

        group.MapPost("/stop-app", (PowerService power) => {
            var r = power.ScheduleStop();
            return r.Ok
                ? Results.Ok(new { ok = true, message = r.Message })
                : Results.Json(new { ok = false, error = r.Message }, statusCode: r.StatusCode);
        });

        // DEVICE POWER, not the Polaris process: this reboots the whole
        // machine (systemctl reboot / shutdown /r). To restart or stop Polaris
        // itself use /restart-app or /stop-app above. Refused with 403 on a
        // development build; see PowerService's host power guard.
        group.MapPost("/reboot", (PowerService power) => {
            var r = power.ScheduleReboot();
            return r.Ok
                ? Results.Ok(new { ok = true, message = r.Message })
                : Results.Json(new { ok = false, error = r.Message }, statusCode: r.StatusCode);
        });

        // DEVICE POWER, not the Polaris process: this powers the whole
        // machine off (systemctl poweroff / shutdown /s). Two coding sessions
        // called it to "stop the dev server" and switched off the developer's
        // PC, which is why a development build now refuses it with 403. To
        // stop Polaris itself use /stop-app above.
        group.MapPost("/shutdown", (PowerService power) => {
            var r = power.ScheduleShutdown();
            return r.Ok
                ? Results.Ok(new { ok = true, message = r.Message })
                : Results.Json(new { ok = false, error = r.Message }, statusCode: r.StatusCode);
        });

        // Scheduled rig teardown ("sleep timer"): stop capture + guiding, park,
        // warm + cooler off, optionally power off the host — at a set time.
        group.MapGet("/scheduled-shutdown", (ScheduledShutdownService svc) => Results.Ok(new {
            utc = svc.ScheduledUtc?.ToString("o"),
            shutdownHost = svc.ShutdownHost,
            running = svc.Running
        }));

        group.MapPost("/scheduled-shutdown", (ScheduledShutdownRequest req, ScheduledShutdownService svc) => {
            if (req == null || string.IsNullOrWhiteSpace(req.Utc)
                    || !DateTime.TryParse(req.Utc, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal
                        | System.Globalization.DateTimeStyles.AdjustToUniversal, out var when)) {
                return Results.BadRequest(new { error = "utc is required (ISO-8601)" });
            }
            if (!svc.Arm(when, req.ShutdownHost))
                return Results.BadRequest(new { error = "The scheduled time must be in the future." });
            return Results.Ok(new { utc = svc.ScheduledUtc?.ToString("o"), shutdownHost = svc.ShutdownHost });
        });

        group.MapDelete("/scheduled-shutdown", (ScheduledShutdownService svc) => {
            svc.Cancel();
            return Results.Ok(new { cancelled = true });
        });

        group.MapPost("/autostart", (AutoStartRequest req, PowerService power) => {
            var r = power.SetAutoStart(req?.Enable ?? false);
            return r.Ok
                ? Results.Ok(new { ok = true, message = r.Message, enabled = power.GetInfo().AutoStartEnabled })
                : Results.Json(new { ok = false, error = r.Message }, statusCode: r.StatusCode);
        });

        // Legacy settings (redirect to profile)
        group.MapGet("/settings", (ProfileService profiles) => {
            var p = profiles.Active;
            return Results.Ok(new {
                observatoryLatitude = p.Latitude,
                observatoryLongitude = p.Longitude,
                observatoryAltitude = p.Altitude,
                sensorWidthMm = p.SensorWidthMm,
                sensorHeightMm = p.SensorHeightMm,
                focalLengthMm = p.FocalLengthMm,
                imageFormat = p.ImageFormat,
                plateSolver = "ASTAP",
                indiHost = p.IndiHost,
                indiPort = p.IndiPort,
                // DBGLOG-9: surface the toggle so the Settings UI hydrates correctly.
                logToDisk = p.LogToDisk,
                // Remote-terminal opt-in (persisted runtime override of the
                // appsettings Terminal:Enabled gate).
                terminalEnabled = p.TerminalEnabled
            });
        });

        // Enable / disable the in-browser SSH remote terminal at runtime.
        // Persisted on the profile so it survives restarts. The Settings UI
        // gates this behind a risk-acknowledgement modal; full shell access
        // to the host is a serious capability, so the default stays OFF.
        group.MapPost("/terminal/enabled", (TerminalEnableRequest req, ProfileService profiles) => {
            profiles.UpdateSettings(p => p.TerminalEnabled = req.Enabled);
            return Results.Ok(new { enabled = req.Enabled });
        });

        // Friendly device name shown when this Pi is discovered on the
        // network. Lets the owner of a cloned SD-card image label each Pi
        // ("Telescope on the balcony"). Re-announces mDNS so the new name
        // shows up without a restart.
        group.MapGet("/device-name", (ProfileService profiles, MdnsService mdns) =>
            Results.Ok(new {
                friendlyName = profiles.Active.DeviceFriendlyName,
                mdnsName = mdns.InstanceName
            }));

        group.MapPost("/device-name", (DeviceNameRequest req, ProfileService profiles, MdnsService mdns) => {
            profiles.Active.DeviceFriendlyName = (req.Name ?? "").Trim();
            profiles.Save();
            mdns.Republish();
            return Results.Ok(new {
                friendlyName = profiles.Active.DeviceFriendlyName,
                mdnsName = mdns.InstanceName
            });
        });
    }

    record SaveAsRequest(string Name);
    record ClockSyncRequest(string ClientUtc, string? ClientTimeZone = null);
    record TimeZoneRequest(string? TimeZone);
    record NtpRequest(bool? Enabled);
    record DeviceNameRequest(string? Name);
    record AutoStartRequest(bool Enable);
    record GpuToggleRequest(bool Enabled);
    record TerminalEnableRequest(bool Enabled);
    record UiLanguageRequest(string? Language);
    record ScheduledShutdownRequest(string Utc, bool ShutdownHost);
    record RelayConfigRequest(bool? Enabled, string? ServerUrl, string? Token);

    /// <summary>Merge the fields a client actually sent onto the stored
    /// profile. Absent means unchanged, which is the whole point: see the
    /// PUT /profile route for why.</summary>
    internal static void ApplyProfilePatch(System.Text.Json.JsonElement body, UserProfile p) {
        if (body.ValueKind != System.Text.Json.JsonValueKind.Object) return;
            // Case-insensitive, because JSON casing is a client convention and
            // the wrong casing silently doing nothing is exactly the failure
            // mode being closed here.
            var sent = new Dictionary<string, System.Text.Json.JsonElement>(
            StringComparer.OrdinalIgnoreCase);
            foreach (var prop in body.EnumerateObject()) sent[prop.Name] = prop.Value;

            bool Present(string name, out System.Text.Json.JsonElement el)
            => sent.TryGetValue(name, out el)
               && el.ValueKind != System.Text.Json.JsonValueKind.Null;

            double Num(string n, double cur)
            => Present(n, out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Number
               ? e.GetDouble() : cur;
            int Int(string n, int cur)
            => Present(n, out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Number
               && e.TryGetInt32(out var v) ? v : cur;
            bool Bool(string n, bool cur)
            => Present(n, out var e)
               && (e.ValueKind == System.Text.Json.JsonValueKind.True
                   || e.ValueKind == System.Text.Json.JsonValueKind.False)
               ? e.GetBoolean() : cur;
            // A string field sent as "" is a real value (clearing an override),
            // so only ABSENT leaves it alone. The two paths below that must not
            // be cleared say so themselves.
            string? Str(string n, string? cur)
            => Present(n, out var e) && e.ValueKind == System.Text.Json.JsonValueKind.String
               ? e.GetString() : cur;


            p.Latitude = Num("latitude", p.Latitude);
            p.Longitude = Num("longitude", p.Longitude);
            p.Altitude = Num("altitude", p.Altitude);
            p.SensorWidthMm = Num("sensorWidthMm", p.SensorWidthMm);
            p.SensorHeightMm = Num("sensorHeightMm", p.SensorHeightMm);
            p.FocalLengthMm = Num("focalLengthMm", p.FocalLengthMm);
            p.SensorPixelsX = Int("sensorPixelsX", p.SensorPixelsX);
            p.SensorPixelsY = Int("sensorPixelsY", p.SensorPixelsY);
            p.DefaultExposure = Num("defaultExposure", p.DefaultExposure);
            p.DefaultGain = Int("defaultGain", p.DefaultGain);
            p.DefaultBinning = Int("defaultBinning", p.DefaultBinning);
            p.IndiHost = Str("indiHost", p.IndiHost);
            p.IndiPort = Int("indiPort", p.IndiPort);
            p.AutoConnectOnStartup = Bool("autoConnectOnStartup", p.AutoConnectOnStartup);
            p.LocationPromptDismissed = Bool("locationPromptDismissed", p.LocationPromptDismissed);
            p.AutoClockSync = Bool("autoClockSync", p.AutoClockSync);
            p.AstapPath = Str("astapPath", p.AstapPath);
            p.SolveToleranceArcsec = Num("solveToleranceArcsec", p.SolveToleranceArcsec);
            p.ImageNamePattern = Str("imageNamePattern", p.ImageNamePattern);
            p.ImageFormat = Str("imageFormat", p.ImageFormat);
            p.ImageFolderLayout = Str("imageFolderLayout", p.ImageFolderLayout);
            p.PreferAdvancedSequencer = Bool("preferAdvancedSequencer", p.PreferAdvancedSequencer);
            p.LogToDisk = Bool("logToDisk", p.LogToDisk);
            p.SirilPath = Str("sirilPath", p.SirilPath);
            p.SirilScriptsDir = Str("sirilScriptsDir", p.SirilScriptsDir);
            p.GraXpertPath = Str("graXpertPath", p.GraXpertPath);
            p.GraXpertBgeSmoothing = Num("graXpertBgeSmoothing", p.GraXpertBgeSmoothing);
            p.GraXpertBgeCorrection = Str("graXpertBgeCorrection", p.GraXpertBgeCorrection);
            p.GraXpertDeconStrength = Num("graXpertDeconStrength", p.GraXpertDeconStrength);
            p.GraXpertDeconPsfSize = Num("graXpertDeconPsfSize", p.GraXpertDeconPsfSize);
            p.GraXpertDenoiseStrength = Num("graXpertDenoiseStrength", p.GraXpertDenoiseStrength);
            p.OnnxModelsPath = Str("onnxModelsPath", p.OnnxModelsPath);
            p.OnnxModelsBucketUrl = Str("onnxModelsBucketUrl", p.OnnxModelsBucketUrl);
            p.OnnxLicenseAcknowledged = Bool("onnxLicenseAcknowledged", p.OnnxLicenseAcknowledged);
            p.OnnxDefaultDenoiseVersion = Str("onnxDefaultDenoiseVersion", p.OnnxDefaultDenoiseVersion);
            p.OnnxPreferCli = Bool("onnxPreferCli", p.OnnxPreferCli);
            // Self-update channel: only "preview" or "stable" (anything else
            // normalises to stable so a bad value can't strand a host).
            if (Present("updateChannel", out _)) {
                p.UpdateChannel = string.Equals(Str("updateChannel", p.UpdateChannel)?.Trim(),
                    "preview", StringComparison.OrdinalIgnoreCase) ? "preview" : "stable";
            }
            // The Studio root is HOST hardware state, set through its own
            // endpoint (/api/files/studio-root). Blank here means "no fresh
            // value", never "reset to the default": a configured NVMe path
            // must survive a settings save that carries a stale empty field.
            var outDir = Str("imageOutputDir", null);
            if (!string.IsNullOrWhiteSpace(outDir)) p.ImageOutputDir = outDir;
            // Same for the UI language, whose source of truth is the browser.
            var lang = Str("uiLanguage", null);
            if (!string.IsNullOrWhiteSpace(lang)) p.UiLanguage = lang;
    }
}
/// <summary>Body of POST /api/system/install-to-disk.</summary>
public record DiskInstallRequest(string Device);
