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
using NINA.Image.FileFormat.FITS;

namespace NINA.Polaris.Services.Studio;

/// <summary>What stacking on a comet needs from the header of a light: when it
/// was exposed, from where, and which part of the sky it shows.</summary>
internal static class CometLights {
    /// <summary>
    /// The middle of the exposure, or null when the header doesn't have the time.
    /// DATE-OBS is the start of the exposure, but the one Polaris writes is when
    /// the frame arrived, which is its end.
    /// </summary>
    public static DateTime? Middle(Dictionary<string, FITSHeaderCard> headers) {
        if (FITSReader.ObservationTime(headers) is not { } taken) return null;
        double half = Number(headers, "EXPTIME", 0) / 2;
        bool polaris = Text(headers, "SWCREATE").StartsWith("NINA.Polaris", StringComparison.OrdinalIgnoreCase);
        return taken.AddSeconds(polaris ? -half : half);
    }

    /// <summary>False when most lights would have been exposed at the same time.
    /// Lights that an older Polaris calibrated have the time of the calibration,
    /// a few seconds apart.</summary>
    public static bool TimesArePossible(IEnumerable<(DateTime Middle, double Seconds)> lights) {
        var sorted = lights.OrderBy(l => l.Middle).ToArray();
        int overlaps = 0;
        for (int i = 1; i < sorted.Length; i++)
            if ((sorted[i].Middle - sorted[i - 1].Middle).TotalSeconds < 0.5 * Math.Min(sorted[i].Seconds, sorted[i - 1].Seconds)) overlaps++;
        return overlaps * 2 < sorted.Length;
    }

    public static CometSite? Site(Dictionary<string, FITSHeaderCard> headers) {
        double lat = Number(headers, "SITELAT", 0), lon = Number(headers, "SITELONG", 0);
        return lat != 0 || lon != 0 ? new CometSite(lat, lon, Number(headers, "SITEELEV", 0)) : null;
    }

    /// <summary>
    /// The comets in front of the telescope when a light was taken, nearest to
    /// the centre first. Empty when the header doesn't say when, or where it
    /// pointed.
    /// </summary>
    public static IReadOnlyList<CometInField> InField(Dictionary<string, FITSHeaderCard> headers,
            CometEphemerisService comets, CometSite? site) {
        double ra = Number(headers, "CRVAL1", Number(headers, "RA", double.NaN));
        double dec = Number(headers, "CRVAL2", Number(headers, "DEC", double.NaN));
        if (Middle(headers) is not { } when || !double.IsFinite(ra) || !double.IsFinite(dec)) return [];
        // Half the diagonal, and some more because the pointing may be off.
        double focal = Number(headers, "FOCALLEN", 0), pixel = Number(headers, "XPIXSZ", 0);
        double diagonal = Math.Sqrt(Math.Pow(Number(headers, "NAXIS1", 0), 2) + Math.Pow(Number(headers, "NAXIS2", 0), 2));
        double radius = focal > 0 && pixel > 0 ? diagonal / 2 * pixel * Math.Max(1, Number(headers, "XBINNING", 1)) / focal / 1000 * 180 / Math.PI + 0.1 : 2;
        const double deg = Math.PI / 180;
        return comets.AllComets.Select(c => (Comet: c, At: comets.Compute(c, when, site))).Select(x => {
            double cos = Math.Sin(dec * deg) * Math.Sin(x.At.DecDeg * deg)
                       + Math.Cos(dec * deg) * Math.Cos(x.At.DecDeg * deg) * Math.Cos((x.At.RaHours * 15 - ra) * deg);
            return (x.Comet, x.At, Away: Math.Acos(Math.Clamp(cos, -1, 1)) / deg);
        }).Where(x => x.Away <= radius).OrderBy(x => x.Away)
          .Select(x => new CometInField(x.Comet.Name, Math.Round(x.At.EstimatedMagnitude, 1),
              Math.Round(comets.Motion(x.Comet, when, site).ArcsecPerMinute, 2), Math.Round(x.Away, 2))).ToList();
    }

    // Where a raw light says it points, for the calibrated one. Under names of
    // their own: it is where the mount believed it was, some arcminutes off, and
    // as a WCS it would pass for a solved image in the colour calibration.
    private static readonly string[] PointingKeys = ["PNTRA", "PNTDEC", "PNTCD11", "PNTCD12", "PNTCD21", "PNTCD22"];

    public static IEnumerable<KeyValuePair<string, string>> PointingCards(WcsInfo wcs, int width, int height) {
        // At the centre, where the reader puts it back.
        var (ra, dec) = wcs.PixelToRaDec((width + 1) / 2.0, (height + 1) / 2.0);
        double[] values = [ra, dec, wcs.CD11, wcs.CD12, wcs.CD21, wcs.CD22];
        return PointingKeys.Zip(values, (k, v) => new KeyValuePair<string, string>(k, v.ToString("G12", CultureInfo.InvariantCulture)));
    }

    public static WcsInfo? Pointing(Dictionary<string, FITSHeaderCard> headers, int width, int height) {
        var v = PointingKeys.Select(k => Number(headers, k, double.NaN)).ToArray();
        return v.All(double.IsFinite) ? WcsHeaders.FromCdMatrix(v[0], v[1], 0, 0, v[2], v[3], v[4], v[5], width, height) : null;
    }

    private static string Text(Dictionary<string, FITSHeaderCard> h, string key) => h.TryGetValue(key, out var c) ? c.Value : "";

    public static double Number(Dictionary<string, FITSHeaderCard> h, string key, double missing)
        => double.TryParse(Text(h, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : missing;
}

public sealed record CometInField(string Name, double Magnitude, double ArcsecPerMinute, double AwayDeg);
