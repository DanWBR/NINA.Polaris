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

namespace NINA.Polaris.Services.Sky;

/// <summary>What the operator asked for.</summary>
/// <param name="Kind">"pass" or "transit".</param>
/// <param name="Utc">About when: the time in the list. The run finds the event
/// again with the orbit it has by then.</param>
/// <param name="Body">"Moon" or "Sun", for a transit.</param>
/// <param name="MoveMount">False: the operator points, Polaris only records.</param>
/// <param name="MarginSec">Recorded before and after the station is in the frame.</param>
public sealed record IssCaptureRequest(string Kind, DateTime Utc, string? Body, bool MoveMount,
    double ExposureSec, int? Gain, int Binning, int BitDepth, double MarginSec,
    bool SolarFilter = false, bool Force = false) {
    public bool IsTransit => string.Equals(Kind, "transit", StringComparison.OrdinalIgnoreCase);
    public bool OfSun => IsTransit && string.Equals(Body, "Sun", StringComparison.OrdinalIgnoreCase);
}

/// <summary>When each step happens, and where the telescope looks.</summary>
/// <param name="AimUtc">The station is in the middle of the frame.</param>
/// <param name="HoldUtc">The mount stops tracking, for a pass.</param>
/// <param name="PointUtc">The mount starts to move.</param>
public sealed record IssCapturePlan(DateTime AimUtc, double AltDeg, double AzDeg, double InFrameSec,
    DateTime StartUtc, DateTime StopUtc, DateTime HoldUtc, DateTime PointUtc, double SunAltDeg) {

    /// <summary>Time to solve and center before the mount has to stand still.</summary>
    public static readonly TimeSpan PointingTime = TimeSpan.FromMinutes(5);
    /// <summary>From the mount standing still to the first recorded frame: the
    /// camera starts to stream in it.</summary>
    public static readonly TimeSpan CameraTime = TimeSpan.FromSeconds(35);

    /// <summary>For a pass the telescope looks at the highest point, or as near
    /// to it as keeps the station in sunlight for the whole crossing.</summary>
    public static IssCapturePlan ForPass(SatellitePass pass, Func<DateTime, PassPoint> lookAt,
            double frameDiagonalDeg, double marginSec, double sunAltDeg) {
        double inFrame = pass.SpeedDegPerSec > 0 ? frameDiagonalDeg / pass.SpeedDegPerSec : 0;
        var half = TimeSpan.FromSeconds(inFrame / 2);
        DateTime first = pass.Start.Utc + half, last = pass.End.Utc - half;
        var aim = first > last ? pass.Start.Utc + (pass.End.Utc - pass.Start.Utc) / 2
            : pass.Highest.Utc < first ? first
            : pass.Highest.Utc > last ? last : pass.Highest.Utc;
        var at = lookAt(aim);
        return Around(aim, at.AltDeg, at.AzDeg, inFrame, marginSec, sunAltDeg);
    }

    public static IssCapturePlan ForTransit(SatelliteTransit t, double marginSec, double sunAltDeg) =>
        Around(t.Utc, t.AltDeg, t.AzDeg, t.DurationSec, marginSec, sunAltDeg);

    private static IssCapturePlan Around(DateTime aim, double alt, double az, double inFrame,
            double marginSec, double sunAlt) {
        var reach = TimeSpan.FromSeconds(inFrame / 2 + marginSec);
        var start = aim - reach;
        var hold = start - CameraTime;
        return new IssCapturePlan(aim, alt, az, inFrame, start, aim + reach, hold, hold - PointingTime, sunAlt);
    }

    /// <summary>The equatorial coordinates, of date, of a direction in the sky
    /// of the site: the reverse of <see cref="AltitudeService.RaDecToAltAz"/>.</summary>
    public static (double RaHours, double DecDeg) AltAzToRaDec(double altDeg, double azDeg,
            DateTime utc, double latDeg, double lonDeg) {
        const double d = Math.PI / 180;
        var (sa, ca) = Math.SinCos(altDeg * d);
        var (sz, cz) = Math.SinCos(azDeg * d);
        var (sp, cp) = Math.SinCos(latDeg * d);
        double dec = Math.Asin(Math.Clamp(sa * sp + ca * cp * cz, -1, 1));
        double ha = Math.Atan2(-sz * ca, sa * cp - ca * sp * cz) / d / 15;
        double ra = MeridianFlipService.ComputeLstHours(utc, lonDeg) - ha;
        return (((ra % 24) + 24) % 24, dec / d);
    }

    /// <summary>Corner to corner, in degrees; 0 when the rig lacks a number.</summary>
    public static double FrameDiagonalDeg(double sensorWidthMm, double sensorHeightMm, double focalLengthMm) =>
        focalLengthMm > 0 && sensorWidthMm > 0 && sensorHeightMm > 0
            ? 2 * Math.Atan(Math.Sqrt(sensorWidthMm * sensorWidthMm + sensorHeightMm * sensorHeightMm)
                / 2 / focalLengthMm) * 180 / Math.PI
            : 0;
}
