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

using System.Collections.Concurrent;
using System.Globalization;

namespace NINA.Polaris.Services.Sky;

/// <summary>
/// Resolves an object name with the CDS Sesame service (SIMBAD, then NED,
/// then VizieR) when the bundled catalogue does not know it.
///
/// <para>The bundled catalogue carries the PGC, UGC, MCG and ESO numbers of
/// the NGC and IC galaxies, but the PGC alone lists millions of galaxies,
/// far too many to ship. A search for one of the rest (PGC 21338, which is
/// ESO 257-19) found nothing. When the host has internet, the search now
/// asks Sesame; without it, the request times out quickly and the search
/// answers as before.</para>
/// </summary>
public sealed class SesameResolver {
    private const string Endpoint = "https://cds.unistra.fr/cgi-bin/nph-sesame/-oI/SNV?";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MissFor = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _http;
    private readonly ILogger<SesameResolver> _logger;
    private readonly ConcurrentDictionary<string, (Resolved? Hit, DateTime AtUtc)> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public SesameResolver(IHttpClientFactory http, ILogger<SesameResolver> logger) {
        _http = http;
        _logger = logger;
    }

    /// <summary>One resolved object.</summary>
    /// <param name="Name">The name that was asked for.</param>
    /// <param name="MainId">The resolver's own main identifier.</param>
    /// <param name="RaHours">J2000 right ascension, hours.</param>
    /// <param name="DecDeg">J2000 declination, degrees.</param>
    /// <param name="Type">A readable type, from the SIMBAD object type.</param>
    /// <param name="Magnitude">V, else B, when the resolver gives one.</param>
    /// <param name="CommonName">The first "NAME ..." identifier, if any.</param>
    /// <param name="Aliases">A few of the other identifiers.</param>
    public sealed record Resolved(string Name, string MainId, double RaHours, double DecDeg,
                                  string Type, double? Magnitude, string? CommonName,
                                  IReadOnlyList<string> Aliases);

    public async Task<Resolved?> ResolveAsync(string name, CancellationToken ct = default) {
        var q = (name ?? "").Trim();
        if (q.Length < 2 || q.Length > 80) return null;
        if (_cache.TryGetValue(q, out var c)
                && (c.Hit != null || DateTime.UtcNow - c.AtUtc < MissFor))
            return c.Hit;

        Resolved? hit = null;
        try {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, Endpoint + Uri.EscapeDataString(q));
            req.Headers.UserAgent.ParseAdd(UserAgent());
            using var resp = await _http.CreateClient().SendAsync(req, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) {
                var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                hit = Parse(q, body);
            }
        } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                         or OperationCanceledException) {
            // No internet on the field, or Sesame slow: the search simply
            // has nothing more to add. Not cached, so it is asked again
            // once the host is back online.
            _logger.LogDebug(ex, "Sesame lookup for '{Name}' failed", q);
            return null;
        }
        _cache[q] = (hit, DateTime.UtcNow);
        return hit;
    }

    /// <summary>Reads Sesame's plain-text answer (the <c>-oI</c> format).
    /// Null when nothing was found or the answer has no position.</summary>
    internal static Resolved? Parse(string asked, string body) {
        double? ra = null, dec = null, magV = null, magB = null;
        string? otype = null, mainId = null, common = null;
        var aliases = new List<string>();
        foreach (var raw in body.Split('\n')) {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("%J ", StringComparison.Ordinal) && ra == null) {
                var parts = line[3..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                        && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var r)
                        && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) {
                    ra = r / 15.0;
                    dec = d;
                }
            } else if (line.StartsWith("%C.0 ", StringComparison.Ordinal)) {
                otype ??= line[5..].Trim();
            } else if (line.StartsWith("%I.0 ", StringComparison.Ordinal)) {
                mainId ??= Collapse(line[5..]);
            } else if (line.StartsWith("%I ", StringComparison.Ordinal)) {
                var id = Collapse(line[3..]);
                if (id.StartsWith("NAME ", StringComparison.Ordinal)) {
                    common ??= id[5..];
                } else if (aliases.Count < 6 && !aliases.Contains(id)) {
                    aliases.Add(id);
                }
            } else if (line.StartsWith("%M.V ", StringComparison.Ordinal)) {
                magV ??= FirstNumber(line[5..]);
            } else if (line.StartsWith("%M.B ", StringComparison.Ordinal)) {
                magB ??= FirstNumber(line[5..]);
            }
        }
        if (ra is not double raH || dec is not double decD) return null;
        mainId ??= asked;
        aliases.Remove(mainId);
        if (!string.Equals(mainId, asked, StringComparison.OrdinalIgnoreCase))
            aliases.Insert(0, mainId);
        return new Resolved(asked, mainId, raH, decD, TypeOf(otype), magV ?? magB, common, aliases);
    }

    private static string Collapse(string s) => string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static double? FirstNumber(string s) {
        var t = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>A readable type for the common SIMBAD object types; any
    /// other code is shown as it came.</summary>
    internal static string TypeOf(string? otype) {
        var t = (otype ?? "").Trim().TrimEnd('?');
        return t switch {
            "" => "Object",
            "G" or "AG" or "GiG" or "GiC" or "GiP" or "BiC" or "IG" or "PaG" or "SBG" or "SyG"
                or "Sy1" or "Sy2" or "EmG" or "LSB" or "H2G" or "bCG" or "rG" or "LIN" or "AGN"
                or "BCG" or "GrG" or "CGG" => "Galaxy",
            "QSO" or "BLL" or "Bla" => "Quasar",
            "ClG" or "SCG" => "Galaxy Cluster",
            "GlC" or "Gl?" => "Globular Cluster",
            "OpC" or "Cl*" or "C?*" => "Open Cluster",
            "PN" or "PN?" => "Planetary Nebula",
            "HII" => "HII Region",
            "RNe" => "Reflection Nebula",
            "DNe" or "MoC" or "CGb" or "glb" => "Dark Nebula",
            "SNR" => "Supernova Remnant",
            "**" => "Double Star",
            "Y*O" or "Y*" or "TT*" or "Ae*" or "Or*" => "Young Star",
            "WR*" => "Wolf-Rayet Star",
            "C*" => "Carbon Star",
            "WD*" => "White Dwarf",
            "V*" or "RR*" or "Ce*" or "Mi*" or "EB*" or "LP*" or "Ir*" or "Er*" or "Ro*" or "Pu*"
                or "SN*" or "No*" or "CV*" or "DN*" or "Be*" or "s*b" => "Variable Star",
            _ when t.Contains('*') => "Star",
            _ => t
        };
    }

    private static string UserAgent() {
        var v = typeof(SesameResolver).Assembly.GetName().Version?.ToString() ?? "1.0";
        return $"NINA.Polaris/{v} (https://github.com/DanWBR/NINA.Polaris)";
    }
}
