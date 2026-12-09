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
using System.Text.RegularExpressions;

namespace NINA.Polaris.Services.Sky;

/// <summary>
/// Rewrites a typed catalogue designation into the form the DSO catalogue
/// stores, so the search finds it however it was typed.
///
/// <para>The catalogue writes Messier and Caldwell without a space ("M31"),
/// NGC and IC with one ("NGC 224"), and the galaxy catalogues the way
/// <c>scripts/build-dso-catalog.py</c> writes them ("PGC 2557", "UGC 454",
/// "MCG +07-02-016", "ESO 056-115"). A search for "M 31" found nothing under
/// that name and matched "Gum 31" as a substring instead; "PGC 002557" and
/// "pgc2557" missed the alias.</para>
///
/// <para>Anything that does not look like one of these designations is
/// returned trimmed, with its inner spaces collapsed, and otherwise as typed.</para>
/// </summary>
public static partial class DesignationQuery {

    [GeneratedRegex(@"^(M|C)\s*0*(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex MessierCaldwell();

    [GeneratedRegex(@"^(NGC|IC)\s*0*(\d+)\s*([A-Za-z]?)$", RegexOptions.IgnoreCase)]
    private static partial Regex NgcIc();

    [GeneratedRegex(@"^(PGC|LEDA)\s*0*(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Pgc();

    [GeneratedRegex(@"^(UGCA|UGC)\s*0*(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Ugc();

    [GeneratedRegex(@"^MCG\s*([+-]?)\s*(\d+)\s*-\s*(\d+)\s*-\s*(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Mcg();

    [GeneratedRegex(@"^ESO\s*(\d+)\s*-\s*(\w+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Eso();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static string Canonical(string? query) {
        if (string.IsNullOrWhiteSpace(query)) return "";
        var q = Spaces().Replace(query.Trim(), " ");
        Match m;
        if ((m = MessierCaldwell().Match(q)).Success)
            return m.Groups[1].Value.ToUpperInvariant() + m.Groups[2].Value;
        if ((m = NgcIc().Match(q)).Success)
            return $"{m.Groups[1].Value.ToUpperInvariant()} {m.Groups[2].Value}{m.Groups[3].Value.ToUpperInvariant()}";
        if ((m = Pgc().Match(q)).Success)
            return "PGC " + m.Groups[2].Value;
        if ((m = Ugc().Match(q)).Success)
            return $"{m.Groups[1].Value.ToUpperInvariant()} {m.Groups[2].Value}";
        if ((m = Mcg().Match(q)).Success) {
            var sign = m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : "+";
            return string.Create(CultureInfo.InvariantCulture,
                $"MCG {sign}{int.Parse(m.Groups[2].Value):00}-{int.Parse(m.Groups[3].Value):00}-{int.Parse(m.Groups[4].Value):000}");
        }
        if ((m = Eso().Match(q)).Success)
            return string.Create(CultureInfo.InvariantCulture,
                $"ESO {int.Parse(m.Groups[1].Value):000}-{m.Groups[2].Value.ToUpperInvariant()}");
        return q;
    }
}
