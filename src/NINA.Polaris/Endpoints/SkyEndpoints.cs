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

using CosineKitty;
using NINA.Polaris.Services;
using NINA.Polaris.Services.Sky;

namespace NINA.Polaris.Endpoints;

public static class SkyEndpoints {
    // The observing site, or null while it isn't set.
    private static CometSite? SiteOf(ProfileService profiles)
        => profiles.Active is { } p && (p.Latitude != 0 || p.Longitude != 0) ? new CometSite(p.Latitude, p.Longitude, p.Altitude) : null;

    private static double Separation(double ra1, double dec1, double ra2, double dec2) {
        const double d = Math.PI / 180;
        double a = Math.Sin((dec2 - dec1) * d / 2), b = Math.Sin((ra2 - ra1) * d / 2);
        return 2 * Math.Asin(Math.Min(1, Math.Sqrt(a * a + Math.Cos(dec1 * d) * Math.Cos(dec2 * d) * b * b))) / d;
    }

    public static void MapSkyEndpoints(this WebApplication app) {
        var group = app.MapGroup("/api/sky");

        group.MapPost("/slew-and-center", async (SlewAndCenterRequest request,
            SlewCenterService slewCenter, MountSafetyGuardService guard,
            EquipmentManager equip, ProfileService profiles) => {
            // Safety gate #4: after a mount-safety trip, require a re-home first.
            if (!request.Force && guard.RequireHomeAfterTrip) {
                return Results.Json(new {
                    needsConfirm = true,
                    kind = "safety-stop",
                    reason = "The mount safety guard has tripped. Find Home to re-establish a "
                        + "clean pointing model before slewing, or confirm to override.",
                }, statusCode: 409);
            }

            // Safety gate #2: flag a large / near-meridian slew, or a target below
            // the altitude floor, for confirmation before the mount moves. Compute
            // server-side (has the site + LST). Skip when the caller already
            // confirmed (Force).
            if (!request.Force) {
                var scope = equip.Telescope;
                double mra = double.NaN, mdec = double.NaN;
                if (scope is { IsConnected: true }) { mra = scope.RightAscension; mdec = scope.Declination; }
                // Per-rig thresholds (null ⇒ built-in defaults). The floor still
                // flows through the guard so the global SafetyStopEnabled master
                // switch can zero it out.
                var rig = profiles.ActiveEquipmentProfile;
                double largeMoveDeg = rig?.SlewConfirmDeg ?? MountSlewSafety.LargeMoveDeg;
                var v = MountSlewSafety.Evaluate(
                    mra, mdec, request.Ra, request.Dec,
                    profiles.Active.Latitude, profiles.Active.Longitude, DateTime.UtcNow,
                    guard.AltitudeFloorDeg, largeMoveDeg);
                if (v.Warn) {
                    return Results.Json(new {
                        needsConfirm = true,
                        kind = "slew-warning",
                        reason = v.Reason,
                        moveDeg = double.IsNaN(v.MoveDeg) ? (double?)null : v.MoveDeg,
                        targetAltDeg = v.TargetAltDeg,
                        haMinutes = v.HaMinutes,
                    }, statusCode: 409);
                }
            }

            // Mount time/location sync guard: push the correct UTC + location to
            // the mount before the GoTo, so a stale mount clock/site can't
            // resolve the target to the wrong Alt/Az and swing the OTA into the
            // tripod. If the mount can't accept the push, ask for confirmation
            // rather than slewing blind. Skipped on Force (the confirm's override)
            // and when the rig has opted out.
            if (!request.Force && equip.Telescope is { IsConnected: true } syncMount
                    && profiles.ActiveEquipmentProfile?.AutoSyncMountBeforeSlew != false) {
                var sync = await MountTimeSync.SyncAsync(syncMount, profiles.Active);
                if (!sync.Ok) {
                    return Results.Json(new {
                        needsConfirm = true,
                        kind = "mount-sync",
                        reason = sync.Reason,
                    }, statusCode: 409);
                }
            }

            // A requested sky angle only means something with a rotator on
            // the rig; without one it is dropped rather than failing the slew.
            double? wantRot = request.Rotation is double r && equip.Rotator is { IsConnected: true }
                ? ((r % 360) + 360) % 360 : null;
            var job = slewCenter.StartJob(request.Ra, request.Dec, request.ToleranceArcsec,
                request.CenterOnly, request.Force, wantRot, request.RotationToleranceDeg ?? 0.5);
            return Results.Accepted(value: new {
                jobId = job.Id,
                target = new { request.Ra, request.Dec },
                toleranceArcsec = request.ToleranceArcsec,
                state = job.State.ToString().ToLowerInvariant()
            });
        });

        group.MapGet("/slew-and-center/{jobId}/status", (string jobId,
            SlewCenterService slewCenter) => {
            var job = slewCenter.GetJob(jobId);
            if (job == null)
                return Results.NotFound(new { error = "Job not found" });

            return Results.Ok(new {
                jobId = job.Id,
                state = job.State.ToString().ToLowerInvariant(),
                iteration = job.Iteration,
                targetRa = job.TargetRa,
                targetDec = job.TargetDec,
                actualRa = job.ActualRa,
                actualDec = job.ActualDec,
                errorArcsec = job.ErrorArcsec,
                rotation = job.Rotation,
                targetRotation = job.TargetRotation,
                rotationError = job.RotationErrorDeg,
                rotatorMoves = job.RotatorMoves,
                // Set only when no rotator was connected: the framing angle
                // was measured rather than driven, so these say how far the
                // operator turns a manual rotator, and which way.
                manualRotationTurnDeg = job.ManualRotationTurnDeg,
                manualRotationDirection = job.ManualRotationDirection,
                manualRotationMirrored = job.ManualRotationMirrored,
                scale = job.Scale,
                error = job.Error
            });
        });

        group.MapPost("/slew-and-center/{jobId}/cancel", async (string jobId,
            SlewCenterService slewCenter) => {
            await slewCenter.CancelJobAsync(jobId);
            return Results.Ok(new { jobId, state = "cancelled" });
        });

        // ---- Center on a solar-system object (solve-near-and-offset) ----
        // Plate solving can't lock onto the Sun/Moon/planets (washed-out disk
        // or no background stars), so this orchestrates: ephemeris → solve a
        // nearby star field → precise relative GoTo onto the object. Job-shaped
        // like slew-and-center; the client polls /status.

        group.MapGet("/center-body/list", () =>
            Results.Ok(new { bodies = SolarSystemCenterService.SupportedBodies }));

        group.MapPost("/center-body", (CenterBodyRequest request,
            SolarSystemCenterService svc) => {
            if (!SolarSystemCenterService.TryParseBody(request.Body, out _))
                return Results.BadRequest(new { error = $"Unsupported body '{request.Body}'" });
            var job = svc.StartJob(request.Body,
                request.OffsetDeg ?? 4.0, request.ToleranceArcsec ?? 30.0);
            return Results.Accepted(value: new {
                jobId = job.Id,
                body = job.Body,
                state = job.State.ToString().ToLowerInvariant()
            });
        });

        group.MapGet("/center-body/{jobId}/status", (string jobId,
            SolarSystemCenterService svc) => {
            var job = svc.GetJob(jobId);
            if (job == null) return Results.NotFound(new { error = "Job not found" });
            return Results.Ok(new {
                jobId = job.Id,
                body = job.Body,
                state = job.State.ToString().ToLowerInvariant(),
                targetRa = job.TargetRa,
                targetDec = job.TargetDec,
                offsetRa = job.OffsetRa,
                offsetDec = job.OffsetDec,
                solveErrorArcsec = job.SolveErrorArcsec,
                trackingMode = job.TrackingMode,
                error = job.Error
            });
        });

        group.MapPost("/center-body/{jobId}/cancel", async (string jobId,
            SolarSystemCenterService svc) => {
            await svc.CancelJobAsync(jobId);
            return Results.Ok(new { jobId, state = "cancelled" });
        });

        group.MapGet("/catalog/search", async (string query, SkyCatalogService catalog,
                NINA.Polaris.Services.Sky.SesameResolver sesame, CometEphemerisService comets,
                ProfileService profiles, CancellationToken ct) => {
            var results = catalog.Search(query);
            // Comets by designation or name, where they are now.
            var now = DateTime.UtcNow;
            var site = SiteOf(profiles);
            var moving = comets.Find(query).Select(c => {
                var p = comets.Compute(c, now, site);
                return new CatalogObject { Name = c.Name, Ra = p.RaHours, Dec = p.DecDeg,
                    Magnitude = Math.Round(p.EstimatedMagnitude, 1), Type = "Comet" };
            }).ToList();
            if (moving.Count > 0) results = [.. moving, .. results];
            // Nothing in the bundled catalogue: ask Sesame (SIMBAD, NED,
            // VizieR) when the host is online. Most of the PGC lives only
            // there; without internet this times out and changes nothing.
            if (results.Count == 0) {
                var name = NINA.Polaris.Services.Sky.DesignationQuery.Canonical(query);
                var hit = await sesame.ResolveAsync(name, ct);
                if (hit != null) {
                    results = [new CatalogObject {
                        Name = hit.Name,
                        Ra = hit.RaHours,
                        Dec = hit.DecDeg,
                        Magnitude = hit.Magnitude ?? 99.0,
                        Type = hit.Type,
                        CommonName = hit.CommonName,
                        Aliases = hit.Aliases.ToArray()
                    }];
                }
            }
            return Results.Ok(new {
                query,
                results = results.Select(o => new {
                    name = o.Name,
                    ra = o.Ra,
                    dec = o.Dec,
                    raFormatted = o.RaFormatted,
                    decFormatted = o.DecFormatted,
                    magnitude = o.Magnitude,
                    type = o.Type,
                    commonName = o.CommonName,
                    targetName = o.TargetName,
                    sizeArcmin = o.SizeArcmin,
                    aliases = o.Aliases
                })
            });
        });

        group.MapGet("/catalog/{name}", (string name, SkyCatalogService catalog) => {
            var obj = catalog.GetByName(name);
            if (obj == null)
                return Results.NotFound(new { error = "Object not found" });

            return Results.Ok(new {
                name = obj.Name,
                ra = obj.Ra,
                dec = obj.Dec,
                raFormatted = obj.RaFormatted,
                decFormatted = obj.DecFormatted,
                magnitude = obj.Magnitude,
                type = obj.Type,
                commonName = obj.CommonName,
                aliases = obj.Aliases
            });
        });

        group.MapGet("/fov", (IConfiguration config) => {
            var sw = config.GetValue("Optics:SensorWidthMm", 23.5);
            var sh = config.GetValue("Optics:SensorHeightMm", 15.7);
            var fl = config.GetValue("Optics:FocalLengthMm", 478.0);

            double fovW = 0, fovH = 0, scale = 0;
            if (fl > 0) {
                fovW = 2 * Math.Atan(sw / (2 * fl)) * (180.0 / Math.PI);
                fovH = 2 * Math.Atan(sh / (2 * fl)) * (180.0 / Math.PI);
                scale = (sw / 1000.0) / (fl / 1000.0) * 206.265;
            }

            return Results.Ok(new {
                sensorWidthMm = sw,
                sensorHeightMm = sh,
                focalLengthMm = fl,
                fovWidthDeg = Math.Round(fovW, 4),
                fovHeightDeg = Math.Round(fovH, 4),
                scaleArcsecPerPixel = Math.Round(scale, 3)
            });
        });

        group.MapGet("/solver/status", (PlateSolveService solver) => {
            return Results.Ok(new {
                available = solver.IsAvailable,
                primaryId = solver.PrimarySolver.Id,
                primaryName = solver.PrimarySolver.DisplayName,
                primaryAvailable = solver.PrimarySolver.IsAvailable,
                blindId = solver.BlindSolver?.Id,
                blindName = solver.BlindSolver?.DisplayName,
                blindAvailable = solver.BlindSolver?.IsAvailable ?? false,
                path = solver.SolverPath
            });
        });

        group.MapGet("/solver/list", (PlateSolveService solver) => {
            return Results.Ok(solver.AllSolvers.Select(s => new {
                id = s.Id,
                name = s.DisplayName,
                available = s.IsAvailable,
                blind = s.SupportsBlindSolve
            }));
        });

        // ---- Favourites ----
        // Starred from the SKY card or imported from a CSV target list; the
        // planner offers them, Tonight's Best lists them under their own chip.
        group.MapGet("/favourites", (ProfileService profiles) =>
            Results.Ok(profiles.Active.Favourites
                .OrderByDescending(f => f.AddedUtc)
                .Select(FavouriteDto)));

        group.MapPost("/favourites", (FavouriteRequest req, ProfileService profiles) => {
            if (string.IsNullOrWhiteSpace(req.Name)) return Results.BadRequest(new { error = "A name is required." });
            if (req.RaHours is < 0 or >= 24 || req.DecDeg is < -90 or > 90)
                return Results.BadRequest(new { error = "Coordinates out of range." });
            var existing = FindFavourite(profiles.Active.Favourites, req.Name, req.RaHours, req.DecDeg);
            if (existing != null) return Results.Ok(new { added = false, favourite = FavouriteDto(existing) });
            var fav = new FavouriteTarget {
                Name = req.Name.Trim(), CommonName = req.CommonName, Type = req.Type,
                RaHours = req.RaHours, DecDeg = req.DecDeg, Source = req.Source ?? "sky"
            };
            profiles.Active.Favourites.Add(fav);
            profiles.Save();
            return Results.Ok(new { added = true, favourite = FavouriteDto(fav) });
        });

        group.MapDelete("/favourites/{id}", (string id, ProfileService profiles) => {
            var n = profiles.Active.Favourites.RemoveAll(f => f.Id == id);
            if (n == 0) return Results.NotFound();
            profiles.Save();
            return Results.Ok(new { removed = n });
        });

        // A target list exported as CSV (Telescopius and the like). Duplicates
        // of what is already starred are skipped, not doubled.
        group.MapPost("/favourites/import", (FavouriteImportRequest req, ProfileService profiles) => {
            var parsed = NINA.Polaris.Services.Sky.TargetListCsv.Parse(req.Csv ?? "");
            int added = 0, duplicates = 0;
            foreach (var t in parsed.Targets) {
                if (FindFavourite(profiles.Active.Favourites, t.Name, t.RaHours, t.DecDeg) != null) { duplicates++; continue; }
                profiles.Active.Favourites.Add(new FavouriteTarget {
                    Name = t.Name, CommonName = t.CommonName, Type = t.Type,
                    RaHours = t.RaHours, DecDeg = t.DecDeg, Source = "csv"
                });
                added++;
            }
            if (added > 0) profiles.Save();
            return Results.Ok(new {
                added, duplicates, skipped = parsed.Skipped, errors = parsed.Errors,
                favourites = profiles.Active.Favourites.OrderByDescending(f => f.AddedUtc).Select(FavouriteDto)
            });
        });

        // ---- Catalog filters (Sky Atlas) ----

        group.MapGet("/catalog/types", (SkyCatalogService catalog) => {
            return Results.Ok(catalog.GetObjectTypes());
        });

        // CAT-4: list of distinct catalog sources present in the DB
        // (NGC / IC / M / C / Arp / Sh2 / HCG / AGC). Feeds the Atlas
        // panel's catalog dropdown. Empty list when running on the
        // legacy hardcoded fallback (no DsoCatalog).
        group.MapGet("/catalog/catalogs", (SkyCatalogService catalog) => {
            return Results.Ok(catalog.GetCatalogs());
        });

        group.MapGet("/catalog/filter", (string? query, string? type,
            string? catalogId, string? constellation,
            double? minMag, double? maxMag, double? minDec, double? maxDec,
            int? limit, SkyCatalogService catalog) => {
            var results = catalog.Filter(new CatalogFilter {
                Query = query, Type = type,
                // CAT-4: new optional filters. Old clients omit these
                // and behaviour matches the pre-CAT-4 endpoint.
                Catalog = catalogId, Constellation = constellation,
                MinMagnitude = minMag, MaxMagnitude = maxMag,
                MinDec = minDec, MaxDec = maxDec
            }, Math.Clamp(limit ?? 50, 1, 500));

            return Results.Ok(new {
                count = results.Count,
                results = results.Select(o => new {
                    name = o.Name, ra = o.Ra, dec = o.Dec,
                    raFormatted = o.RaFormatted, decFormatted = o.DecFormatted,
                    magnitude = o.Magnitude, type = o.Type,
                    commonName = o.CommonName, aliases = o.Aliases,
                    // CAT-4: new optional fields. Old UIs ignore them.
                    catalog = o.Catalog, catalogId = o.CatalogId,
                    constellation = o.Constellation, sizeArcmin = o.SizeArcmin
                })
            });
        });

        // CAT-4: cone search. Returns DSO catalog entries within
        // `radius` degrees of (`ra` hours, `dec` deg), optionally
        // mag-limited. Used for "what's in my FOV" overlays + future
        // Mosaic auto-suggest. Returns 503 when the expanded DB
        // isn't available (legacy fallback can't answer this).
        group.MapGet("/catalog/near", async (double ra, double dec, double radius,
            double? maxMag, int? limit,
            NINA.Polaris.Services.Sky.DsoCatalog dso) => {
            if (!dso.IsAvailable) {
                return Results.Json(new {
                    error = "Expanded DSO catalog not available. " +
                            "Run `python scripts/build-dso-catalog.py` to populate it."
                }, statusCode: 503);
            }
            // PERF #365: await the query instead of blocking the Kestrel
            // request thread with .GetAwaiter().GetResult() (which starved
            // the thread pool on large cone searches).
            var hits = await dso.QueryRegionAsync(ra, dec,
                Math.Max(0.01, radius), maxMag,
                Math.Clamp(limit ?? 200, 1, 1000));
            return Results.Ok(new {
                count = hits.Count,
                results = hits.Select(o => new {
                    name = o.Name, ra = o.RaHours, dec = o.DecDeg,
                    magnitude = o.Magnitude, type = o.Type,
                    commonName = o.CommonName,
                    catalog = o.Catalog, catalogId = o.CatalogId,
                    constellation = o.Constellation,
                    sizeArcmin = o.SizeArcmin, aliases = o.Aliases
                })
            });
        });

        // GET /api/sky/identify?ra={raHours}&dec={decDeg}&fov={radiusDeg}
        // ASIAIR-style "what am I looking at": given the mount's (ideally
        // plate-solved) pointing, return the most relevant catalog object in
        // the field. The frontend calls this after Slew & Center and from the
        // Identify button next to the PREVIEW / LIVE target field. `fov` is the
        // field half-size in degrees (optional; defaults to 1°).
        group.MapGet("/identify", (double ra, double dec, double? fov,
            SkyCatalogService catalog) => {
            var hit = catalog.Identify(ra, dec, fov ?? 1.0);
            if (hit == null) return Results.Ok(new { found = false });
            var o = hit.Object;
            return Results.Ok(new {
                found = true,
                name = o.Name,
                commonName = o.CommonName,
                // A short name to put in the target field.
                displayName = o.TargetName,
                type = o.Type,
                magnitude = o.Magnitude >= 99 ? (double?)null : o.Magnitude,
                ra = o.Ra,
                dec = o.Dec,
                sizeArcmin = o.SizeArcmin,
                constellation = o.Constellation,
                separationArcmin = Math.Round(hit.SeparationArcmin, 1),
                withinExtent = hit.WithinExtent
            });
        });

        // ---- Satellite TLEs (ISS, Tiangong, the brightest artificial satellites) ----

        group.MapGet("/satellites/status", (SatelliteTleService sats) => Results.Ok(new {
            count = sats.Count,
            source = sats.Source,                   // "bundled" or "celestrak"
            fetchedAtUtc = sats.FetchedAtUtc,       // null while on the bundled set
            latestEpochUtc = sats.LatestEpochUtc,
            // Age of the orbits themselves, which is what decides accuracy:
            // the bundled set is dated by its TLE epochs, a download by its epochs too.
            ageDays = sats.LatestEpochUtc is { } e
                ? Math.Max(0, (DateTime.UtcNow - e).TotalDays) : (double?)null
        }));

        group.MapPost("/satellites/refresh", async (SatelliteTleUpdater updater,
                                                    SatelliteTleService sats,
                                                    CancellationToken ct) => {
            try {
                var n = await updater.RefreshAsync(ct);
                return Results.Ok(new {
                    ok = true, count = n, source = sats.Source, fetchedAtUtc = sats.FetchedAtUtc,
                    latestEpochUtc = sats.LatestEpochUtc
                });
            } catch (Exception ex) {
                return Results.Ok(new {
                    ok = false, error = ex.Message, count = sats.Count,
                    source = sats.Source, fetchedAtUtc = sats.FetchedAtUtc
                });
            }
        });

        // The ISS over the site: the passes one can see, and the transits in
        // front of the Moon and the Sun at the site or within travelKm of it.
        group.MapGet("/satellites/iss/passes", (double? days, double? travelKm, SatelliteTleService sats,
                                                ProfileService profiles, EquipmentManager equip,
                                                CancellationToken ct) => {
            var p = profiles.Active;
            if (Math.Abs(p.Latitude) <= 0.01 && Math.Abs(p.Longitude) <= 0.01)
                return Results.Ok(new { hasLocation = false });
            if (sats.Find(SatelliteTleService.IssNorad) is not { } iss)
                return Results.Ok(new { hasLocation = true, error = "The ISS orbit isn't available. Update the satellites." });
            var span = Math.Clamp(days ?? 10, 1, 14);
            var reach = Math.Clamp(travelKm ?? 50, 0, 200);
            List<NINA.Polaris.Services.Sky.SatellitePass> passes;
            List<NINA.Polaris.Services.Sky.SatelliteTransit> transits;
            try {
                (passes, transits) = new NINA.Polaris.Services.Sky.SatellitePassFinder(
                    new NINA.Polaris.Services.Sky.Sgp4(iss.Tle.Line1, iss.Tle.Line2),
                    p.Latitude, p.Longitude, p.Altitude, iss.StdMag ?? -0.5).Find(DateTime.UtcNow, span, reach, ct);
            } catch (InvalidOperationException) {
                return Results.Ok(new { hasLocation = true, error = "The ISS orbit is too old. Update the satellites." });
            }
            // A Moon this thin can't be seen, and the Sun is within some 20 degrees of it.
            transits.RemoveAll(t => t.Body == "Moon" && t.MoonIllumination < 0.03);
            // What the rig needs to turn an angle into pixels and seconds.
            var rig = profiles.ActiveEquipmentProfile;
            var cam = equip.Camera;
            double pixel = cam is { IsConnected: true, PixelSizeX: > 0 } ? cam.PixelSizeX : rig?.CameraPixelSizeUm ?? 0;
            return Results.Ok(new {
                hasLocation = true, days = span, travelKm = reach, passes, transits,
                rig = rig is { FocalLengthMm: > 0 } ? new {
                    focalLengthMm = rig.FocalLengthMm, pixelSizeUm = pixel,
                    sensorWidthMm = rig.SensorWidthMm, sensorHeightMm = rig.SensorHeightMm
                } : null
            });
        });

        // ---- Record one of them: point, wait, record ----

        // What would happen, before anything is scheduled.
        group.MapPost("/satellites/iss/capture/plan", (IssCaptureBody body, IssCaptureService iss, IssCaptureRig rig,
                                                       ProfileService profiles, EquipmentManager equip, SatelliteTleService sats) => {
            var req = body.ToRequest();
            if (rig.Plan(req) is not { } plan)
                return Results.BadRequest(new { error = "The ISS doesn't pass there at that time any more. Load the list again." });
            var canMove = IssCaptureService.CanMove(req, plan);
            string? problem = null;
            try { iss.Prepare(req with { SolarFilter = true, MoveMount = req.MoveMount && canMove }); }
            catch (IssCaptureException ex) { problem = ex.Message; }

            var cautions = new List<string>();
            var p = profiles.Active;
            if (HorizonProfile.IsBlocked(p.HorizonPoints ?? new(), plan.AltDeg, plan.AzDeg)) cautions.Add("horizon");
            if (sats.Find(SatelliteTleService.IssNorad) is { } tle && DateTime.UtcNow - tle.Tle.EpochUtc > TimeSpan.FromDays(3))
                cautions.Add("orbit");
            if (req.MoveMount && canMove && !req.IsTransit && equip.Telescope is { IsConnected: true } mount) {
                var (ra, dec) = rig.Target(plan);
                var v = MountSlewSafety.Evaluate(mount.RightAscension, mount.Declination, ra, dec, p.Latitude, p.Longitude,
                    plan.HoldUtc, 0, profiles.ActiveEquipmentProfile?.SlewConfirmDeg ?? MountSlewSafety.LargeMoveDeg);
                if (Math.Abs(v.HaMinutes) <= MountSlewSafety.NearMeridianMinutes) cautions.Add("meridian");
            }
            var cam = equip.Camera is { IsConnected: true } c ? c : null;
            var rigProfile = profiles.ActiveEquipmentProfile;
            double pixel = cam is { PixelSizeX: > 0 } ? cam.PixelSizeX : rigProfile?.CameraPixelSizeUm ?? 0;
            return Results.Ok(new {
                plan.AimUtc, plan.AltDeg, plan.AzDeg, plan.InFrameSec, plan.StartUtc, plan.StopUtc, plan.PointUtc,
                canMove, problem, cautions,
                // Arcseconds a pixel; the client turns it into an exposure.
                pixelScale = pixel > 0 && rigProfile is { FocalLengthMm: > 0 } r ? 206.265 * pixel / r.FocalLengthMm : (double?)null,
                minExposureSec = cam?.MinExposureSeconds, gain = cam?.Gain
            });
        });

        group.MapPost("/satellites/iss/capture", async (IssCaptureBody body, IssCaptureService iss,
                                                        ProfileService profiles, EquipmentManager equip) => {
            var req = body.ToRequest();
            try {
                iss.Prepare(req);
                // The same question a GoTo asks, while the operator is there.
                if (req.MoveMount && !req.Force && equip.Telescope is { IsConnected: true } mount
                        && profiles.ActiveEquipmentProfile?.AutoSyncMountBeforeSlew != false) {
                    var sync = await MountTimeSync.SyncAsync(mount, profiles.Active);
                    if (!sync.Ok) return Results.Json(new { needsConfirm = true, kind = "mount-sync", reason = sync.Reason },
                        statusCode: StatusCodes.Status409Conflict);
                }
                iss.Schedule(req);
                return Results.Ok(iss.Status());
            } catch (IssCaptureException ex) {
                return Results.BadRequest(new { error = ex.Message, detail = ex.Detail });
            }
        });

        group.MapGet("/satellites/iss/capture", (IssCaptureService iss) =>
            Results.Ok(iss.Status() ?? new { state = "idle", active = false }));

        group.MapPost("/satellites/iss/capture/cancel", async (IssCaptureService iss) => {
            await iss.CancelAsync();
            return Results.Ok(iss.Status() ?? new { state = "idle", active = false });
        });

        // For a client that has internet when the host does not: fetch these,
        // concatenate the bodies and POST them to /satellites/import.
        group.MapGet("/satellites/source", () => Results.Ok(new {
            urls = new[] { SatelliteTleUpdater.VisualUrl, SatelliteTleUpdater.StationsUrl }
        }));

        group.MapPost("/satellites/import", async (HttpRequest req, SatelliteTleUpdater updater,
                                                   SatelliteTleService sats, ILoggerFactory loggerFactory) => {
            var log = loggerFactory.CreateLogger("SatelliteImport");
            string body;
            using (var reader = new StreamReader(req.Body)) {
                var buffer = new char[2 * 1024 * 1024];   // both groups together are ~30 KB
                var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
                body = new string(buffer, 0, read);
            }
            if (string.IsNullOrWhiteSpace(body))
                return Results.BadRequest(new { error = "Empty body" });
            try {
                var n = updater.Import(body);
                log.LogInformation("Imported {Count} satellite TLEs from a client", n);
                return Results.Ok(new {
                    ok = true, count = n, source = sats.Source, fetchedAtUtc = sats.FetchedAtUtc,
                    latestEpochUtc = sats.LatestEpochUtc
                });
            } catch (Exception ex) {
                log.LogWarning(ex, "Client satellite import failed");
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ---- Comets ----

        // Where one comet is now, as seen from the site, and how it moves. A
        // position from an hour ago can be 5' off, so the page asks again before
        // it moves the mount.
        group.MapGet("/comets/position", (string name, CometEphemerisService comets, ProfileService profiles) => {
            var c = comets.Find(name, 1).FirstOrDefault();
            if (c == null) return Results.NotFound(new { error = "Comet not found" });
            var now = DateTime.UtcNow;
            var site = SiteOf(profiles);
            var p = comets.Compute(c, now, site);
            var (speed, pa) = comets.Motion(c, now, site);
            return Results.Ok(new {
                name = c.Name, raHours = p.RaHours, decDeg = p.DecDeg,
                magnitude = Math.Round(p.EstimatedMagnitude, 1), distanceAu = Math.Round(p.GeoDistanceAu, 3),
                arcsecPerMinute = Math.Round(speed, 2), directionDeg = Math.Round(pa)
            });
        });

        // Comets to choose from: the ones near where the mount points first, then
        // the ones above the horizon, brightest first.
        group.MapGet("/comets/list", (CometEphemerisService comets, ProfileService profiles, EquipmentManager equip) => {
            var now = DateTime.UtcNow;
            var site = SiteOf(profiles);
            var scope = equip.Telescope;
            bool pointing = scope is { IsConnected: true } && !double.IsNaN(scope.RightAscension) && !double.IsNaN(scope.Declination);
            var all = comets.AllComets.Select(c => {
                var p = comets.Compute(c, now, site);
                double alt = site is { } s ? AltitudeService.RaDecToAltAz(p.RaHours, p.DecDeg, now, s.LatitudeDeg, s.LongitudeDeg).Item1 : 0;
                double? away = pointing ? Separation(p.RaHours * 15, p.DecDeg, scope!.RightAscension * 15, scope.Declination) : null;
                return (Comet: c, Position: p, Alt: alt, Away: away);
            }).Where(x => double.IsFinite(x.Position.EstimatedMagnitude))
              .OrderBy(x => x.Away is < 3 ? x.Away.Value : 1000).ThenBy(x => x.Alt < 0).ThenBy(x => x.Position.EstimatedMagnitude);
            return Results.Ok(all.Select(x => new {
                name = x.Comet.Name, magnitude = Math.Round(x.Position.EstimatedMagnitude, 1),
                arcsecPerMinute = Math.Round(comets.Motion(x.Comet, now, site).ArcsecPerMinute, 1),
                altitudeDeg = Math.Round(x.Alt), awayDeg = x.Away is { } a ? Math.Round(a, 2) : (double?)null
            }));
        });

        // What the ephemeris is working from, so the UI can say how old it is
        // instead of presenting a build-time snapshot as if it were current.
        group.MapGet("/comets/status", (CometEphemerisService comets) => Results.Ok(new {
            count = comets.AllComets.Count,
            source = comets.Source,                 // "bundled" or "jpl"
            fetchedAtUtc = comets.FetchedAtUtc,     // null while on the bundled set
            ageDays = comets.FetchedAtUtc is { } t
                ? Math.Round((DateTime.UtcNow - t).TotalDays, 1)
                : (double?)null
        }));

        // Manual refresh. The worker already does this when the host has
        // internet, but a field host often gets a hotspot for one minute and
        // the operator wants it to happen now rather than at the next tick.
        group.MapPost("/comets/refresh", async (CometElementsUpdater updater,
                                                CometEphemerisService comets,
                                                CancellationToken ct) => {
            try {
                var n = await updater.RefreshAsync(ct);
                return Results.Ok(new {
                    ok = true, count = n,
                    source = comets.Source, fetchedAtUtc = comets.FetchedAtUtc
                });
            } catch (Exception ex) {
                // Offline is the common case, not a server fault: report it as
                // a failed attempt with the reason, and leave the current
                // elements in place.
                return Results.Ok(new {
                    ok = false, error = ex.Message,
                    count = comets.AllComets.Count,
                    source = comets.Source, fetchedAtUtc = comets.FetchedAtUtc
                });
            }
        });

        // The URL the host would fetch. Handing it out keeps BuildQueryUrl the
        // single source of truth: a client that fetches on the host's behalf
        // asks for this rather than reimplementing the query, so the perihelion
        // window and field list can never drift between the two paths.
        group.MapGet("/comets/source", () => Results.Ok(new {
            url = CometElementsUpdater.BuildQueryUrl(DateTime.UtcNow)
        }));

        // Install elements fetched by somebody else, for the case the host
        // cannot reach the internet at all: out in a field the tablet has
        // mobile data and the Polaris box has none. The body is the raw JPL
        // response, parsed here by the very same parser the host path uses, so
        // the client stays a courier and every validation rule lives in one
        // place.
        group.MapPost("/comets/import", async (HttpRequest req,
                                               CometEphemerisService comets,
                                               ILoggerFactory loggerFactory) => {
            var log = loggerFactory.CreateLogger("CometImport");
            string body;
            using (var reader = new StreamReader(req.Body)) {
                // A sane ceiling: the filtered query is ~12 KB and the entire
                // unfiltered comet table is under 2 MB.
                var buffer = new char[4 * 1024 * 1024];
                var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
                body = new string(buffer, 0, read);
            }
            if (string.IsNullOrWhiteSpace(body))
                return Results.BadRequest(new { error = "Empty body" });

            try {
                var parsed = CometElementsUpdater.Parse(body, DateTime.UtcNow, out var skipped);
                if (parsed.Count == 0)
                    return Results.BadRequest(new {
                        error = "No usable comets in the supplied data; keeping the current elements"
                    });
                comets.ReplaceElements(parsed, "jpl", DateTime.UtcNow);
                log.LogInformation("Imported {Kept} comet elements from a client ({Skipped} skipped)",
                    parsed.Count, skipped);
                return Results.Ok(new {
                    ok = true, count = parsed.Count, skipped,
                    source = comets.Source, fetchedAtUtc = comets.FetchedAtUtc
                });
            } catch (Exception ex) {
                log.LogWarning(ex, "Client comet import failed");
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ---- Altitude chart + night window ----

        group.MapGet("/altitude", (double ra, double dec, int? stepMinutes,
            AltitudeService alt, ProfileService profile) => {
            // Default window: current night (sunset to sunrise) at the
            // observer's longitude. If no profile lat/lon yet, fall back to
            // ±6h around now so the chart still draws something useful.
            var window = alt.ComputeNightWindow();
            DateTime from, to;
            if (Math.Abs(profile.Active.Latitude) > 0.01 || Math.Abs(profile.Active.Longitude) > 0.01) {
                from = window.Sunset;
                to = window.Sunrise;
            } else {
                from = DateTime.UtcNow.AddHours(-6);
                to = DateTime.UtcNow.AddHours(6);
            }

            var step = Math.Clamp(stepMinutes ?? 15, 1, 120);
            var track = alt.ComputeTrack(ra, dec, from, to, step);

            // Custom horizon: annotate each sample with the interpolated horizon
            // altitude at its azimuth and whether the target is blocked there.
            var horizon = profile.Active.HorizonPoints ?? new List<HorizonPoint>();
            var samples = track.Select(s => new {
                utc = s.Utc,
                altitudeDeg = s.AltitudeDeg,
                azimuthDeg = s.AzimuthDeg,
                horizonDeg = HorizonProfile.AltitudeAt(horizon, s.AzimuthDeg),
                blocked = HorizonProfile.IsBlocked(horizon, s.AltitudeDeg, s.AzimuthDeg)
            }).ToList();

            return Results.Ok(new {
                target = new { ra, dec },
                fromUtc = from,
                toUtc = to,
                stepMinutes = step,
                hasHorizon = horizon.Count > 0,
                samples,
                twilight = new {
                    sunset = window.Sunset,
                    civilDusk = window.CivilDuskUtc,
                    nauticalDusk = window.NauticalDuskUtc,
                    astronomicalDusk = window.AstronomicalDuskUtc,
                    astronomicalDawn = window.AstronomicalDawnUtc,
                    nauticalDawn = window.NauticalDawnUtc,
                    civilDawn = window.CivilDawnUtc,
                    sunrise = window.Sunrise
                }
            });
        });

        // ---- Milky Way core planner ----
        // The galactic core (around Sagittarius A*) is the summer-Milky-Way
        // target beginners ask for. Same night window + altitude machinery as
        // /altitude, condensed to a "tonight" summary: peak, the dark window,
        // the best contiguous stretch it's usably high AND the sky is dark, and
        // moon interference. The chart itself is drawn from /altitude with these
        // fixed coordinates, so this endpoint only carries the summary.
        group.MapGet("/milky-way", (AltitudeService alt, ProfileService profiles,
                                    int? stepMinutes, double? minAlt) => {
            // Galactic centre ~ RA 17h45m40s / Dec -29°00'28".
            const double CoreRa = 17.7611, CoreDec = -29.0078;
            var p = profiles.Active;
            var window = alt.ComputeNightWindow();
            bool haveLoc = Math.Abs(p.Latitude) > 0.01 || Math.Abs(p.Longitude) > 0.01;
            DateTime from = haveLoc ? window.Sunset : DateTime.UtcNow.AddHours(-6);
            DateTime to = haveLoc ? window.Sunrise : DateTime.UtcNow.AddHours(6);
            int step = Math.Clamp(stepMinutes ?? 10, 1, 60);
            double floor = Math.Clamp(minAlt ?? 10.0, 0, 60);

            var track = alt.ComputeTrack(CoreRa, CoreDec, from, to, step);
            AltSample? peak = null;
            foreach (var s in track)
                if (peak == null || s.AltitudeDeg > peak.AltitudeDeg) peak = s;

            // Dark window = astronomical dusk → dawn (sun below -18°).
            DateTime darkStart = haveLoc ? window.AstronomicalDuskUtc : from;
            DateTime darkEnd = haveLoc ? window.AstronomicalDawnUtc : to;

            // Longest contiguous stretch the core is above `floor` AND the sky is
            // dark — the window worth shooting.
            DateTime? bStart = null, bEnd = null;
            double bMax = double.MinValue, bLen = 0;
            DateTime? curStart = null, curEnd = null;
            double curMax = double.MinValue;
            void Flush() {
                if (curStart != null && curEnd != null) {
                    double len = (curEnd.Value - curStart.Value).TotalHours;
                    if (len > bLen) { bLen = len; bStart = curStart; bEnd = curEnd; bMax = curMax; }
                }
                curStart = null; curEnd = null; curMax = double.MinValue;
            }
            foreach (var s in track) {
                bool ok = s.Utc >= darkStart && s.Utc <= darkEnd && s.AltitudeDeg >= floor;
                if (ok) {
                    curStart ??= s.Utc;
                    curEnd = s.Utc;
                    if (s.AltitudeDeg > curMax) curMax = s.AltitudeDeg;
                } else { Flush(); }
            }
            Flush();

            // Moon interference at the core's best moment.
            var when = peak?.Utc ?? DateTime.UtcNow;
            double moonSep = double.NaN, moonAlt = double.NaN, moonIllum = double.NaN;
            bool moonUp = false;
            try {
                var observer = new Observer(p.Latitude, p.Longitude, p.Altitude);
                var meq = Astronomy.Equator(Body.Moon, new AstroTime(when), observer,
                    EquatorEpoch.OfDate, Aberration.Corrected);
                moonSep = AngularSeparationDeg(CoreRa, CoreDec, meq.ra, meq.dec);
                var (mAlt, _) = AltitudeService.RaDecToAltAz(meq.ra, meq.dec, when, p.Latitude, p.Longitude);
                moonAlt = mAlt; moonUp = mAlt > 0;
                moonIllum = Astronomy.Illumination(Body.Moon, new AstroTime(when)).phase_fraction;
            } catch { /* leave NaN */ }

            return Results.Ok(new {
                core = new { raHours = CoreRa, decDeg = CoreDec },
                fromUtc = from,
                toUtc = to,
                minAltDeg = floor,
                hasLocation = haveLoc,
                visible = peak != null && peak.AltitudeDeg >= floor && bStart != null,
                peak = peak == null ? null : new { utc = peak.Utc, altDeg = peak.AltitudeDeg, azDeg = peak.AzimuthDeg },
                darkWindow = haveLoc ? new { startUtc = darkStart, endUtc = darkEnd } : null,
                bestWindow = bStart == null ? null
                    : new { startUtc = bStart, endUtc = bEnd, hours = bLen, maxAltDeg = bMax },
                moon = new { sepDeg = moonSep, altitudeDeg = moonAlt, illumination = moonIllum, up = moonUp }
            });
        });

        // ---- Custom horizon (az→alt visibility mask) ----

        group.MapGet("/horizon", (ProfileService profile) =>
            Results.Ok(new { points = profile.Active.HorizonPoints ?? new List<HorizonPoint>() }));

        // Replace the whole horizon from the in-UI editor (a list of points).
        group.MapPut("/horizon", (HorizonRequest req, ProfileService profile) => {
            var points = HorizonProfile.Normalize(req?.Points ?? new List<HorizonPoint>());
            profile.UpdateSettings(p => p.HorizonPoints = points);
            return Results.Ok(new { points });
        });

        // Import a horizon file (N.I.N.A. .hrz / Stellarium / TouchNStars text:
        // "azimuth altitude" pairs). The raw text is posted as the body.
        group.MapPost("/horizon/import", async (HttpRequest req, ProfileService profile) => {
            using var reader = new StreamReader(req.Body);
            var text = await reader.ReadToEndAsync();
            var points = HorizonProfile.Parse(text);
            if (points.Count == 0)
                return Results.BadRequest(new { error = "No horizon points found in the file" });
            profile.UpdateSettings(p => p.HorizonPoints = points);
            return Results.Ok(new { points });
        });

        group.MapDelete("/horizon", (ProfileService profile) => {
            profile.UpdateSettings(p => p.HorizonPoints = new List<HorizonPoint>());
            return Results.Ok(new { points = new List<HorizonPoint>() });
        });

        // ---- Site landscape (the ground SKY draws under the sky, issue #80) ----

        group.MapGet("/landscape", (NINA.Polaris.Services.Sky.SiteLandscapeService land) =>
            Results.Ok(new { landscape = land.Info }));

        // Multipart: "file" (equirectangular panorama, 360 deg of azimuth across
        // its width), "topAlt" and "bottomAlt" (altitude of the top and bottom
        // rows), "leftAz" (azimuth of the left edge, default 0 = north), "name".
        group.MapPost("/landscape", async (HttpRequest req, ProfileService profile,
                NINA.Polaris.Services.Sky.SiteLandscapeService land, CancellationToken ct) => {
            if (!req.HasFormContentType)
                return Results.BadRequest(new { error = "Send the panorama as a multipart form." });
            var form = await req.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0)
                return Results.BadRequest(new { error = "Choose a panorama image." });
            static double Num(string? s, double fallback) =>
                double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
            var options = new NINA.Polaris.Services.Sky.LandscapeHipsBuilder.Options(
                TopAltitudeDeg: Num(form["topAlt"], double.NaN),
                BottomAltitudeDeg: Num(form["bottomAlt"], double.NaN),
                LeftAzimuthDeg: Num(form["leftAz"], 0),
                Title: string.IsNullOrWhiteSpace(form["name"]) ? Path.GetFileNameWithoutExtension(file.FileName) : form["name"].ToString());
            try {
                await using var s = file.OpenReadStream();
                var info = await land.ImportAsync(s, options, profile.Active.HorizonPoints, ct);
                return Results.Ok(new { landscape = info });
            } catch (NINA.Polaris.Services.Sky.LandscapeImportException ex) {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        group.MapDelete("/landscape", async (NINA.Polaris.Services.Sky.SiteLandscapeService land) => {
            await land.RemoveAsync();
            return Results.Ok(new { landscape = (object?)null });
        });

        // The HiPS files the SKY engine fetches. The version segment changes on
        // every import so the engine (which caches tiles by URL) never mixes an
        // old landscape's tiles into a new one; the files themselves don't
        // depend on it.
        group.MapGet("/landscape/hips/{version}/{**path}", (string version, string path,
                NINA.Polaris.Services.Sky.SiteLandscapeService land) => {
            var file = land.Resolve(path);
            if (file == null) return Results.NotFound();
            var mime = file.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp" : "text/plain";
            return Results.File(file, mime, enableRangeProcessing: false);
        });

        // Resolve a celestial object name to a thumbnail image URL (NASA
        // Image Library, falling back to Wikipedia). Caches per-name on
        // disk for 30 days. Returns { available: false } when neither
        // provider has anything, never 500s.
        group.MapGet("/image", async (string name, CelestialImageService svc, CancellationToken ct) => {
            if (string.IsNullOrWhiteSpace(name)) {
                return Results.BadRequest(new { error = "name is required" });
            }
            var img = await svc.GetImageAsync(name, ct);
            return Results.Ok(img);
        });

        // Serve a cached thumbnail blob from disk. Pairs with the
        // pre-fetch endpoint to give the UI a fully-offline catalogue:
        // the UI can prefer /api/sky/image/file/{slug} over the remote
        // URL and never hit NASA / Wikipedia at view time.
        group.MapGet("/image/file/{slug}", (string slug, CelestialImageService svc) => {
            var path = svc.GetLocalFilePath(slug);
            if (path == null) return Results.NotFound();
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var mime = ext switch {
                ".png"  => "image/png",
                ".gif"  => "image/gif",
                ".webp" => "image/webp",
                _       => "image/jpeg"
            };
            return Results.File(path, mime);
        });

        // Walk the local DSO catalogue + Moon + planets + curated comets
        // and warm the on-disk image cache for each. After this runs,
        // the Tonight tab works fully offline. Sequential lookups,
        // takes a couple of minutes on first run, then is instant.
        group.MapPost("/image/prefetch", async (
            CelestialImageService imgs,
            SkyCatalogService catalog,
            CometEphemerisService comets,
            CancellationToken ct) => {
            var names = new List<string>();
            // DSOs: prefer the common name (better hit rate on NASA),
            // also include the catalogue code so both cache files exist
            // and the frontend's two-shot lookup always finds something.
            foreach (var dso in catalog.AllObjects) {
                if (!string.IsNullOrEmpty(dso.CommonName)) names.Add(dso.CommonName);
                names.Add(dso.Name);
            }
            names.AddRange(new[] {
                "Moon",
                "Mercury", "Venus", "Mars", "Jupiter", "Saturn", "Uranus", "Neptune"
            });
            foreach (var c in comets.AllComets) names.Add(c.Name);
            var summary = await imgs.PrefetchAsync(names, ct);
            return Results.Ok(summary);
        });

        // Ranked list of objects best positioned for observation tonight
        // from the active profile's location. Includes DSOs (from the
        // local catalog) + Moon + visible planets.
        group.MapGet("/tonights-best", (int? limit, bool? narrowband, TonightsBestService svc) => {
            var n = Math.Clamp(limit ?? 30, 1, 100);
            var result = svc.Compute(n, narrowband);
            return Results.Ok(result);
        });

        // ---- The site's sky (Bortle / SQM) for Tonight's Best ----

        // The saved dark-sky brightness, plus what a connected SQM meter reads
        // right now (offered in the UI, never adopted silently: a reading
        // under a Moon or cloud is not the site's dark sky).
        group.MapGet("/sky-quality", (ProfileService profile, EquipmentManager equip) => {
            var sqm = profile.Active.SkySqm;
            double? meter = null;
            try {
                var w = equip.Weather;
                if (w != null && w.IsConnected && NINA.Polaris.Services.Sky.SkyBrightness.IsValidSqm(w.SkyQuality))
                    meter = Math.Round(w.SkyQuality, 2);
            } catch { /* no meter */ }
            return Results.Ok(new {
                sqm,
                bortle = sqm is { } s ? NINA.Polaris.Services.Sky.SkyBrightness.BortleForSqm(s) : (int?)null,
                meterSqm = meter,
            });
        });

        // Set it from a Bortle class (1..9) or an SQM value; both null clears it.
        group.MapPut("/sky-quality", (SkyQualityRequest req, ProfileService profile) => {
            double? sqm = null;
            if (req?.Sqm is { } v) {
                if (!NINA.Polaris.Services.Sky.SkyBrightness.IsValidSqm(v))
                    return Results.BadRequest(new { error = "SQM must be between 15 and 22.5 mag/arcsec²" });
                sqm = Math.Round(v, 2);
            } else if (req?.Bortle is { } b) {
                if (b < 1 || b > 9) return Results.BadRequest(new { error = "Bortle class must be 1 to 9" });
                sqm = NINA.Polaris.Services.Sky.SkyBrightness.SqmForBortle(b);
            }
            profile.UpdateSettings(p => p.SkySqm = sqm);
            return Results.Ok(new {
                sqm,
                bortle = sqm is { } s ? NINA.Polaris.Services.Sky.SkyBrightness.BortleForSqm(s) : (int?)null,
            });
        });

        // GET /api/sky/nearest-planet?ra={raHours}&dec={decDeg}
        // Returns the Moon or planet closest to the given pointing
        // in angular separation (deg) on the celestial sphere right
        // now. Drives the VIDEO tab's "auto-detect target" button so
        // the operator doesn't have to type "Jupiter" / "Saturn" /
        // "Moon" manually when they slewed to one for planetary
        // imaging. Sun is intentionally excluded (you don't image it
        // with the same rig setup; including would make a 1° pointing
        // to a daytime sky always score 'Sun').
        group.MapGet("/nearest-planet", (double ra, double dec, ProfileService profiles) => {
            var p = profiles.Active;
            var time = new AstroTime(DateTime.UtcNow);
            var observer = new Observer(p.Latitude, p.Longitude, p.Altitude);

            (string name, Body body)[] targets = new[] {
                ("Moon",    Body.Moon),
                ("Mercury", Body.Mercury),
                ("Venus",   Body.Venus),
                ("Mars",    Body.Mars),
                ("Jupiter", Body.Jupiter),
                ("Saturn",  Body.Saturn),
                ("Uranus",  Body.Uranus),
                ("Neptune", Body.Neptune),
            };

            string? bestName = null;
            double bestSep = double.MaxValue;
            double bestRa = 0, bestDec = 0;

            foreach (var (name, body) in targets) {
                try {
                    var eq = Astronomy.Equator(body, time, observer,
                        EquatorEpoch.OfDate, Aberration.Corrected);
                    var sep = AngularSeparationDeg(ra, dec, eq.ra, eq.dec);
                    if (sep < bestSep) {
                        bestSep = sep;
                        bestName = name;
                        bestRa = eq.ra;
                        bestDec = eq.dec;
                    }
                } catch {
                    // AstronomyEngine doesn't compute Pluto-class
                    // bodies in all branches; skip whatever doesn't
                    // converge rather than dragging the whole probe
                    // down with it.
                }
            }

            if (bestName == null)
                return Results.Ok(new { found = false });

            return Results.Ok(new {
                found = true,
                name = bestName,
                raHours = bestRa,
                decDeg = bestDec,
                angularSepDeg = bestSep
            });
        });
    }

    /// <summary>
    /// Great-circle distance between two RA/Dec points in degrees.
    /// Haversine formula in spherical coordinates — accurate at the
    /// arcsec level which is way more than we need to pick "the closest
    /// planet". RA in hours, Dec in degrees, like the rest of the
    /// codebase. Reused by the nearest-planet probe + any future
    /// "what's at this pointing" query.
    /// </summary>
    private static double AngularSeparationDeg(double ra1H, double dec1D, double ra2H, double dec2D) {
        double D2R = Math.PI / 180.0;
        double ra1 = ra1H * 15.0 * D2R;
        double ra2 = ra2H * 15.0 * D2R;
        double d1  = dec1D * D2R;
        double d2  = dec2D * D2R;
        double dRa = ra2 - ra1;
        double dDec = d2 - d1;
        double a = Math.Sin(dDec / 2) * Math.Sin(dDec / 2)
                 + Math.Cos(d1) * Math.Cos(d2) * Math.Sin(dRa / 2) * Math.Sin(dRa / 2);
        double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return c / D2R;
    }

    public record FavouriteRequest(string Name, double RaHours, double DecDeg,
        string? CommonName = null, string? Type = null, string? Source = null);
    public record FavouriteImportRequest(string? Csv);

    private static object FavouriteDto(FavouriteTarget f) => new {
        id = f.Id, name = f.Name, commonName = f.CommonName, type = f.Type,
        raHours = f.RaHours, decDeg = f.DecDeg, source = f.Source, addedUtc = f.AddedUtc
    };

    /// <summary>The same target already starred: same name (case-insensitive)
    /// or within an arcminute of the same spot.</summary>
    internal static FavouriteTarget? FindFavourite(IEnumerable<FavouriteTarget> list, string name, double raHours, double decDeg) {
        foreach (var f in list) {
            if (string.Equals(f.Name?.Trim(), name?.Trim(), StringComparison.OrdinalIgnoreCase)) return f;
            double dDec = Math.Abs(f.DecDeg - decDeg);
            double dRa = Math.Abs(f.RaHours - raHours) * 15.0 * Math.Cos(decDeg * Math.PI / 180.0);
            if (dDec < 1.0 / 60 && dRa < 1.0 / 60) return f;
        }
        return null;
    }

    public record SlewAndCenterRequest(double Ra, double Dec, double ToleranceArcsec = 30.0,
        bool CenterOnly = false, bool Force = false,
        double? Rotation = null, double? RotationToleranceDeg = null);

    /// <summary>POST body for <c>/api/sky/center-body</c>. <c>Body</c> is a
    /// friendly name (Sun/Moon/Mercury…Neptune). <c>OffsetDeg</c> is how far the
    /// nearby star field sits from the object (default 4°); <c>ToleranceArcsec</c>
    /// is the offset-field centering tolerance.</summary>
    public record CenterBodyRequest(string Body, double? OffsetDeg = null,
        double? ToleranceArcsec = null);

    /// <summary>PUT body for <c>/api/sky/horizon</c>: the full set of custom
    /// horizon points from the in-UI editor.</summary>
    public record IssCaptureBody(string? Kind, DateTime Utc, string? Body = null, bool MoveMount = true,
            double? Exposure = null, int? Gain = null, int? Binning = null, int? BitDepth = null,
            double? MarginSec = null, bool SolarFilter = false, bool Force = false) {
        public IssCaptureRequest ToRequest() => new(
            Kind == "transit" ? "transit" : "pass", Utc.ToUniversalTime(),
            string.Equals(Body, "Sun", StringComparison.OrdinalIgnoreCase) ? "Sun" : Body == null ? null : "Moon",
            MoveMount, Math.Clamp(Exposure ?? 0.001, 0.000001, 1), Gain, Math.Clamp(Binning ?? 1, 1, 4),
            BitDepth == 16 ? 16 : 8, Math.Clamp(MarginSec ?? 10, 3, 60), SolarFilter, Force);
    }
    public record HorizonRequest(List<HorizonPoint>? Points);

    /// <summary>The site's sky: an SQM value (wins) or a Bortle class.</summary>
    public record SkyQualityRequest(double? Sqm, int? Bortle);
}