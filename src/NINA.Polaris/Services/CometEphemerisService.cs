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

using System.Text.Json;
using System.Text.Json.Serialization;
using CosineKitty;

namespace NINA.Polaris.Services;

/// <summary>
/// Computes the astrometric J2000 RA/Dec (what a star catalogue and a plate
/// solve use), the motion and the estimated magnitude of comets via Keplerian
/// propagation of their osculating orbital elements. The elements come from the
/// JPL Small-Body Database (see <see cref="CometElementsUpdater"/>), or from the
/// snapshot in wwwroot/data/comets.json on a host that never had internet, and
/// are brought to today with the pull of the planets (see
/// <see cref="CometOrbit.BringTo"/>).
///
/// Checked against JPL Horizons for 2026-12-31 (CometEphemerisServiceTests):
/// within 1 arcsecond with elements of the same year or the year before, 4" with
/// elements of 2018 and 2022, 14" with elements of 2015. The motion over 8 hours
/// agrees within 0.1".
///
/// Limitations:
///   - The push of the comet's own gas isn't modelled, so the error grows with
///     the age of the elements
///   - The magnitude is m = M1 + 5·log10(Δ) + K1·log10(r); K1 varies wildly
///     between apparitions, so estimates can be off by ±2 magnitudes
///
/// Heliocentric → geocentric conversion uses AstronomyEngine to get
/// Earth's accurate heliocentric position.
/// </summary>
public class CometEphemerisService {
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    // Mean obliquity of the ecliptic at J2000 (deg). Good enough for the
    // planning use case, full precession costs more code than it saves
    // for a 1-arcmin-target ephemeris.
    private const double ObliquityDeg = 23.4392911;

    private readonly IWebHostEnvironment _env;
    private readonly ILogger<CometEphemerisService> _logger;
    private readonly string _overridePath;
    private readonly object _gate = new();
    private List<CometElements> _comets = new();
    // As downloaded or bundled; _comets is these brought to today.
    private List<CometElements> _published = new();

    /// <summary>Where the working set came from: "bundled" or "jpl".</summary>
    public string Source { get; private set; } = "bundled";

    /// <summary>When the downloaded set was fetched. Null while running on the
    /// bundled snapshot, which is what the UI needs to say "these elements are
    /// from the install, not from tonight".</summary>
    public DateTime? FetchedAtUtc { get; private set; }

    public CometEphemerisService(IWebHostEnvironment env, IConfiguration config,
                                 ILogger<CometEphemerisService> logger) {
        _env = env;
        _logger = logger;
        // A downloaded set cannot live beside the bundled one: wwwroot sits
        // under /opt/polaris owned by root, and a package update overwrites it.
        _overridePath = config.GetValue("Sky:CometElementsPath",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NINA.Polaris", "comets.json"))!;
        LoadComets();
        _ = Task.Run(() => BringToDate(DateTime.UtcNow));
    }

    /// <summary>Bring the orbits to <paramref name="utc"/>. It takes seconds, so it
    /// runs in the background, and once a day is enough.</summary>
    internal void BringToDate(DateTime utc) {
        List<CometElements> published;
        lock (_gate) published = _published;
        try {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var now = CometOrbit.BringTo(published, new AstroTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).tt + 2451545.0);
            lock (_gate) {
                if (!ReferenceEquals(published, _published)) return;   // a newer set came in
                _comets = now;
            }
            _logger.LogInformation("Brought {Count} comet orbits to {Utc:u} in {Ms} ms", now.Count, utc, watch.ElapsedMilliseconds);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Could not bring the comet orbits to date; using them as published");
        }
    }

    public IReadOnlyList<CometElements> AllComets { get { lock (_gate) return _comets; } }

    /// <summary>Install a freshly downloaded set and persist it, so the next
    /// start uses it without another download.
    ///
    /// An empty set is refused. A refresh that returned nothing (rate limit, a
    /// changed response shape, a captive portal answering 200 with HTML) must
    /// never be allowed to leave the operator with fewer comets than the
    /// bundled file already gave them.</summary>
    public void ReplaceElements(IReadOnlyList<CometElements> fresh, string source, DateTime fetchedUtc) {
        if (fresh == null || fresh.Count == 0)
            throw new ArgumentException("Refusing to install an empty comet set.", nameof(fresh));

        var file = new CometsFile { Comets = fresh.ToList() };
        var json = JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true });
        Directory.CreateDirectory(Path.GetDirectoryName(_overridePath)!);
        // Write then move: a crash mid-write must not leave a truncated file
        // that the next start refuses to parse.
        var tmp = _overridePath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _overridePath, overwrite: true);
        File.SetLastWriteTimeUtc(_overridePath, fetchedUtc);

        lock (_gate) {
            _comets = _published = file.Comets;
            Source = source;
            FetchedAtUtc = fetchedUtc;
        }
        _ = Task.Run(() => BringToDate(DateTime.UtcNow));
        _logger.LogInformation("Installed {Count} comet elements from {Source}", fresh.Count, source);
    }

    private void LoadComets() {
        // Downloaded set wins; the bundled snapshot is the floor so the SKY tab
        // is never empty on a host that has never seen the internet.
        if (TryLoadFrom(_overridePath, "jpl", File.Exists(_overridePath)
                ? File.GetLastWriteTimeUtc(_overridePath) : null)) return;

        var bundled = Path.Combine(_env.WebRootPath ?? "wwwroot", "data", "comets.json");
        if (!TryLoadFrom(bundled, "bundled", null))
            _logger.LogWarning("No comet elements found (tried {A} and {B}); "
                + "CometEphemerisService starts empty", _overridePath, bundled);
    }

    private bool TryLoadFrom(string path, string source, DateTime? fetchedUtc) {
        if (!File.Exists(path)) return false;
        try {
            var doc = JsonSerializer.Deserialize<CometsFile>(File.ReadAllText(path));
            var list = doc?.Comets;
            if (list == null || list.Count == 0) return false;
            lock (_gate) {
                _comets = _published = list;
                Source = source;
                FetchedAtUtc = fetchedUtc;
            }
            _logger.LogInformation("Loaded {Count} comet elements from {Path} ({Source})",
                list.Count, path, source);
            return true;
        } catch (Exception ex) {
            // A corrupt override must fall through to the bundled file rather
            // than take the catalogue down with it.
            _logger.LogError(ex, "Failed to load comet elements at {Path}", path);
            return false;
        }
    }

    /// <summary>True anomaly (radians) and distance to the Sun, for any
    /// eccentricity. See <see cref="CometOrbit.Solve"/>.</summary>
    internal static (double nu, double r) SolveOrbit(double q, double e, double daysFromPerihelion)
        => CometOrbit.Solve(q, e, daysFromPerihelion);

    // Light travels this many AU in a day.
    private const double AuPerDay = 173.144632674;

    /// <summary>
    /// Astrometric J2000 position + estimated magnitude for the given comet at
    /// the given UTC instant, from <paramref name="site"/> or, without one, from
    /// the centre of the Earth. The site matters when a comet is close: at 0.5 AU
    /// it shifts it by up to 18", and that shift changes through the night.
    /// </summary>
    public CometPosition Compute(CometElements c, DateTime utc, CometSite? site = null) {
        var time = new AstroTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        // Days of dynamical time from perihelion, the scale of the elements.
        double sincePerihelion = time.tt + 2451545.0 - ToJulianDate(ParsePerihelion(c.Tperi));

        // Where the observer is, heliocentric J2000 ecliptic.
        var earth = Astronomy.HelioVector(Body.Earth, time);
        double ox = earth.x, oy = earth.y, oz = earth.z;
        if (site is { } s) {
            var o = Astronomy.ObserverVector(time, new Observer(s.LatitudeDeg, s.LongitudeDeg, s.ElevationM), EquatorEpoch.J2000);
            ox += o.x; oy += o.y; oz += o.z;
        }
        var (xeE, yeE, zeE) = EquatorialToEcliptic(ox, oy, oz);

        // What is seen now left the comet some minutes ago, 8.3 per AU: solve for
        // the position it had then.
        double xEcl = 0, yEcl = 0, zEcl = 0, r = 0, delta = 0;
        for (var i = 0; i < 4; i++) {
            (xEcl, yEcl, zEcl, r) = Heliocentric(c, sincePerihelion - delta / AuPerDay);
            double dx = xEcl - xeE, dy = yEcl - yeE, dz = zEcl - zeE;
            delta = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        var (xEq, yEq, zEq) = EclipticToEquatorial(xEcl - xeE, yEcl - yeE, zEcl - zeE);
        var ra = Math.Atan2(yEq, xEq) * RadToDeg / 15.0;       // hours
        if (ra < 0) ra += 24;
        var dec = Math.Asin(Math.Clamp(zEq / Math.Sqrt(xEq * xEq + yEq * yEq + zEq * zEq), -1, 1)) * RadToDeg;

        return new CometPosition(
            RaHours:         ra,
            DecDeg:          dec,
            HelioDistanceAu: r,
            GeoDistanceAu:   delta,
            EstimatedMagnitude: c.H + 5 * Math.Log10(delta) + c.N * Math.Log10(r));
    }

    /// <summary>The perihelion of the elements, dynamical time. Files written
    /// before 2026-12-30 have the day only.</summary>
    internal static DateTime ParsePerihelion(string text)
        => DateTime.SpecifyKind(DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

    /// <summary>Heliocentric J2000 ecliptic position in AU, and the distance to
    /// the Sun.</summary>
    private static (double X, double Y, double Z, double R) Heliocentric(CometElements c, double daysFromPerihelion) {
        // 2-4) True anomaly + heliocentric distance, by orbit class.
        var (nu, r) = SolveOrbit(c.Q, c.E, daysFromPerihelion);

        // 5) Position in the orbital plane (perifocal frame).
        var xPeri = r * Math.Cos(nu);
        var yPeri = r * Math.Sin(nu);

        // 6) Rotate perifocal → heliocentric ecliptic via ω, i, Ω.
        var w = c.ArgPeriapsis * DegToRad;
        var O = c.OmegaNode    * DegToRad;
        var I = c.I            * DegToRad;
        var cosW = Math.Cos(w); var sinW = Math.Sin(w);
        var cosO = Math.Cos(O); var sinO = Math.Sin(O);
        var cosI = Math.Cos(I); var sinI = Math.Sin(I);

        var xEcl = (cosO * cosW - sinO * sinW * cosI) * xPeri + (-cosO * sinW - sinO * cosW * cosI) * yPeri;
        var yEcl = (sinO * cosW + cosO * sinW * cosI) * xPeri + (-sinO * sinW + cosO * cosW * cosI) * yPeri;
        var zEcl = (sinW * sinI)                       * xPeri + ( cosW * sinI)                      * yPeri;

        return (xEcl, yEcl, zEcl, r);
    }

    /// <summary>How fast the comet moves on the sky, in arcseconds per minute,
    /// and towards where (degrees from north through east).</summary>
    public (double ArcsecPerMinute, double PositionAngleDeg) Motion(CometElements c, DateTime utc, CometSite? site = null) {
        const double minutes = 10;
        var a = Compute(c, utc.AddMinutes(-minutes / 2), site);
        var b = Compute(c, utc.AddMinutes(minutes / 2), site);
        double dRa = (b.RaHours - a.RaHours) * 15;
        if (dRa > 180) dRa -= 360; else if (dRa < -180) dRa += 360;
        double east = dRa * 3600 * Math.Cos((a.DecDeg + b.DecDeg) / 2 * DegToRad);
        double north = (b.DecDeg - a.DecDeg) * 3600;
        double pa = Math.Atan2(east, north) * RadToDeg;
        return (Math.Sqrt(east * east + north * north) / minutes, pa < 0 ? pa + 360 : pa);
    }

    /// <summary>
    /// Comets that <paramref name="query"/> names, best match first: a whole
    /// designation ("C/2026 X2", "2026 X2", "161P"), then a name or the start of
    /// one, from 3 letters ("Lemmon", "Hartley").
    /// </summary>
    public IReadOnlyList<CometElements> Find(string? query, int limit = 10) {
        var q = Key(query);
        if (q.Length < 2) return [];
        var found = new List<(int Rank, CometElements Comet)>();
        foreach (var c in AllComets) {
            var (designations, names) = Parts(c.Name);
            if (q == Key(c.Name) || designations.Contains(q)) found.Add((0, c));
            else if (q.Length >= 3 && !q.Any(char.IsDigit)) {
                if (names.Contains(q)) found.Add((1, c));
                else if (names.Any(n => n.StartsWith(q, StringComparison.Ordinal))) found.Add((2, c));
            }
        }
        return found.OrderBy(f => f.Rank).ThenBy(f => f.Comet.Name, StringComparer.Ordinal)
                    .Select(f => f.Comet).Take(limit).ToList();
    }

    private static string Key(string? s)
        => new((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    // "C/2026 X2 (Liao-Gao)" -> C2026X2, 2026X2 and LIAOGAO, LIAO, GAO;
    // "161P/Hartley-IRAS" -> 161P and HARTLEYIRAS, HARTLEY, IRAS.
    private static (HashSet<string> Designations, HashSet<string> Names) Parts(string name) {
        var designations = new HashSet<string>();
        string discoverer = "";
        int open = name.IndexOf('(');
        if (open >= 0) {
            discoverer = name[(open + 1)..].TrimEnd(')', ' ');
            var d = name[..open].Trim();
            designations.Add(Key(d));
            int slash = d.IndexOf('/');
            if (slash >= 0) designations.Add(Key(d[(slash + 1)..]));
        } else if (name.IndexOf('/') is var s and > 0) {
            designations.Add(Key(name[..s]));
            discoverer = name[(s + 1)..];
        }
        var names = new HashSet<string> { Key(discoverer) };
        foreach (var part in discoverer.Split(' ', '-')) if (Key(part).Length >= 3) names.Add(Key(part));
        names.Remove("");
        return (designations, names);
    }

    /// <summary>The working set in the Minor Planet Center's comet format, which
    /// is what the sky map reads (columns as in CometEls.txt).</summary>
    public string ToMpcFormat(DateTime utc) {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var text = new System.Text.StringBuilder();
        foreach (var c in AllComets) {
            // The map draws a comet where it is, and it is seen where it was when
            // the light left it. A perihelion later by that time makes up for it.
            var t = ParsePerihelion(c.Tperi).AddDays(Compute(c, utc).GeoDistanceAu / AuPerDay);
            // "161P/Hartley-IRAS" has a number, "C/2026 X2 (Liao-Gao)" doesn't.
            var digits = new string(c.Name.TakeWhile(char.IsDigit).ToArray());
            char type = c.Name.Length > digits.Length ? c.Name[digits.Length] : 'C';
            string head = (digits.Length is > 0 and <= 4 ? digits.PadLeft(4, '0') : "    ") + type;
            text.Append(head.PadRight(14))
                .Append(string.Format(inv, "{0:0000} {1:00} {2,7:00.0000} {3,9:0.000000} {4,9:0.000000}  {5,8:0.0000}  {6,8:0.0000}  {7,8:0.0000}  {8:yyyyMMdd}  {9,4:0.0} {10,4:0.0}  {11,-56} JPL",
                    t.Year, t.Month, t.Day + t.TimeOfDay.TotalDays, c.Q, c.E, c.ArgPeriapsis, c.OmegaNode, c.I, utc,
                    c.H, c.N / 2.5, c.Name))
                .Append('\n');
        }
        return text.ToString();
    }

    // ----- Helpers -----

    private static double ToJulianDate(DateTime utc) {
        // Standard formula. Works for any modern Gregorian date.
        return (utc - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays + 2451545.0;
    }

    private static (double x, double y, double z) EclipticToEquatorial(double x, double y, double z) {
        var eps = ObliquityDeg * DegToRad;
        var cos = Math.Cos(eps); var sin = Math.Sin(eps);
        return (x, y * cos - z * sin, y * sin + z * cos);
    }

    private static (double x, double y, double z) EquatorialToEcliptic(double x, double y, double z) {
        var eps = ObliquityDeg * DegToRad;
        var cos = Math.Cos(eps); var sin = Math.Sin(eps);
        return (x, y * cos + z * sin, -y * sin + z * cos);
    }
}

public class CometElements {
    [JsonPropertyName("name")]           public string Name           { get; set; } = "";
    [JsonPropertyName("tperi")]          public string Tperi          { get; set; } = "";
    /// <summary>Julian Date these elements are for. Null in files written before
    /// 2026-12-30.</summary>
    [JsonPropertyName("epoch")]          public double? Epoch         { get; set; }
    [JsonPropertyName("q")]              public double Q              { get; set; }
    [JsonPropertyName("e")]              public double E              { get; set; }
    [JsonPropertyName("i")]              public double I              { get; set; }
    [JsonPropertyName("omega_node")]     public double OmegaNode      { get; set; }
    [JsonPropertyName("arg_periapsis")]  public double ArgPeriapsis   { get; set; }
    [JsonPropertyName("h")]              public double H              { get; set; }
    /// <summary>K1: magnitudes per factor of ten in distance from the Sun.</summary>
    [JsonPropertyName("n")]              public double N              { get; set; } = 10.0;
}

internal class CometsFile {
    [JsonPropertyName("comets")] public List<CometElements> Comets { get; set; } = new();
}

/// <summary>Where the observer is: degrees north and east, metres.</summary>
public readonly record struct CometSite(double LatitudeDeg, double LongitudeDeg, double ElevationM);

public record CometPosition(
    double RaHours,
    double DecDeg,
    double HelioDistanceAu,
    double GeoDistanceAu,
    double EstimatedMagnitude);