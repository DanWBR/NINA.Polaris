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

using NINA.Image.FileFormat.FITS;

namespace NINA.Polaris.Services;

/// <summary>The comets inside the frame that the main camera takes now, for
/// stacking on one in LIVE.</summary>
public sealed class CometFieldService {
    /// <summary>Without a mount, the last plate solve says where the camera
    /// points, for this long.</summary>
    private static readonly TimeSpan SolveIsRecent = TimeSpan.FromHours(1);

    private readonly CometEphemerisService _comets;
    private readonly EquipmentManager _equipment;
    private readonly ProfileService _profiles;
    private readonly PlateSolveService _solver;

    public CometFieldService(CometEphemerisService comets, EquipmentManager equipment, ProfileService profiles, PlateSolveService solver) {
        _comets = comets;
        _equipment = equipment;
        _profiles = profiles;
        _solver = solver;
    }

    /// <summary>Nearest to the center first. Null when it isn't known where the
    /// camera points or how much sky it shows.</summary>
    public IReadOnlyList<CometInField>? InFrame(DateTime utc) {
        if (Frame() is not { } f) return null;
        return Near(_comets, f.Ra, f.Dec, f.Radius, utc, CometStackTracker.SiteOf(_profiles), f.Wcs);
    }

    /// <summary>
    /// The comets up to <paramref name="radiusDeg"/> from a position in degrees,
    /// nearest first. With a <paramref name="wcs"/>, only the ones inside its
    /// image.
    /// </summary>
    internal static List<CometInField> Near(CometEphemerisService comets, double ra, double dec, double radiusDeg,
            DateTime utc, CometSite? site, (WcsInfo Map, int Width, int Height)? wcs = null) {
        const double deg = Math.PI / 180;
        return comets.AllComets.Select(c => (Comet: c, At: comets.Compute(c, utc, site))).Select(x => {
            double cos = Math.Sin(dec * deg) * Math.Sin(x.At.DecDeg * deg)
                       + Math.Cos(dec * deg) * Math.Cos(x.At.DecDeg * deg) * Math.Cos((x.At.RaHours * 15 - ra) * deg);
            return (x.Comet, x.At, Away: Math.Acos(Math.Clamp(cos, -1, 1)) / deg);
        }).Where(x => x.Away <= radiusDeg && (wcs is not { } w || Inside(w, x.At.RaHours * 15, x.At.DecDeg))).OrderBy(x => x.Away)
          .Select(x => new CometInField(x.Comet.Name, Math.Round(x.At.EstimatedMagnitude, 1),
              Math.Round(comets.Motion(x.Comet, utc, site).ArcsecPerMinute, 2), Math.Round(x.Away, 2))).ToList();
    }

    private static bool Inside((WcsInfo Map, int Width, int Height) w, double ra, double dec) {
        var (x, y) = w.Map.RaDecToPixel(ra, dec);
        return x >= 1 && y >= 1 && x <= w.Width && y <= w.Height;
    }

    // Where the camera points, in degrees, and how far its corners are. After a
    // plate solve the orientation is known too, and with it the exact frame.
    // Before one, a comet just past an edge can't be told from one in a corner.
    private (double Ra, double Dec, double Radius, (WcsInfo, int, int)? Wcs)? Frame() {
        var scope = _equipment.Telescope is { IsConnected: true } t ? t : null;
        double ra, dec;
        if (scope != null) {
            if (scope.IsSlewing || !double.IsFinite(scope.RightAscension) || !double.IsFinite(scope.Declination)) return null;
            (ra, dec) = (scope.RightAscension, scope.Declination);
            if (_solver.CaptureCalibration is { } solved && CaptureWcsContext.FullFrame(_equipment, _profiles) is { } now
                    && solved.ForFrame(now, ra, dec) is { } map) {
                double scale = Math.Sqrt(Math.Abs(map.CD11 * map.CD22 - map.CD12 * map.CD21));
                return (ra * 15, dec, Diagonal(now.Width, now.Height) / 2 * scale * 1.01, (map, now.Width, now.Height));
            }
        } else {
            if (_solver.LastSuccessfulSolve is not { } last || DateTime.UtcNow - last.WhenUtc > SolveIsRecent) return null;
            (ra, dec) = (last.RaHours, last.DecDeg);
        }
        var rig = _profiles.ActiveEquipmentProfile;
        var camera = _equipment.Camera is { IsConnected: true, MaxX: > 0, MaxY: > 0, PixelSizeX: > 0 } c ? c : null;
        double diagonalMm = camera != null ? Diagonal(camera.MaxX, camera.MaxY) * camera.PixelSizeX / 1000
            : Diagonal(rig?.CameraMaxX ?? 0, rig?.CameraMaxY ?? 0) * (rig?.CameraPixelSizeUm ?? 0) / 1000;
        double focal = rig?.FocalLengthMm ?? 0;
        return diagonalMm > 0 && focal > 0 ? (ra * 15, dec, Math.Atan(diagonalMm / 2 / focal) * 180 / Math.PI, null) : null;
    }

    private static double Diagonal(double width, double height) => Math.Sqrt(width * width + height * height);
}

public sealed record CometInField(string Name, double Magnitude, double ArcsecPerMinute, double AwayDeg);
