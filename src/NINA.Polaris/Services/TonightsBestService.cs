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

namespace NINA.Polaris.Services;

/// <summary>
/// Ranks celestial objects worth observing tonight from the observer's
/// location. Sources:
///   - DSOs: SkyCatalogService (≈200 Messier/Caldwell/NGC objects)
///   - Moon: AstronomyEngine
///   - Planets: AstronomyEngine (Mercury through Neptune; Pluto excluded
///     since it's effectively never bright enough for the use case)
///   - Comets: postponed to TB-4 follow-up (need orbital-element propagator)
///
/// "Tonight" = window from astronomical dusk (sun -18°) to astronomical
/// dawn at the observer's longitude, or a ±6 h fallback if the sun
/// never sets that far (high latitude summer).
///
/// Scoring is a simple composite:
///   - DSO base: (6 - clamp(mag, -2, 12)) so brighter rises
///   - Planet base: same formula but the planet's apparent magnitude
///   - Moon always present, base 50 + illumination bonus
///   - + (peakAlt / 90) * 20: rewards transit altitude
///   - When the site's sky is set (UserProfile.SkySqm), DSOs lose points
///     for being fainter than the sky towards them at their peak (site
///     sky, airmass and Moon): see <see cref="Sky.SkyBrightness"/>.
///   - Filter: only keep things with peak altitude ≥ 30° during the
///     night window (10° for the Moon, it's always interesting),
///     and dimmer than mag 10 cuts.
///
/// The "FitsCameraFov" flag is computed when a camera is connected and
/// the active rig has a focal length, comparing the object's major /
/// minor axes against the camera FOV in arcminutes.
/// </summary>
public class TonightsBestService {
    private readonly SkyCatalogService    _catalog;
    private readonly AltitudeService      _altitude;
    private readonly EquipmentManager     _equip;
    private readonly ProfileService       _profile;
    private readonly CometEphemerisService? _comets;
    private readonly ILogger<TonightsBestService> _logger;

    public TonightsBestService(
            SkyCatalogService catalog,
            AltitudeService altitude,
            EquipmentManager equip,
            ProfileService profile,
            ILogger<TonightsBestService> logger,
            CometEphemerisService? comets = null) {
        _catalog  = catalog;
        _altitude = altitude;
        _equip    = equip;
        _profile  = profile;
        _comets   = comets;
        _logger   = logger;
    }

    /// <param name="narrowband">Rank emission nebulae as imaged through a
    /// narrowband filter. Null = decide from the rig's filters.</param>
    public TonightsBestResult Compute(int limit = 30, bool? narrowband = null) {
        var lat = _profile.Active.Latitude;
        var lng = _profile.Active.Longitude;
        var nowUtc = DateTime.UtcNow;

        // Night window: astro dusk → astro dawn. Fallback to ±6 h if the
        // sun never reaches -18° (polar summer).
        var night = _altitude.ComputeNightWindow(nowUtc);
        var nightStart = night.AstronomicalDuskUtc;
        var nightEnd   = night.AstronomicalDawnUtc;
        if (nightEnd <= nightStart) {
            nightStart = nowUtc.AddHours(-6);
            nightEnd   = nowUtc.AddHours( 6);
        }

        var fov = ComputeCameraFov();
        var items = new List<TonightCandidate>();
        // The hand-curated Notable catalogue (quasars, pulsars, black holes,
        // lenses, famous stars...) gets its own chip: most of it is far
        // fainter than any brightness gate, and it is wanted for being what
        // it is, not for how it scores. Kept apart from the DSO pool so the
        // position de-dup cannot swallow the Crab Pulsar into M1.
        var notableItems = new List<TonightCandidate>();

        // The site's sky, when the operator has set it, and the Moon.
        var siteSqm = _profile.Active.SkySqm is { } q && Sky.SkyBrightness.IsValidSqm(q) ? q : (double?)null;
        bool nbDetected = DetectNarrowband();
        bool nb = narrowband ?? nbDetected;
        var observer = new Observer(lat, lng, _profile.Active.Altitude);
        var moon = new MoonSampler(observer);

        // --- DSOs ---
        foreach (var dso in _catalog.AllPlanningObjects) {
            bool isNotable = string.Equals(dso.Catalog, "Notable", StringComparison.OrdinalIgnoreCase);
            // FromDso maps a NULL catalog magnitude to the 99.0 sentinel, so a
            // value < 90 means we really have a magnitude. Big emission/bright
            // nebulae (Sh2, LBN) have no magnitude but a known size; the pool
            // includes those (size ≥ 10′) so they can be ranked by SIZE instead.
            bool hasMag = dso.Magnitude < 90;
            double sizeArcmin = dso.SizeArcmin ?? 0;
            // Galaxies are intrinsically fainter than clusters/nebulae, and
            // galaxy hunters expect the mag 11-14 ones (Stephan's Quintet etc.),
            // so let the galaxy family through to a deeper limit while keeping a
            // tighter gate on everything else so the "All" view stays clean.
            bool isGalaxyType = dso.Type != null
                && dso.Type.Contains("Galax", StringComparison.OrdinalIgnoreCase);
            if (isNotable) {
                // no brightness or size gate: altitude and horizon only
            } else if (hasMag) {
                // Coarse brightness gate before the (expensive) altitude track.
                if (dso.Magnitude > (isGalaxyType ? 14.0 : 10.0)) continue;
            } else {
                // Magnitude-less: keep only the big, imageable nebulae.
                if (sizeArcmin < 10) continue;
                // The survey catalogues from scripts/build-extra-catalogs.py
                // hold thousands of dark clouds, faint nebulae and candidate
                // clusters with sizes and without names. Only the ones people
                // know by a name (God's Hand, the Snake) compete for a slot.
                if (NamelessSurvey.Contains(dso.Catalog ?? "") && string.IsNullOrWhiteSpace(dso.CommonName)) continue;
            }
            var (peakAlt, peakAz, peakUtc) = PeakAltitude(dso.Ra, dso.Dec, nightStart, nightEnd, stepMinutes: 30);
            if (peakAlt < 30) continue;
            if (PeakBlockedByHorizon(peakAlt, peakAz)) continue;
            var (curAlt, curAz) = AltitudeService.RaDecToAltAz(dso.Ra, dso.Dec, nowUtc, lat, lng);
            // Magnitude-scored when we have one; otherwise a size-based score so
            // a large nebula ranks comparably to a mid-brightness object. log2
            // keeps the curve gentle (10′→~20, 30′→~26, 100′→~32) and the clamp
            // stops a giant complex from dominating the whole list.
            // Notables are ordered among themselves only: the ones an amateur
            // can actually image (a magnitude 13 quasar) ahead of the ones that
            // are a coordinate to point at (a magnetar), altitude as tie-break.
            var score = isNotable
                ? (int)Math.Round((hasMag ? (20 - Math.Clamp(dso.Magnitude, -2, 20)) * 4 : 0) + peakAlt / 90.0 * 20)
                : hasMag
                ? (int)Math.Round((6 - Math.Clamp(dso.Magnitude, -2, 12)) * 8 + peakAlt / 90.0 * 20)
                : (int)Math.Round(Math.Clamp(6.0 * Math.Log2(Math.Max(sizeArcmin, 5.0)), 10, 42)
                                  + peakAlt / 90.0 * 20);
            // Against the site's sky at the target's best hour: the faint,
            // extended objects drop under a bright or moonlit sky, the compact
            // and the bright ones keep their place.
            var rated = !isNotable && siteSqm is { } sqm
                ? RateAgainstSky(dso.Type, hasMag ? dso.Magnitude : null, sizeArcmin, peakAlt, peakUtc,
                                 dso.Ra, dso.Dec, sqm, nb, moon)
                : null;
            if (rated != null) score -= rated.Value.Penalty;
            var candidate = new TonightCandidate(
                Category:        isNotable ? "Notable" : "Dso",
                Name:            dso.Name,
                CommonName:      dso.CommonName,
                Type:            dso.Type,
                RaHours:         dso.Ra,
                DecDeg:          dso.Dec,
                Magnitude:       hasMag ? dso.Magnitude : (double?)null,
                Size:            sizeArcmin > 0 ? $"{sizeArcmin:0.#}'" : null,
                SizeMajorArcmin: sizeArcmin > 0 ? sizeArcmin : (double?)null,
                SizeMinorArcmin: null,
                CurrentAltDeg:   Math.Round(curAlt, 1),
                CurrentAzDeg:    Math.Round(curAz,  1),
                PeakAltDeg:      Math.Round(peakAlt, 1),
                PeakUtc:         peakUtc,
                Score:           score,
                FitsCameraFov:   fov is null || sizeArcmin <= 0 ? null : sizeArcmin <= Math.Max(fov.WidthArcmin, fov.HeightArcmin),
                CameraFovWidthArcmin:  fov?.WidthArcmin,
                CameraFovHeightArcmin: fov?.HeightArcmin,
                Catalog:         dso.Catalog
            );
            if (rated is { } r)
                candidate = candidate with {
                    SkyBrightness = Math.Round(r.SkySb, 2),
                    SurfaceBrightness = Math.Round(r.ObjectSb, 2),
                    SkyRating = r.Rating,
                    SkyPenalty = r.Penalty,
                };
            (isNotable ? notableItems : items).Add(candidate);
        }

        // Cross-catalogue de-dup: the same physical object is catalogued
        // under several designations (M31 = NGC 224, M33 = NGC 598, …),
        // so it was listed multiple times (field report). Collapse DSOs
        // that share a sky position to one entry, keeping the most
        // familiar designation (Messier > Caldwell > NGC > IC > rest).
        items = DedupDsoByPosition(items);

        // --- Solar-system bodies via AstronomyEngine ---
        var time = new AstroTime(nowUtc);

        // Moon, always include if above horizon at peak.
        AddSolarSystem("Moon", Body.Moon, "Moon", observer, time, nightStart, nightEnd, lat, lng, fov, items,
            minPeakAlt: 10, baseBoost: 50);

        // Planets
        foreach (var (label, body) in PlanetSet()) {
            AddSolarSystem(label, body, "Planet", observer, time, nightStart, nightEnd, lat, lng, fov, items,
                minPeakAlt: 15, baseBoost: 0);
        }

        // Survey catalogues of nebulae with no magnitude, which the scorer has
        // to rank by angular size instead, and the biggest of those out-score
        // every Messier. Counting what clears the pool gate in the shipped
        // catalogue: LBN 916 entries, Sh2 186, and not one of the 1102 carries
        // a common name. Against NGC's 564 and Messier's 99 they simply bury
        // the list. Before Sh2 was capped, the field host returned 58 Sh2 among
        // 128 DSOs and only 17 entries in the whole list had a name at all.
        //
        // Cap the POOL to the highest-scored few of each BEFORE the global
        // cutoff, so the freed slots go to other objects. LDN currently puts
        // nothing through the gate at all; its cap is kept as insurance for a
        // catalogue rebuild that starts carrying sizes for dark nebulae.
        items = CapCatalogue(items, "LBN", 10);
        items = CapCatalogue(items, "LDN", 10);
        items = CapCatalogue(items, "Sh2", 10);

        // Cap DSOs + planets + Moon by score first…
        var byScore = items.OrderByDescending(i => i.Score).ToList();
        var ordered = byScore.Take(limit).ToList();

        // …but a single brightness-weighted global cap STARVES whole types:
        // galaxies are intrinsically fainter than stars/open clusters, so they
        // score low and get buried — the "only Andromeda under Galaxies" report.
        // Guarantee each DSO sub-type's best few are present regardless of the
        // global cutoff (same spirit as the comet append below).
        var seen = new HashSet<string>(ordered.Select(i => i.Category + "/" + i.Name));
        static bool TypeHas(TonightCandidate c, string needle) =>
            c.Type != null && c.Type.Contains(needle, StringComparison.OrdinalIgnoreCase);
        bool IsGalaxy(TonightCandidate c)  => c.Category == "Dso" && TypeHas(c, "Galaxy");
        bool IsNebula(TonightCandidate c)  => c.Category == "Dso" && (TypeHas(c, "Nebula") || TypeHas(c, "HII"));
        bool IsCluster(TonightCandidate c) => c.Category == "Dso" && TypeHas(c, "Cluster") && !TypeHas(c, "Galaxy");
        void TopUp(Func<TonightCandidate, bool> match, int k) {
            int have = ordered.Count(match);
            foreach (var c in byScore) {
                if (have >= k) break;
                if (!match(c)) continue;
                if (seen.Add(c.Category + "/" + c.Name)) { ordered.Add(c); have++; }
            }
        }
        TopUp(IsGalaxy, 25);
        TopUp(IsNebula, 25);
        TopUp(IsCluster, 25);
        // Keep the merged list score-ordered for the default "All" view.
        ordered = ordered.OrderByDescending(i => i.Score).ToList();

        // Notable objects ride along unconditionally, like the comets: they
        // have their own chip, and by score they would never make the cut.
        ordered.AddRange(notableItems.OrderByDescending(i => i.Score));

        // Favourites: the operator's own list, under its own chip, gated by
        // altitude and horizon only, so the answer to "which of my targets
        // are worth it tonight" is one tap away.
        var favItems = new List<TonightCandidate>();
        foreach (var f in _profile.Active.Favourites) {
            if (f.RaHours is < 0 or >= 24 || f.DecDeg is < -90 or > 90) continue;
            var (peakAlt, peakAz, peakUtc) = PeakAltitude(f.RaHours, f.DecDeg, nightStart, nightEnd, stepMinutes: 30);
            if (peakAlt < 30) continue;
            if (PeakBlockedByHorizon(peakAlt, peakAz)) continue;
            var (curAlt, curAz) = AltitudeService.RaDecToAltAz(f.RaHours, f.DecDeg, nowUtc, lat, lng);
            favItems.Add(new TonightCandidate(
                Category: "Favourite", Name: f.Name, CommonName: f.CommonName, Type: f.Type,
                RaHours: f.RaHours, DecDeg: f.DecDeg, Magnitude: null, Size: null,
                SizeMajorArcmin: null, SizeMinorArcmin: null,
                CurrentAltDeg: Math.Round(curAlt, 1), CurrentAzDeg: Math.Round(curAz, 1),
                PeakAltDeg: Math.Round(peakAlt, 1), PeakUtc: peakUtc,
                Score: (int)Math.Round(peakAlt / 90.0 * 40),
                FitsCameraFov: null, CameraFovWidthArcmin: fov?.WidthArcmin, CameraFovHeightArcmin: fov?.HeightArcmin,
                Catalog: "Favourite"));
        }
        ordered.AddRange(favItems.OrderByDescending(i => i.Score));

        // …then append comets unconditionally. They share their own
        // category-filter chip in the UI, so cutting them by the global
        // limit (DSOs dominate the top of the list and would always
        // win the slot fight) would mean the "Comets" tab silently empty.
        // Curated list is small (~10), so the append cost is trivial.
        var cometItems = new List<TonightCandidate>();
        if (_comets != null) {
            foreach (var comet in _comets.AllComets) {
                AddComet(comet, observer, nightStart, nightEnd, lat, lng, fov, cometItems);
            }
        }
        ordered.AddRange(cometItems.OrderByDescending(i => i.Score));
        return new TonightsBestResult(
            ComputedAtUtc:     nowUtc,
            NightStartUtc:     nightStart,
            NightEndUtc:       nightEnd,
            ObserverLat:       lat,
            ObserverLon:       lng,
            CameraFovWidthArcmin:  fov?.WidthArcmin,
            CameraFovHeightArcmin: fov?.HeightArcmin,
            Items:             ordered,
            Sky: new TonightSky(
                Sqm: siteSqm,
                Bortle: siteSqm is { } s2 ? Sky.SkyBrightness.BortleForSqm(s2) : null,
                Narrowband: nb,
                NarrowbandDetected: nbDetected,
                MoonIllumination: Math.Round(moon.Illumination, 2),
                MoonPhaseAngleDeg: Math.Round(moon.PhaseAngleDeg, 1)));
    }

    /// <summary>The site sky against one DSO at its peak: the sky brightness
    /// towards it (airmass and Moon included), its mean surface brightness,
    /// and the score penalty. Null when the object has no size to spread its
    /// light over, so its surface brightness is unknown.</summary>
    private static (double SkySb, double ObjectSb, string Rating, int Penalty)? RateAgainstSky(
            string? type, double? mag, double sizeArcmin, double peakAlt, DateTime peakUtc,
            double ra, double dec, double siteSqm, bool narrowband, MoonSampler moon) {
        var kind = Sky.SkyBrightness.KindOf(type);
        if (Sky.SkyBrightness.Sensitivity(kind, narrowband) <= 0) return null;
        double? sb = Sky.SkyBrightness.SurfaceBrightness(mag, sizeArcmin > 0 ? sizeArcmin : null,
            kind == Sky.SkyBrightness.Kind.Galaxy && sizeArcmin > 0 ? sizeArcmin * Sky.SkyBrightness.GalaxyAxisRatio : null);
        bool nebula = kind is Sky.SkyBrightness.Kind.Emission or Sky.SkyBrightness.Kind.Reflection or Sky.SkyBrightness.Kind.Dark;
        // A measured magnitude that puts the mean above the faint-nebula
        // level marks a bright nebula with a brilliant core (M42, Carina).
        bool brightNebula = nebula && sb is { } measured && measured < Sky.SkyBrightness.FaintNebulaSb;
        if (sb == null && mag == null && sizeArcmin >= 10 && nebula)
            sb = Sky.SkyBrightness.FaintNebulaSb;
        // A nebula's catalogue magnitude is often a nominal or photographic
        // figure: IC 434 is "mag 11 over 90′", 29.4 mag/arcsec², which
        // would rule the Horsehead out even from a Bortle 4 site where it
        // comes out in three hours. Cap them at the faint-nebula value.
        if (nebula && sb > Sky.SkyBrightness.FaintNebulaSb)
            sb = Sky.SkyBrightness.FaintNebulaSb;
        if (sb is not { } objectSb) return null;
        // The object's own light is dimmed by the extra air at low altitude,
        // on top of the brighter sky there: the two together are why a
        // target near the horizon is hard even from a dark site.
        double dimmed = objectSb + Sky.SkyBrightness.Extinction * (Sky.SkyBrightness.Airmass(peakAlt) - 1);
        var (moonAlt, moonRa, moonDec) = moon.At(peakUtc);
        double sep = SeparationDeg(ra, dec, moonRa, moonDec);
        double skySb = Sky.SkyBrightness.AtTarget(siteSqm, peakAlt, moonAlt, moon.PhaseAngleDeg, sep);
        var (penalty, rating, _) = Sky.SkyBrightness.Rate(dimmed, skySb, kind, narrowband, brightNebula);
        return (skySb, objectSb, rating, penalty);
    }

    private static double SeparationDeg(double ra1h, double dec1, double ra2h, double dec2) {
        const double d = Math.PI / 180;
        double c = Math.Sin(dec1 * d) * Math.Sin(dec2 * d)
                 + Math.Cos(dec1 * d) * Math.Cos(dec2 * d) * Math.Cos((ra1h - ra2h) * 15 * d);
        return Math.Acos(Math.Clamp(c, -1, 1)) / d;
    }

    /// <summary>A narrowband or multi-band line filter on the active rig: the
    /// fixed attached filter, a slot of the saved wheel names, or a slot of
    /// the connected wheel.</summary>
    private bool DetectNarrowband() {
        try {
            var rig = _profile.ActiveEquipmentProfile;
            if (rig != null) {
                if (Sky.SkyBrightness.IsNarrowbandFilter(rig.AttachedFilter)) return true;
                if ((rig.FilterNames ?? Array.Empty<string>()).Any(Sky.SkyBrightness.IsNarrowbandFilter)) return true;
            }
            var fw = _equip.FilterWheel;
            if (fw != null && fw.IsConnected
                && (fw.FilterNames ?? Array.Empty<string>()).Any(Sky.SkyBrightness.IsNarrowbandFilter)) return true;
        } catch { /* a wheel mid-reconnect: no filter known */ }
        return false;
    }

    /// <summary>Moon altitude and position at the 30-minute peak times, which
    /// many objects share, plus tonight's phase.</summary>
    private sealed class MoonSampler {
        private readonly Observer _observer;
        private readonly Dictionary<DateTime, (double Alt, double Ra, double Dec)> _cache = new();
        public double PhaseAngleDeg { get; } = 180;
        public double Illumination { get; }

        public MoonSampler(Observer observer) {
            _observer = observer;
            try {
                var illum = Astronomy.Illumination(Body.Moon, new AstroTime(DateTime.UtcNow));
                PhaseAngleDeg = illum.phase_angle;
                Illumination = illum.phase_fraction;
            } catch { /* keep "new": no Moon term */ }
        }

        public (double Alt, double Ra, double Dec) At(DateTime utc) {
            if (_cache.TryGetValue(utc, out var v)) return v;
            try {
                var t = new AstroTime(utc);
                var eq = Astronomy.Equator(Body.Moon, t, _observer, EquatorEpoch.OfDate, Aberration.Corrected);
                var hor = Astronomy.Horizon(t, _observer, eq.ra, eq.dec, Refraction.Normal);
                v = (hor.altitude, eq.ra, eq.dec);
            } catch { v = (-90, 0, 0); }
            _cache[utc] = v;
            return v;
        }
    }

    /// <summary>
    /// Keep only the <paramref name="max"/> highest-scored candidates whose name
    /// belongs to the given catalogue prefix (e.g. "LBN", "LDN"), dropping the
    /// rest. Non-matching candidates pass through untouched. The prefix must be
    /// followed by a non-letter (space/digit) so "LBN 552" matches but a
    /// hypothetical "LBNxyz" does not.
    /// </summary>
    internal static List<TonightCandidate> CapCatalogue(
            List<TonightCandidate> items, string prefix, int max) {
        bool IsMatch(TonightCandidate c) =>
            c.Category == "Dso" && c.Name != null
            && c.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (c.Name.Length == prefix.Length || !char.IsLetter(c.Name[prefix.Length]));
        var keep = items.Where(IsMatch)
                        .OrderByDescending(c => c.Score)
                        .Take(max)
                        .Select(c => c.Name)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return items.Where(c => !IsMatch(c) || keep.Contains(c.Name!)).ToList();
    }

    /// <summary>How far apart two rows may be and still be one object. Wide
    /// enough for catalogues that disagree on a galaxy's centre, far below the
    /// separation of any two objects worth listing separately.</summary>
    internal const double DedupToleranceArcsec = 30.0;

    /// <summary>Catalogues whose rows carry a size and no magnitude, and
    /// enter the pool only when they also carry a common name.</summary>
    internal static readonly HashSet<string> NamelessSurvey =
        new(StringComparer.OrdinalIgnoreCase) { "B", "vdB", "Ced", "RCW", "Gum", "CG", "PN", "OCl" };

    /// <summary>
    /// One entry per physical object, under its most familiar name.
    ///
    /// <para>Two things were wrong. The rank was parsed out of the DISPLAY NAME
    /// and only knew four catalogues, so everything else tied at 10 and the
    /// winner fell out of input order. And the position match bucketed
    /// coordinates at two arcseconds, which puts two rows for the same object
    /// in different buckets whenever they straddle a boundary or disagree by
    /// more than the bucket: Arp 168 and M32 are 3 arcsec apart, so Andromeda's
    /// companion was listed twice, once under a name nobody uses.</para>
    ///
    /// <para>Now it compares real angular separation and uses the shared
    /// catalogue rank. Position alone still decides, with no alias or type
    /// check: this is a list of places to point the telescope for a night, and
    /// two catalogue rows at one position are one place. That is deliberately
    /// looser than the annotation overlay, which merges only on an alias link
    /// (see <see cref="Sky.AnnotationSynonyms"/>) because hiding an object from
    /// a picture of the sky is worse than a crowded label.</para>
    /// </summary>
    internal static List<TonightCandidate> DedupDsoByPosition(List<TonightCandidate> items) {
        var others = new List<TonightCandidate>();
        var dsos = new List<TonightCandidate>();
        foreach (var c in items) {
            if (c.Category == "Dso") dsos.Add(c); else others.Add(c);
        }

        // Best first, so the survivor of each group is the one already at the
        // front and every later row is compared against a decided winner.
        var ranked = dsos
            .OrderBy(c => NINA.Polaris.Services.Sky.DesignationRank.OfName(c.Name))
            .ThenByDescending(c => c.Score)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .ToList();

        // Declination bands one tolerance wide, so each row is compared against
        // the handful of neighbours that could possibly be it rather than
        // against everything kept so far. The pool here is thousands of rows.
        const double band = DedupToleranceArcsec / 3600.0;
        var byBand = new Dictionary<long, List<TonightCandidate>>();
        var kept = new List<TonightCandidate>();
        foreach (var c in ranked) {
            long b = (long)Math.Floor(c.DecDeg / band);
            bool duplicate = false;
            for (long k = b - 1; k <= b + 1 && !duplicate; k++) {
                if (!byBand.TryGetValue(k, out var near)) continue;
                duplicate = near.Any(o => SeparationArcsec(o, c) <= DedupToleranceArcsec);
            }
            if (duplicate) continue;
            kept.Add(c);
            if (!byBand.TryGetValue(b, out var list)) byBand[b] = list = new List<TonightCandidate>();
            list.Add(c);
        }

        // Order is irrelevant here, the caller re-sorts by score.
        var result = new List<TonightCandidate>(others);
        result.AddRange(kept);
        return result;
    }

    private static double SeparationArcsec(TonightCandidate a, TonightCandidate b) {
        var meanDec = (a.DecDeg + b.DecDeg) / 2.0 * Math.PI / 180.0;
        var dRa = (a.RaHours - b.RaHours) * 15.0 * Math.Cos(meanDec);
        var dDec = a.DecDeg - b.DecDeg;
        return Math.Sqrt(dRa * dRa + dDec * dDec) * 3600.0;
    }

    private void AddSolarSystem(string name, Body body, string category,
                                Observer observer, AstroTime time,
                                DateTime nightStart, DateTime nightEnd,
                                double lat, double lng,
                                CameraFov? fov,
                                List<TonightCandidate> items,
                                double minPeakAlt, int baseBoost) {
        try {
            // Apparent equatorial coords (RA in hours, Dec in deg). Use
            // EquatorEpoch.OfDate so the position aligns with the
            // observation epoch rather than J2000.
            var eq = Astronomy.Equator(body, time, observer, EquatorEpoch.OfDate, Aberration.Corrected);
            var ra  = eq.ra;
            var dec = eq.dec;

            var (peakAlt, peakAz, peakUtc) = PeakAltitudeBody(body, observer, nightStart, nightEnd, stepMinutes: 30);
            if (peakAlt < minPeakAlt) return;
            if (PeakBlockedByHorizon(peakAlt, peakAz)) return;
            var (curAlt, curAz) = AltitudeService.RaDecToAltAz(ra, dec, DateTime.UtcNow, lat, lng);

            double? mag = null;
            try {
                var illum = Astronomy.Illumination(body, time);
                mag = illum.mag;
            } catch { /* Some bodies (Sun-only) don't compute; safe to skip */ }

            double scoreBase = mag.HasValue
                ? (4 - Math.Clamp(mag.Value, -13, 12)) * 6
                : 30;
            var score = (int)Math.Round(baseBoost + scoreBase + peakAlt / 90.0 * 20);

            items.Add(new TonightCandidate(
                Category:        category,
                Name:            name,
                CommonName:      null,
                Type:            category,
                RaHours:         ra,
                DecDeg:          dec,
                Magnitude:       mag.HasValue ? Math.Round(mag.Value, 2) : null,
                Size:            null,
                SizeMajorArcmin: null,
                SizeMinorArcmin: null,
                CurrentAltDeg:   Math.Round(curAlt, 1),
                CurrentAzDeg:    Math.Round(curAz,  1),
                PeakAltDeg:      Math.Round(peakAlt, 1),
                PeakUtc:         peakUtc,
                Score:           score,
                FitsCameraFov:   null,
                CameraFovWidthArcmin:  fov?.WidthArcmin,
                CameraFovHeightArcmin: fov?.HeightArcmin
            ));
        } catch (Exception ex) {
            _logger.LogDebug(ex, "Skipping body {Name} (AstronomyEngine error)", name);
        }
    }

    private void AddComet(CometElements c, Observer observer,
                          DateTime nightStart, DateTime nightEnd,
                          double lat, double lng,
                          CameraFov? fov, List<TonightCandidate> items) {
        try {
            // Sample position at peak-search points (every 30 min through
            // the night). We track the best altitude AND remember the
            // closest-to-now position for the "current" RA/Dec.
            var nowUtc = DateTime.UtcNow;
            var site = new CometSite(lat, lng, 0);
            var nowPos = _comets!.Compute(c, nowUtc, site);
            // The score pushes the dim ones to the bottom of the list. Past
            // magnitude 18 a comet is out of reach for a night with a small
            // telescope, and there are hundreds of them.
            if (!(nowPos.EstimatedMagnitude <= 18)) return;

            double peakAlt = -90, peakAz = 0;
            DateTime peakUtc = nightStart;
            for (var t = nightStart; t <= nightEnd; t = t.AddMinutes(30)) {
                var p = _comets.Compute(c, t);
                var (alt, az) = AltitudeService.RaDecToAltAz(p.RaHours, p.DecDeg, t, lat, lng);
                if (alt > peakAlt) { peakAlt = alt; peakAz = az; peakUtc = t; }
            }
            if (peakAlt < 15) return;
            if (PeakBlockedByHorizon(peakAlt, peakAz)) return;

            var (curAlt, curAz) = AltitudeService.RaDecToAltAz(
                nowPos.RaHours, nowPos.DecDeg, nowUtc, lat, lng);

            // Comets get a small boost on score so an actually-bright apparition
            // outranks a mediocre DSO with the same magnitude, they're event-
            // worthy targets the user probably wants to plan around.
            var score = (int)Math.Round(
                (8 - Math.Clamp(nowPos.EstimatedMagnitude, -5, 13)) * 7
                + peakAlt / 90.0 * 20
                + 5);

            items.Add(new TonightCandidate(
                Category:        "Comet",
                Name:            c.Name,
                CommonName:      null,
                Type:            "Comet",
                RaHours:         nowPos.RaHours,
                DecDeg:          nowPos.DecDeg,
                Magnitude:       Math.Round(nowPos.EstimatedMagnitude, 2),
                Size:            null,
                SizeMajorArcmin: null,
                SizeMinorArcmin: null,
                CurrentAltDeg:   Math.Round(curAlt, 1),
                CurrentAzDeg:    Math.Round(curAz,  1),
                PeakAltDeg:      Math.Round(peakAlt, 1),
                PeakUtc:         peakUtc,
                Score:           score,
                FitsCameraFov:   null,
                CameraFovWidthArcmin:  fov?.WidthArcmin,
                CameraFovHeightArcmin: fov?.HeightArcmin
            ));
        } catch (Exception ex) {
            _logger.LogDebug(ex, "Skipping comet {Name}", c.Name);
        }
    }

    private static IEnumerable<(string Name, Body Body)> PlanetSet() {
        yield return ("Mercury", Body.Mercury);
        yield return ("Venus",   Body.Venus);
        yield return ("Mars",    Body.Mars);
        yield return ("Jupiter", Body.Jupiter);
        yield return ("Saturn",  Body.Saturn);
        yield return ("Uranus",  Body.Uranus);
        yield return ("Neptune", Body.Neptune);
    }

    private (double peakAlt, double peakAz, DateTime peakUtc) PeakAltitude(double ra, double dec,
                                                            DateTime from, DateTime to,
                                                            int stepMinutes) {
        var track = _altitude.ComputeTrack(ra, dec, from, to, stepMinutes);
        if (track.Count == 0) return (-90, 0, from);
        var best = track.OrderByDescending(s => s.AltitudeDeg).First();
        return (best.AltitudeDeg, best.AzimuthDeg, best.Utc);
    }

    /// <summary>True when the peak (highest point of the night) sits below the
    /// site's custom horizon — i.e. the target never clears the trees/buildings
    /// at that azimuth. Always false when no custom horizon is defined.</summary>
    private bool PeakBlockedByHorizon(double peakAlt, double peakAz) =>
        HorizonProfile.IsBlocked(_profile.Active.HorizonPoints ?? new List<HorizonPoint>(), peakAlt, peakAz);

    private (double peakAlt, double peakAz, DateTime peakUtc) PeakAltitudeBody(Body body, Observer observer,
                                                                DateTime from, DateTime to,
                                                                int stepMinutes) {
        double peak = -90, peakAz = 0;
        DateTime peakAt = from;
        for (var t = from; t <= to; t = t.AddMinutes(stepMinutes)) {
            var time = new AstroTime(t);
            var eq = Astronomy.Equator(body, time, observer, EquatorEpoch.OfDate, Aberration.Corrected);
            var horiz = Astronomy.Horizon(time, observer, eq.ra, eq.dec, Refraction.Normal);
            if (horiz.altitude > peak) { peak = horiz.altitude; peakAz = horiz.azimuth; peakAt = t; }
        }
        return (peak, peakAz, peakAt);
    }

    private CameraFov? ComputeCameraFov() {
        // The connected camera, else the sensor the active rig remembers, so
        // the framing fit works at a desk with nothing connected. A default
        // guess is not a fit, so without either there is no FOV.
        var rig = _profile.ActiveEquipmentProfile;
        var sensor = RigSensorMemoryService.Resolve(_equip.Camera, rig, _profile.Active);
        if (sensor.Source == "default") return null;
        var sensorWmm = sensor.WidthMm;
        var sensorHmm = sensor.HeightMm;
        var focalMm   = rig?.FocalLengthMm > 0 ? rig.FocalLengthMm : _profile.Active.FocalLengthMm;
        if (focalMm <= 0) return null;

        var fovWdeg = 2 * Math.Atan(sensorWmm / (2 * focalMm)) * (180.0 / Math.PI);
        var fovHdeg = 2 * Math.Atan(sensorHmm / (2 * focalMm)) * (180.0 / Math.PI);
        return new CameraFov(
            WidthArcmin:  Math.Round(fovWdeg  * 60, 1),
            HeightArcmin: Math.Round(fovHdeg  * 60, 1));
    }

    private record CameraFov(double WidthArcmin, double HeightArcmin);
}

// ---------- DTOs ----------

public record TonightsBestResult(
    DateTime ComputedAtUtc,
    DateTime NightStartUtc,
    DateTime NightEndUtc,
    double ObserverLat,
    double ObserverLon,
    double? CameraFovWidthArcmin,
    double? CameraFovHeightArcmin,
    IReadOnlyList<TonightCandidate> Items,
    TonightSky? Sky = null);

/// <summary>The sky the list was ranked for. <c>Sqm</c> null = the site's
/// sky is not set and the list ignores it.</summary>
public record TonightSky(
    double? Sqm,
    int? Bortle,
    bool Narrowband,
    bool NarrowbandDetected,
    double MoonIllumination,
    double MoonPhaseAngleDeg);

public record TonightCandidate(
    string Category,
    string Name,
    string? CommonName,
    string? Type,
    double RaHours,
    double DecDeg,
    double? Magnitude,
    string? Size,
    double? SizeMajorArcmin,
    double? SizeMinorArcmin,
    double CurrentAltDeg,
    double CurrentAzDeg,
    double PeakAltDeg,
    DateTime PeakUtc,
    int Score,
    bool? FitsCameraFov,
    double? CameraFovWidthArcmin,
    double? CameraFovHeightArcmin,
    string? Catalog = null) {
    /// <summary>Sky brightness towards the object at its peak, mag/arcsec²
    /// (site sky, airmass and Moon). Null when the site sky is not set or the
    /// object's surface brightness is unknown.</summary>
    public double? SkyBrightness { get; init; }
    /// <summary>Mean surface brightness, mag/arcsec².</summary>
    public double? SurfaceBrightness { get; init; }
    /// <summary>"great", "good", "fair" (possible) or "hard" for this sky.</summary>
    public string? SkyRating { get; init; }
    /// <summary>Points taken off the score for the sky.</summary>
    public int? SkyPenalty { get; init; }
}