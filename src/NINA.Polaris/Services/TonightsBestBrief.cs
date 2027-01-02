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

namespace NINA.Polaris.Services;

/// <summary>
/// Tonight's Best for a reader that wants a short answer, like the assistant:
/// the full list has hundreds of objects, because each filter chip of the page
/// needs its own.
/// </summary>
public static class TonightsBestBrief {
    private const int Comets = 3, Favourites = 5;
    /// <summary>Fainter than this, a comet is a target for a big telescope.</summary>
    private const double CometMagnitude = 12;

    public static object Of(TonightsBestResult r, int limit) => new {
        r.NightStartUtc, r.NightEndUtc, r.CameraFovWidthArcmin, r.CameraFovHeightArcmin, r.Sky,
        items = Pick(r.Items, limit).Select(Line)
    };

    // A small model reads the first few thousand characters, so what an object
    // doesn't have is left out.
    private static Dictionary<string, object> Line(TonightCandidate i) => new (string Key, object? Value)[] {
        ("name", i.Name), ("commonName", i.CommonName), ("type", i.Type),
        ("ra", Math.Round(i.RaHours, 4)), ("dec", Math.Round(i.DecDeg, 3)),
        ("magnitude", i.Magnitude is { } m ? Math.Round(m, 1) : null),
        ("sizeArcmin", i.SizeMajorArcmin is { } s ? Math.Round(s, 1) : null),
        ("altDeg", Math.Round(i.CurrentAltDeg)), ("peakAltDeg", Math.Round(i.PeakAltDeg)),
        ("peakUtc", i.PeakUtc.ToString("HH:mm")), ("fitsCameraFov", i.FitsCameraFov), ("skyRating", i.SkyRating),
    }.Where(x => x.Value != null).ToDictionary(x => x.Key, x => x.Value!);

    /// <summary>The Moon and the planets, the operator's favorites, the brightest
    /// comets and the best <paramref name="limit"/> deep-sky objects.</summary>
    internal static List<TonightCandidate> Pick(IReadOnlyList<TonightCandidate> items, int limit) {
        var picked = items.Where(i => i.Category is "Moon" or "Planet").ToList();
        picked.AddRange(items.Where(i => i.Category == "Favourite").Take(Favourites));
        picked.AddRange(items.Where(i => i.Category == "Comet" && i.Magnitude <= CometMagnitude)
            .OrderBy(i => i.Magnitude).Take(Comets));

        // The faint survey nebulae score by size alone and fill the top of the
        // list, so an object people know by name goes first. Each kind gets a
        // third, because galaxies score below every nebula and cluster.
        var deepSky = items.Where(i => i.Category == "Dso")
            .OrderByDescending(Known).ThenByDescending(i => i.Score).ToList();
        int share = Math.Max(1, limit / 3);
        var chosen = deepSky.Where(i => KindOf(i) != "other").GroupBy(KindOf).SelectMany(g => g.Take(share)).ToHashSet();
        foreach (var i in deepSky) {
            if (chosen.Count >= limit) break;
            chosen.Add(i);
        }
        picked.AddRange(chosen.OrderByDescending(Known).ThenByDescending(i => i.Score).Take(limit));
        return picked;
    }

    private static bool Known(TonightCandidate i) =>
        !string.IsNullOrWhiteSpace(i.CommonName) || i.Catalog is "Messier" or "Caldwell";

    private static string KindOf(TonightCandidate i) =>
        i.Type is not { } t ? "other"
        : t.Contains("Galax", StringComparison.OrdinalIgnoreCase) ? "galaxy"
        : t.Contains("Cluster", StringComparison.OrdinalIgnoreCase) ? "cluster"
        : t.Contains("Nebula", StringComparison.OrdinalIgnoreCase) || t.Contains("HII", StringComparison.OrdinalIgnoreCase) ? "nebula"
        : "other";
}
