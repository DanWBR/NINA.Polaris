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

namespace NINA.Polaris.Services.Sky;

/// <summary>One moment of a pass, as the site sees it. Azimuth from north
/// through east; the altitude has no refraction in it.</summary>
public sealed record PassPoint(DateTime Utc, double AltDeg, double AzDeg, double RangeKm);

/// <summary>A pass that can be seen: the sky is dark and the Sun lights the
/// station. The three points cover only that part of the pass.</summary>
public sealed record SatellitePass(PassPoint Start, PassPoint Highest, PassPoint End,
    bool StartsInShadow, bool EndsInShadow, double Magnitude, double SpeedDegPerSec, double SizeArcsec);

/// <summary>The station in front of the Sun or the Moon.</summary>
/// <param name="Visible">True when it happens at the site itself.</param>
/// <param name="DurationSec">At the site when visible there, otherwise on the center line.</param>
/// <param name="TravelKm">From the site to the nearest point of the center line.</param>
/// <param name="TravelAzDeg">Which way that point is.</param>
/// <param name="HalfWidthKm">How far from the center line it can still be seen, at least.</param>
public sealed record SatelliteTransit(string Body, DateTime Utc, bool Visible, double DurationSec,
    double AltDeg, double AzDeg, double RangeKm, double SeparationArcmin, double BodyRadiusArcmin,
    double TravelKm, double TravelAzDeg, double CenterLatitude, double CenterLongitude, double HalfWidthKm,
    double SpeedDegPerSec, double SizeArcsec, double MoonIllumination);

/// <summary>
/// The visible passes of a satellite over a site, and its transits in front of
/// the Sun and the Moon. Pure geometry: an orbit, a place and a time span in,
/// two lists out.
/// </summary>
public sealed class SatellitePassFinder {
    /// <summary>Lower than this the station is far away and in thick air.</summary>
    public const double MinAltitudeDeg = 10;
    /// <summary>The end of civil twilight, from when the station stands out.</summary>
    public const double DarkSunAltitudeDeg = -6;
    /// <summary>End to end, https://www.nasa.gov/international-space-station/space-station-facts-and-figures/</summary>
    public const double IssLengthM = 109;

    private const double Deg = Math.PI / 180;
    private const double AuKm = 149597870.7;
    private const double A = 6378.137, F = 1 / 298.257223563;   // WGS-84
    private const double SunRadiusKm = 695700, MoonRadiusKm = 1737.4, EarthRadiusKm = 6371;

    private readonly Sgp4 _orbit;
    private readonly double _stdMag, _lat, _lon, _heightKm, _lengthM;
    private readonly Vec3 _site;

    public SatellitePassFinder(Sgp4 orbit, double latitudeDeg, double longitudeDeg, double elevationM,
            double standardMagnitude, double lengthM = IssLengthM) {
        _orbit = orbit;
        _lat = latitudeDeg * Deg;
        _lon = longitudeDeg * Deg;
        _heightKm = elevationM / 1000;
        _stdMag = standardMagnitude;
        _lengthM = lengthM;
        _site = Ground(_lat, _lon, _heightKm);
    }

    public (List<SatellitePass> Passes, List<SatelliteTransit> Transits) Find(
            DateTime fromUtc, double days, double travelKm, CancellationToken ct = default) {
        var passes = new List<SatellitePass>();
        var transits = new List<SatelliteTransit>();
        var end = fromUtc.AddDays(days);
        // Every orbit has one highest moment. A minute apart, three samples
        // around it always bracket it.
        double Alt(DateTime t) => LookAt(t).AltDeg;
        var step = TimeSpan.FromMinutes(1);
        double before = Alt(fromUtc - step), here = Alt(fromUtc);
        for (var t = fromUtc; t < end; t += step) {
            ct.ThrowIfCancellationRequested();
            double next = Alt(t + step);
            if (here >= before && here > next && here > MinAltitudeDeg - 15) {
                var top = Highest(Alt, t - step, t + step);
                if (Alt(top) > MinAltitudeDeg) {
                    var rise = Crossing(x => Alt(x) > MinAltitudeDeg, top, -1);
                    var set = Crossing(x => Alt(x) > MinAltitudeDeg, top, +1);
                    if (VisiblePart(rise, set, top) is { } p && p.End.Utc > fromUtc) passes.Add(p);
                    foreach (var body in new[] { Body.Sun, Body.Moon })
                        if (Transit(body, rise, set, travelKm) is { } tr && tr.Utc > fromUtc) transits.Add(tr);
                }
            }
            before = here;
            here = next;
        }
        return (passes, transits);
    }

    // ---- passes ----

    private SatellitePass? VisiblePart(DateTime rise, DateTime set, DateTime top) {
        // The Sun hardly moves among the stars during a pass.
        var sun = BodyInertial(Body.Sun, top);
        bool Visible(DateTime t) => SunAltitude(sun, t) < DarkSunAltitudeDeg && Lit(sun, t);
        DateTime? first = null, last = null, best = null;
        double bestAlt = -90;
        for (var t = rise; t <= set; t += TimeSpan.FromSeconds(1)) {
            if (!Visible(t)) {
                if (first != null) break;
                continue;
            }
            first ??= t;
            last = t;
            var alt = LookAt(t).AltDeg;
            if (alt > bestAlt) { bestAlt = alt; best = t; }
        }
        if (first is not { } a || last is not { } z || best is not { } b || (z - a).TotalSeconds < 10) return null;
        var high = LookAt(b);
        return new SatellitePass(LookAt(a), high, LookAt(z),
            StartsInShadow: (a - rise).TotalSeconds > 1.5 && !Lit(sun, a.AddSeconds(-2)),
            EndsInShadow: (set - z).TotalSeconds > 1.5 && !Lit(sun, z.AddSeconds(2)),
            Magnitude(sun, b, high.RangeKm), Speed(b), SizeArcsec(high.RangeKm));
    }

    /// <summary>In sunlight: from the satellite, more than half of the Sun is
    /// clear of the Earth.</summary>
    private bool Lit(Vec3 sun, DateTime t) {
        var s = _orbit.PositionAt(t);
        var toEarth = -1 * s;
        return toEarth.AngleTo(sun - s) > Math.Asin(EarthRadiusKm / s.Length);
    }

    private double SunAltitude(Vec3 sun, DateTime t) => Look(sun.AxesTurnedZ(Sgp4.Gmst(t)) - _site).Alt;

    /// <summary>The same formula as the sky map: the standard magnitude is for
    /// 1000 km and half lit (https://www.prismnet.com/~mmccants/tles/mccdesc.html).</summary>
    private double Magnitude(Vec3 sun, DateTime t, double rangeKm) {
        var s = _orbit.PositionAt(t);
        var site = _site.AxesTurnedZ(-Sgp4.Gmst(t));
        var phase = (s - site).AngleTo(s - sun);
        return _stdMag - 15.75 + 2.5 * Math.Log10(rangeKm * rangeKm / (0.5 * Math.Cos(phase) + 0.5));
    }

    // ---- transits ----

    /// <summary>
    /// The line from the center of the body through the station runs on to a
    /// point on the ground, where the transit is central. That point crosses the
    /// ground during the pass; the transit is listed when it comes within
    /// <paramref name="travelKm"/> of the site.
    /// </summary>
    private SatelliteTransit? Transit(Body body, DateTime rise, DateTime set, double travelKm) {
        var mid = rise + (set - rise) / 2;
        var inertial = BodyInertial(body, mid);
        if (Look(inertial.AxesTurnedZ(Sgp4.Gmst(mid)) - _site).Alt < MinAltitudeDeg - 3) return null;
        // Over one pass the Moon moves about 5 arcmin, so its place is taken at
        // both ends and interpolated.
        var a = BodyInertial(body, rise);
        var z = BodyInertial(body, set);
        double span = Math.Max(1, (set - rise).TotalSeconds);
        Vec3 At(DateTime t) => (a + ((t - rise).TotalSeconds / span) * (z - a)).AxesTurnedZ(Sgp4.Gmst(t));
        double Distance(DateTime t) => CenterOnGround(At(t), Fixed(t)) is { } g ? (g - _site).Length : 1e9;

        var step = TimeSpan.FromSeconds(5);
        DateTime best = rise;
        double bestKm = double.MaxValue;
        for (var t = rise; t <= set; t += step) {
            var km = Distance(t);
            if (km < bestKm) { bestKm = km; best = t; }
        }
        // 5 s is up to some 100 km of ground track, more when the body is low.
        if (bestKm > travelKm + 400) return null;
        best = Highest(t => -Distance(t), best - step, best + step);
        bestKm = Distance(best);
        if (bestKm > travelKm || CenterOnGround(At(best), Fixed(best)) is not { } ground) return null;

        var bodyRadiusKm = body == Body.Sun ? SunRadiusKm : MoonRadiusKm;
        double Sep(Vec3 from, DateTime t) => (Fixed(t) - from).AngleTo(At(t) - from);
        double Radius(Vec3 from, DateTime t) => Math.Asin(bodyRadiusKm / (At(t) - from).Length);

        var closest = Highest(t => -Sep(_site, t), best - step, best + step);
        var visible = Sep(_site, closest) < Radius(_site, closest);
        var place = visible ? _site : ground;
        var when = visible ? closest : best;
        bool InFront(DateTime t) => Sep(place, t) < Radius(place, t);
        var look = Look(At(when) - place);
        if (look.Alt < MinAltitudeDeg) return null;
        var seconds = (Crossing(InFront, when, +1) - Crossing(InFront, when, -1)).TotalSeconds;
        var range = (Fixed(when) - place).Length;
        var (lat, lon) = Geodetic(ground);
        var to = Look(ground - _site);
        return new SatelliteTransit(body.ToString(), when, visible, seconds, look.Alt, look.Az, range,
            Sep(_site, closest) / Deg * 60, Radius(place, when) / Deg * 60,
            bestKm, to.Az, lat, lon, range * Math.Tan(Radius(place, when)),
            Speed(when), SizeArcsec(range),
            body == Body.Moon ? Astronomy.Illumination(Body.Moon, new AstroTime(when)).phase_fraction : 0);
    }

    /// <summary>Where the line body-satellite meets the ground at the height of
    /// the site; null when it misses the Earth.</summary>
    private Vec3? CenterOnGround(Vec3 body, Vec3 sat) {
        double ae = A + _heightKm, be = A * (1 - F) + _heightKm;
        // Stretch Z so the ellipsoid becomes a sphere of radius ae.
        double k = ae / be;
        var s = new Vec3(sat.X, sat.Y, sat.Z * k);
        var d = s - new Vec3(body.X, body.Y, body.Z * k);
        d = (1 / d.Length) * d;
        double b = s.Dot(d), c = s.Dot(s) - ae * ae, q = b * b - c;
        if (q < 0) return null;
        double r = -b - Math.Sqrt(q);
        if (r < 0) return null;
        var g = s + r * d;
        return new Vec3(g.X, g.Y, g.Z / k);
    }

    // ---- places and directions ----

    private Vec3 Fixed(DateTime t) => _orbit.PositionAt(t).AxesTurnedZ(Sgp4.Gmst(t));

    /// <summary>The Sun or the Moon from the center of the Earth, in km, on the
    /// same axes as the orbit: equator of date, with right ascension counted so
    /// that the mean sidereal time turns it into Earth-fixed axes.</summary>
    private static Vec3 BodyInertial(Body body, DateTime utc) {
        var time = new AstroTime(utc);
        var v = Astronomy.RotateVector(Astronomy.Rotation_EQJ_EQD(time),
            Astronomy.GeoVector(body, time, Aberration.Corrected));
        var apparent = Astronomy.SiderealTime(time) / 12 * Math.PI;
        return (AuKm * new Vec3(v.x, v.y, v.z)).AxesTurnedZ(apparent - Sgp4.Gmst(utc));
    }

    public PassPoint LookAt(DateTime t) {
        var d = Fixed(t) - _site;
        var (alt, az) = Look(d);
        return new PassPoint(t, alt, az, d.Length);
    }

    private (double Alt, double Az) Look(Vec3 d) {
        var e = East(d);
        return (Math.Asin(e.Z / e.Length) / Deg, (Math.Atan2(e.X, e.Y) / Deg + 360) % 360);
    }

    /// <summary>An Earth-fixed direction as east, north, up at the site.</summary>
    private Vec3 East(Vec3 d) {
        var (sl, cl) = Math.SinCos(_lon);
        var (sp, cp) = Math.SinCos(_lat);
        return new Vec3(-sl * d.X + cl * d.Y,
            -sp * cl * d.X - sp * sl * d.Y + cp * d.Z,
            cp * cl * d.X + cp * sl * d.Y + sp * d.Z);
    }

    /// <summary>Across the sky as seen by a mount that stands still.</summary>
    private double Speed(DateTime t) =>
        (Fixed(t.AddSeconds(-0.5)) - _site).AngleTo(Fixed(t.AddSeconds(0.5)) - _site) / Deg;

    private double SizeArcsec(double rangeKm) => _lengthM / 1000 / rangeKm / Deg * 3600;

    private static Vec3 Ground(double lat, double lon, double heightKm) {
        double e2 = F * (2 - F), n = A / Math.Sqrt(1 - e2 * Math.Sin(lat) * Math.Sin(lat));
        return new Vec3((n + heightKm) * Math.Cos(lat) * Math.Cos(lon),
            (n + heightKm) * Math.Cos(lat) * Math.Sin(lon), (n * (1 - e2) + heightKm) * Math.Sin(lat));
    }

    private static (double LatDeg, double LonDeg) Geodetic(Vec3 g) {
        double e2 = F * (2 - F), p = Math.Sqrt(g.X * g.X + g.Y * g.Y), lat = Math.Atan2(g.Z, p * (1 - e2));
        for (int i = 0; i < 5; i++) {
            double n = A / Math.Sqrt(1 - e2 * Math.Sin(lat) * Math.Sin(lat));
            lat = Math.Atan2(g.Z + e2 * n * Math.Sin(lat), p);
        }
        return (lat / Deg, Math.Atan2(g.Y, g.X) / Deg);
    }

    // ---- searching in time ----

    /// <summary>The moment between the two where <paramref name="f"/> is highest,
    /// to a millisecond (golden section).</summary>
    private static DateTime Highest(Func<DateTime, double> f, DateTime a, DateTime b) {
        const double g = 0.6180339887498949;
        double lo = 0, hi = (b - a).TotalSeconds;
        double x1 = hi - g * (hi - lo), x2 = lo + g * (hi - lo);
        double f1 = f(a.AddSeconds(x1)), f2 = f(a.AddSeconds(x2));
        while (hi - lo > 0.001) {
            if (f1 < f2) {
                lo = x1; x1 = x2; f1 = f2;
                x2 = lo + g * (hi - lo); f2 = f(a.AddSeconds(x2));
            } else {
                hi = x2; x2 = x1; f2 = f1;
                x1 = hi - g * (hi - lo); f1 = f(a.AddSeconds(x1));
            }
        }
        return a.AddSeconds((lo + hi) / 2);
    }

    /// <summary>From a moment where <paramref name="inside"/> holds, the last one
    /// in that direction where it still does, to a millisecond.</summary>
    private static DateTime Crossing(Func<DateTime, bool> inside, DateTime from, int direction) {
        double ok = 0, step = 0.25;
        while (step < 3600 && inside(from.AddSeconds(direction * (ok + step)))) { ok += step; step *= 1.5; }
        double bad = ok + step;
        while (bad - ok > 0.001) {
            double m = (ok + bad) / 2;
            if (inside(from.AddSeconds(direction * m))) ok = m; else bad = m;
        }
        return from.AddSeconds(direction * ok);
    }
}
