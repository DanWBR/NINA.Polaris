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

namespace NINA.Polaris.Services.Sky;

/// <summary>A vector in km (or km/s).</summary>
public readonly record struct Vec3(double X, double Y, double Z) {
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(double k, Vec3 a) => new(k * a.X, k * a.Y, k * a.Z);
    public double Dot(Vec3 b) => X * b.X + Y * b.Y + Z * b.Z;
    public double Length => Math.Sqrt(Dot(this));

    /// <summary>Angle to another vector, in radians.</summary>
    public double AngleTo(Vec3 b) {
        var cross = new Vec3(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
        return Math.Atan2(cross.Length, Dot(b));
    }

    /// <summary>Rotate the axes by <paramref name="angle"/> around Z.</summary>
    public Vec3 AxesTurnedZ(double angle) {
        var (s, c) = Math.SinCos(angle);
        return new Vec3(c * X + s * Y, -s * X + c * Y, Z);
    }
}

/// <summary>
/// Where a satellite in a low orbit is, from its TLE: the near-Earth part of
/// SGP4, the model the elements are made for. It follows Vallado's reference
/// code (Vallado, Crawford, Hujsak, Kelso, "Revisiting Spacetrack Report #3",
/// AIAA 2006-6753) with the WGS-72 constants, and keeps its names. Orbits of
/// 225 minutes or more need the deep-space part and are refused.
/// </summary>
public sealed class Sgp4 {
    private const double Mu = 398600.8, EarthRadiusKm = 6378.135;
    private const double J2 = 0.001082616, J3 = -0.00000253881, J4 = -0.00000165597;
    private const double J3OJ2 = J3 / J2;
    private const double TwoPi = 2 * Math.PI, X2O3 = 2.0 / 3.0;
    private static readonly double Xke = 60.0 / Math.Sqrt(EarthRadiusKm * EarthRadiusKm * EarthRadiusKm / Mu);

    // Elements at the epoch: radians, radians per minute.
    private readonly double _bstar, _inclo, _nodeo, _ecco, _argpo, _mo, _no;
    // Derived once.
    private readonly bool _simple;
    private readonly double _con41, _x1mth2, _x7thm1, _eta, _cc1, _cc4, _cc5, _d2, _d3, _d4;
    private readonly double _mdot, _argpdot, _nodedot, _omgcof, _xmcof, _nodecf;
    private readonly double _t2cof, _t3cof, _t4cof, _t5cof, _xlcof, _aycof, _delmo, _sinmao;

    public DateTime EpochUtc { get; }

    public Sgp4(string line1, string line2) {
        EpochUtc = SatelliteTleService.EpochOf(line1);
        _bstar = double.Parse(line1.AsSpan(53, 6), NumberStyles.Float, CultureInfo.InvariantCulture) * 1e-5
                 * Math.Pow(10, int.Parse(line1.AsSpan(59, 2), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture));
        const double rad = Math.PI / 180;
        _inclo = Field(line2, 8, 8) * rad;
        _nodeo = Field(line2, 17, 8) * rad;
        _ecco = double.Parse("0." + line2.Substring(26, 7).Trim(), CultureInfo.InvariantCulture);
        _argpo = Field(line2, 34, 8) * rad;
        _mo = Field(line2, 43, 8) * rad;
        var noKozai = Field(line2, 52, 11) * TwoPi / 1440.0;

        // initl: recover the original mean motion
        double eccsq = _ecco * _ecco, omeosq = 1 - eccsq, rteosq = Math.Sqrt(omeosq);
        double cosio = Math.Cos(_inclo), cosio2 = cosio * cosio, sinio = Math.Sin(_inclo);
        double ak = Math.Pow(Xke / noKozai, X2O3);
        double d1 = 0.75 * J2 * (3 * cosio2 - 1) / (rteosq * omeosq);
        double del = d1 / (ak * ak);
        double adel = ak * (1 - del * del - del * (1.0 / 3.0 + 134 * del * del / 81));
        del = d1 / (adel * adel);
        _no = noKozai / (1 + del);
        if (TwoPi / _no >= 225)
            throw new NotSupportedException("This orbit needs the deep-space model (period of 225 minutes or more).");
        double ao = Math.Pow(Xke / _no, X2O3), po = ao * omeosq, posq = po * po;
        double con42 = 1 - 5 * cosio2;
        _con41 = -con42 - cosio2 - cosio2;
        double rp = ao * (1 - _ecco);

        // sgp4init
        _simple = rp < 220 / EarthRadiusKm + 1;
        double sfour = 78 / EarthRadiusKm + 1;
        double qzms24 = Math.Pow((120 - 78) / EarthRadiusKm, 4);
        double perige = (rp - 1) * EarthRadiusKm;
        if (perige < 156) {
            sfour = perige < 98 ? 20 : perige - 78;
            qzms24 = Math.Pow((120 - sfour) / EarthRadiusKm, 4);
            sfour = sfour / EarthRadiusKm + 1;
        }
        double pinvsq = 1 / posq, tsi = 1 / (ao - sfour);
        _eta = ao * _ecco * tsi;
        double etasq = _eta * _eta, eeta = _ecco * _eta, psisq = Math.Abs(1 - etasq);
        double coef = qzms24 * Math.Pow(tsi, 4), coef1 = coef / Math.Pow(psisq, 3.5);
        double cc2 = coef1 * _no * (ao * (1 + 1.5 * etasq + eeta * (4 + etasq))
            + 0.375 * J2 * tsi / psisq * _con41 * (8 + 3 * etasq * (8 + etasq)));
        _cc1 = _bstar * cc2;
        double cc3 = _ecco > 1e-4 ? -2 * coef * tsi * J3OJ2 * _no * sinio / _ecco : 0;
        _x1mth2 = 1 - cosio2;
        _cc4 = 2 * _no * coef1 * ao * omeosq * (_eta * (2 + 0.5 * etasq) + _ecco * (0.5 + 2 * etasq)
            - J2 * tsi / (ao * psisq) * (-3 * _con41 * (1 - 2 * eeta + etasq * (1.5 - 0.5 * eeta))
            + 0.75 * _x1mth2 * (2 * etasq - eeta * (1 + etasq)) * Math.Cos(2 * _argpo)));
        _cc5 = 2 * coef1 * ao * omeosq * (1 + 2.75 * (etasq + eeta) + eeta * etasq);
        double cosio4 = cosio2 * cosio2;
        double temp1 = 1.5 * J2 * pinvsq * _no;
        double temp2 = 0.5 * temp1 * J2 * pinvsq;
        double temp3 = -0.46875 * J4 * pinvsq * pinvsq * _no;
        _mdot = _no + 0.5 * temp1 * rteosq * _con41 + 0.0625 * temp2 * rteosq * (13 - 78 * cosio2 + 137 * cosio4);
        _argpdot = -0.5 * temp1 * con42 + 0.0625 * temp2 * (7 - 114 * cosio2 + 395 * cosio4)
            + temp3 * (3 - 36 * cosio2 + 49 * cosio4);
        double xhdot1 = -temp1 * cosio;
        _nodedot = xhdot1 + (0.5 * temp2 * (4 - 19 * cosio2) + 2 * temp3 * (3 - 7 * cosio2)) * cosio;
        _omgcof = _bstar * cc3 * Math.Cos(_argpo);
        _xmcof = _ecco > 1e-4 ? -X2O3 * coef * _bstar / eeta : 0;
        _nodecf = 3.5 * omeosq * xhdot1 * _cc1;
        _t2cof = 1.5 * _cc1;
        double onePlusCos = Math.Abs(cosio + 1) > 1.5e-12 ? 1 + cosio : 1.5e-12;
        _xlcof = -0.25 * J3OJ2 * sinio * (3 + 5 * cosio) / onePlusCos;
        _aycof = -0.5 * J3OJ2 * sinio;
        double delmotemp = 1 + _eta * Math.Cos(_mo);
        _delmo = delmotemp * delmotemp * delmotemp;
        _sinmao = Math.Sin(_mo);
        _x7thm1 = 7 * cosio2 - 1;
        if (!_simple) {
            double cc1sq = _cc1 * _cc1;
            _d2 = 4 * ao * tsi * cc1sq;
            double temp = _d2 * tsi * _cc1 / 3;
            _d3 = (17 * ao + sfour) * temp;
            _d4 = 0.5 * temp * ao * tsi * (221 * ao + 31 * sfour) * _cc1;
            _t3cof = _d2 + 2 * cc1sq;
            _t4cof = 0.25 * (3 * _d3 + _cc1 * (12 * _d2 + 10 * cc1sq));
            _t5cof = 0.2 * (3 * _d4 + 12 * _cc1 * _d3 + 6 * _d2 * _d2 + 15 * cc1sq * (2 * _d2 + cc1sq));
        }
    }

    private static double Field(string line, int start, int length) =>
        double.Parse(line.AsSpan(start, length).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Position in km in the TEME frame (true equator, mean equinox of
    /// date).</summary>
    public Vec3 PositionAt(DateTime utc) => At((utc - EpochUtc).TotalMinutes).Position;

    /// <summary>Position (km) and velocity (km/s) in TEME, <paramref name="t"/>
    /// minutes after the epoch.</summary>
    public (Vec3 Position, Vec3 Velocity) At(double t) {
        // secular gravity and drag
        double xmdf = _mo + _mdot * t, argpdf = _argpo + _argpdot * t, nodedf = _nodeo + _nodedot * t;
        double argpm = argpdf, mm = xmdf, t2 = t * t, nodem = nodedf + _nodecf * t2;
        double tempa = 1 - _cc1 * t, tempe = _bstar * _cc4 * t, templ = _t2cof * t2;
        if (!_simple) {
            double delmtemp = 1 + _eta * Math.Cos(xmdf);
            double temp0 = _omgcof * t + _xmcof * (delmtemp * delmtemp * delmtemp - _delmo);
            mm = xmdf + temp0;
            argpm = argpdf - temp0;
            double t3 = t2 * t, t4 = t3 * t;
            tempa -= _d2 * t2 + _d3 * t3 + _d4 * t4;
            tempe += _bstar * _cc5 * (Math.Sin(mm) - _sinmao);
            templ += _t3cof * t3 + t4 * (_t4cof + t * _t5cof);
        }
        double am = Math.Pow(Xke / _no, X2O3) * tempa * tempa;
        double nm = Xke / Math.Pow(am, 1.5);
        double em = _ecco - tempe;
        if (em >= 1 || em < -0.001 || !(am > 0)) throw Decayed();
        if (em < 1e-6) em = 1e-6;
        mm += _no * templ;
        double xlm = (mm + argpm + nodem) % TwoPi;
        nodem %= TwoPi;
        argpm %= TwoPi;
        mm = (xlm - argpm - nodem) % TwoPi;

        // long-period terms, then Kepler's equation
        double axnl = em * Math.Cos(argpm);
        double temp = 1 / (am * (1 - em * em));
        double aynl = em * Math.Sin(argpm) + temp * _aycof;
        double xl = mm + argpm + nodem + temp * _xlcof * axnl;
        double u = (xl - nodem) % TwoPi, eo1 = u, tem5 = 9999.9, sineo1 = 0, coseo1 = 0;
        for (int k = 1; Math.Abs(tem5) >= 1e-12 && k <= 10; k++) {
            (sineo1, coseo1) = Math.SinCos(eo1);
            tem5 = 1 - coseo1 * axnl - sineo1 * aynl;
            tem5 = (u - aynl * coseo1 + axnl * sineo1 - eo1) / tem5;
            if (Math.Abs(tem5) >= 0.95) tem5 = tem5 > 0 ? 0.95 : -0.95;
            eo1 += tem5;
        }

        // short-period terms
        double ecose = axnl * coseo1 + aynl * sineo1, esine = axnl * sineo1 - aynl * coseo1;
        double el2 = axnl * axnl + aynl * aynl, pl = am * (1 - el2);
        if (pl < 0) throw Decayed();
        double rl = am * (1 - ecose), rdotl = Math.Sqrt(am) * esine / rl, rvdotl = Math.Sqrt(pl) / rl;
        double betal = Math.Sqrt(1 - el2);
        temp = esine / (1 + betal);
        double sinu = am / rl * (sineo1 - aynl - axnl * temp), cosu = am / rl * (coseo1 - axnl + aynl * temp);
        double su = Math.Atan2(sinu, cosu), sin2u = (cosu + cosu) * sinu, cos2u = 1 - 2 * sinu * sinu;
        temp = 1 / pl;
        double temp1 = 0.5 * J2 * temp, temp2 = temp1 * temp;
        double cosip = Math.Cos(_inclo), sinip = Math.Sin(_inclo);
        double mrt = rl * (1 - 1.5 * temp2 * betal * _con41) + 0.5 * temp1 * _x1mth2 * cos2u;
        if (mrt < 1) throw Decayed();
        su -= 0.25 * temp2 * _x7thm1 * sin2u;
        double xnode = nodem + 1.5 * temp2 * cosip * sin2u;
        double xinc = _inclo + 1.5 * temp2 * cosip * sinip * cos2u;
        double mvt = rdotl - nm * temp1 * _x1mth2 * sin2u / Xke;
        double rvdot = rvdotl + nm * temp1 * (_x1mth2 * cos2u + 1.5 * _con41) / Xke;

        var (sinsu, cossu) = Math.SinCos(su);
        var (snod, cnod) = Math.SinCos(xnode);
        var (sini, cosi) = Math.SinCos(xinc);
        double xmx = -snod * cosi, xmy = cnod * cosi;
        var uv = new Vec3(xmx * sinsu + cnod * cossu, xmy * sinsu + snod * cossu, sini * sinsu);
        var vv = new Vec3(xmx * cossu - cnod * sinsu, xmy * cossu - snod * sinsu, sini * cossu);
        double kms = EarthRadiusKm * Xke / 60;
        return ((mrt * EarthRadiusKm) * uv, kms * (mvt * uv + rvdot * vv));
    }

    private static InvalidOperationException Decayed() =>
        new("The orbit is too old: it can't be followed to this date.");

    /// <summary>Greenwich mean sidereal time in radians (IAU 1982), which turns
    /// TEME into Earth-fixed axes.</summary>
    public static double Gmst(DateTime utc) {
        double days = (utc - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays;
        double t = days / 36525;
        double sec = 67310.54841 + (876600.0 * 3600 + 8640184.812866) * t + 0.093104 * t * t - 6.2e-6 * t * t * t;
        double g = sec % 86400 / 86400 * TwoPi;
        return g < 0 ? g + TwoPi : g;
    }
}
