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
/// The two-body motion of a comet, and the change of its orbit by the planets.
/// Units are AU and days; times are Julian Dates of dynamical time, as in the
/// elements that JPL publishes.
/// </summary>
internal static class CometOrbit {
    private const double GaussK = 0.01720209895;
    private const double Mu = GaussK * GaussK;
    private const double Deg = Math.PI / 180;
    // Obliquity of the ecliptic at J2000 (IAU 1976), the frame of the elements.
    private const double Obliquity = 23.4392911 * Deg;
    private const double J2000 = 2451545.0;

    /// <summary>
    /// True anomaly (radians) and distance to the Sun, <paramref name="days"/>
    /// from perihelion, for any eccentricity.
    ///
    /// <para>Kepler's equation in universal variables (Bate, Mueller and White,
    /// "Fundamentals of Astrodynamics", chapter 4), started at perihelion:
    /// k·t = e·χ³·S(αχ²) + q·χ, with α = (1 - e)/q. One equation covers ellipses,
    /// parabolas and hyperbolas, which matters because most new comets sit within
    /// a few thousandths of e = 1. Its left side always grows with χ, so a
    /// bracketed Newton iteration can't miss the root.</para>
    /// </summary>
    public static (double Nu, double R) Solve(double q, double e, double days) {
        double alpha = (1 - e) / q;
        if (alpha > 0) {
            double period = 2 * Math.PI / (GaussK * Math.Pow(alpha, 1.5));
            days -= period * Math.Round(days / period);
        }
        double target = GaussK * Math.Abs(days);
        double F(double x) { var (_, s) = Stumpff(alpha * x * x); return e * x * x * x * s + q * x - target; }
        double lo = 0, hi = Math.Max(1e-6, Math.Cbrt(6 * target));
        while (F(hi) < 0) { lo = hi; hi *= 2; }
        double chi = hi;
        for (int i = 0; i < 200; i++) {
            double f = F(chi);
            if (f > 0) hi = chi; else lo = chi;
            var (c0, _) = Stumpff(alpha * chi * chi);
            double slope = chi * chi * c0 + q * (1 - alpha * chi * chi * c0);   // the distance to the Sun
            double next = chi - f / slope;
            if (!(next > lo && next < hi)) next = (lo + hi) / 2;
            if (Math.Abs(next - chi) <= 1e-15 * Math.Max(1, chi)) { chi = next; break; }
            chi = next;
        }
        var (c, sn) = Stumpff(alpha * chi * chi);
        double r = chi * chi * c + q * (1 - alpha * chi * chi * c);
        double x = q - chi * chi * c;                                            // f·q
        double y = (target - chi * chi * chi * sn) * Math.Sqrt((1 + e) / q);   // g·v
        return (Math.Atan2(days < 0 ? -y : y, x), r);
    }

    private static (double C, double S) Stumpff(double z) {
        if (Math.Abs(z) < 1e-3)
            return (1.0 / 2 - z / 24 + z * z / 720 - z * z * z / 40320, 1.0 / 6 - z / 120 + z * z / 5040 - z * z * z / 362880);
        if (z > 0) { double s = Math.Sqrt(z); return ((1 - Math.Cos(s)) / z, (s - Math.Sin(s)) / (s * s * s)); }
        double h = Math.Sqrt(-z);
        return ((Math.Cosh(h) - 1) / -z, (Math.Sinh(h) - h) / (h * h * h));
    }

    /// <summary>Heliocentric position and velocity, J2000 equatorial.</summary>
    public static StateVector StateAt(CometElements c, double jd) {
        var (nu, r) = Solve(c.Q, c.E, jd - PerihelionJd(c));
        double h = Math.Sqrt(Mu * c.Q * (1 + c.E));
        var (p, w) = Axes(c);
        double cos = Math.Cos(nu), sin = Math.Sin(nu), v = Mu / h;
        double[] pos = new double[3], vel = new double[3];
        for (int i = 0; i < 3; i++) {
            pos[i] = r * (cos * p[i] + sin * w[i]);
            vel[i] = v * (-sin * p[i] + (c.E + cos) * w[i]);
        }
        return new StateVector(pos[0], pos[1], pos[2], vel[0], vel[1], vel[2], AstroTime.FromTerrestrialTime(jd - J2000));
    }

    // Unit vectors towards perihelion and 90 degrees ahead of it, equatorial.
    private static (double[] P, double[] W) Axes(CometElements c) {
        double w = c.ArgPeriapsis * Deg, o = c.OmegaNode * Deg, i = c.I * Deg;
        double cw = Math.Cos(w), sw = Math.Sin(w), co = Math.Cos(o), so = Math.Sin(o), ci = Math.Cos(i), si = Math.Sin(i);
        return (Equatorial(co * cw - so * sw * ci, so * cw + co * sw * ci, sw * si),
                Equatorial(-co * sw - so * cw * ci, -so * sw + co * cw * ci, cw * si));
    }

    private static double[] Equatorial(double x, double y, double z) {
        double c = Math.Cos(Obliquity), s = Math.Sin(Obliquity);
        return [x, y * c - z * s, y * s + z * c];
    }

    public static double PerihelionJd(CometElements c)
        => (CometEphemerisService.ParsePerihelion(c.Tperi) - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays + J2000;

    public static string PerihelionText(double jd)
        => new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(jd - J2000)
            .ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The orbit that has this position and velocity, under the name and
    /// the magnitudes of <paramref name="like"/>. Null when it isn't one (a state
    /// with no angular momentum).</summary>
    public static CometElements? FromState(CometElements like, StateVector s, double jd) {
        double c = Math.Cos(Obliquity), sn = Math.Sin(Obliquity);
        double[] r = [s.x, s.y * c + s.z * sn, -s.y * sn + s.z * c];
        double[] v = [s.vx, s.vy * c + s.vz * sn, -s.vy * sn + s.vz * c];
        double[] h = Cross(r, v);
        double rr = Norm(r), hh = Norm(h);
        if (!(rr > 0) || !(hh > 0)) return null;
        double[] vh = Cross(v, h);
        double[] ev = [vh[0] / Mu - r[0] / rr, vh[1] / Mu - r[1] / rr, vh[2] / Mu - r[2] / rr];
        double e = Norm(ev), q = hh * hh / Mu / (1 + e);
        double inc = Math.Acos(Math.Clamp(h[2] / hh, -1, 1));
        double node = Math.Atan2(h[0], -h[1]);
        double[] n = [Math.Cos(node), Math.Sin(node), 0];
        double[] m = Cross(h, n);
        double peri = Math.Atan2(Dot(ev, m) / hh, Dot(ev, n));
        // e·cos and e·sin of the true anomaly.
        double nu = Math.Atan2(hh * Dot(r, v) / (Mu * rr), hh * hh / (Mu * rr) - 1);
        double since = SincePerihelion(q, e, nu);
        if (!double.IsFinite(since) || !double.IsFinite(q) || !double.IsFinite(peri)) return null;
        return new CometElements {
            Name = like.Name, H = like.H, N = like.N, Q = q, E = e, I = inc / Deg,
            OmegaNode = Turn(node / Deg), ArgPeriapsis = Turn(peri / Deg),
            Tperi = PerihelionText(jd - since), Epoch = jd
        };
    }

    /// <summary>Days from perihelion to a true anomaly.</summary>
    internal static double SincePerihelion(double q, double e, double nu) {
        double s = Math.Tan(nu / 2), lambda = (1 - e) / (1 + e);
        if (e < 0.98) {
            double E = 2 * Math.Atan(Math.Sqrt(lambda) * s);
            return (E - e * Math.Sin(E)) * Math.Pow(q / (1 - e), 1.5) / GaussK;
        }
        // Near e = 1 the closed forms subtract almost equal numbers, so add up
        // dt = r²/h·dν, with s = tan(ν/2) as the variable (Simpson's rule).
        const int steps = 2000;
        double f(double x) { double d = 1 + lambda * x * x; return (1 + x * x) / (d * d); }
        double sum = f(0) + f(s), dx = s / steps;
        for (int k = 1; k < steps; k++) sum += f(k * dx) * (k % 2 == 1 ? 4 : 2);
        return 2 * q * q / Math.Sqrt(Mu * q * (1 + e)) * sum * dx / 3;
    }

    /// <summary>
    /// The same comets with the orbits they have at <paramref name="jd"/>, after
    /// the pull of the planets since the epoch of each one. An orbit published
    /// years ago can be most of a degree off by now. Comets without an epoch are
    /// left as they are. The jets of gas of the comet itself aren't included.
    /// </summary>
    public static List<CometElements> BringTo(IReadOnlyList<CometElements> comets, double jd, CancellationToken ct = default) {
        const double step = 0.25;  // days: 4" of error in 4 years, and 1 day gave 7" in 3 weeks near the Sun
        // Only backwards in time from the epoch by a few days or forward: an
        // epoch in the future is left alone.
        var pending = new Queue<int>(Enumerable.Range(0, comets.Count)
            .Where(i => comets[i].Epoch is { } ep && ep < jd - 0.5 && jd - ep < 20 * 366)
            .OrderBy(i => comets[i].Epoch));
        var result = comets.ToList();
        var running = new List<int>();
        var states = Array.Empty<StateVector>();
        while (pending.Count > 0) {
            // Everything that starts at this epoch joins the ones already moving.
            double from = comets[pending.Peek()].Epoch!.Value;
            var next = states.ToList();
            while (pending.Count > 0 && Math.Abs(comets[pending.Peek()].Epoch!.Value - from) < 1e-6) {
                int i = pending.Dequeue();
                running.Add(i);
                next.Add(StateAt(comets[i], from));
            }
            double until = pending.Count > 0 ? comets[pending.Peek()].Epoch!.Value : jd;
            var start = AstroTime.FromTerrestrialTime(from - J2000);
            var sim = new GravitySimulator(Body.Sun, start, next.Select(s => new StateVector(s.x, s.y, s.z, s.vx, s.vy, s.vz, start)));
            states = next.ToArray();
            int steps = Math.Max(1, (int)Math.Ceiling((until - from) / step));
            for (int k = 1; k <= steps; k++) {
                ct.ThrowIfCancellationRequested();
                sim.Update(AstroTime.FromTerrestrialTime(from + (until - from) * k / steps - J2000), states);
            }
        }
        for (int k = 0; k < running.Count; k++)
            result[running[k]] = FromState(comets[running[k]], states[k], jd) ?? comets[running[k]];
        return result;
    }

    private static double Turn(double d) => (d % 360 + 360) % 360;
    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    private static double Norm(double[] a) => Math.Sqrt(Dot(a, a));
    private static double[] Cross(double[] a, double[] b)
        => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
}
