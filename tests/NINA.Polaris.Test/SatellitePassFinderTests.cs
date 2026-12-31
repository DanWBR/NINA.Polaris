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

using System;
using System.Linq;
using NUnit.Framework;
using NINA.Polaris.Services.Sky;

namespace NINA.Polaris.Test;

/// <summary>
/// The ISS over a site. The orbit is held against the output that comes with
/// Vallado's reference code (tcppver.out), and the passes and transits against
/// values worked out separately with python-sgp4 and astropy.
/// </summary>
[TestFixture]
public class SatellitePassFinderTests {

    private const string Iss1 = "1 25544U 98067A   26364.86035737  .00009442  00000+0  17273-3 0  9991";
    private const string Iss2 = "2 25544  51.6327  46.6228 0006381 185.8291 174.2624 15.50071502602242";
    private static readonly DateTime From = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    private static SatellitePassFinder At(double lat, double lon, double heightM) =>
        new(new Sgp4(Iss1, Iss2), lat, lon, heightM, -0.5);

    [TestCase("1 00005U 58002B   00179.78495062  .00000023  00000-0  28098-4 0  4753",
        "2 00005  34.2682 348.7242 1859667 331.7664  19.3264 10.82419157413667", 1080.0,
        5568.53901181, 4492.06992591, 3863.87641983, -4.209106476, 5.159719888, 2.744852980)]
    [TestCase("1 06251U 62025E   06176.82412014  .00008885  00000-0  12808-3 0  3985",
        "2 06251  58.0579  54.0425 0030035 139.1568 221.1854 15.56387291  6774", 360.0,
        4993.62642836, 2890.54969900, -3600.40145627, 0.347333429, 5.707031557, 5.070699638)]
    [TestCase("1 28057U 03049A   06177.78615833  .00000060  00000-0  35940-4 0  1836",
        "2 28057  98.4283 247.6961 0000884  88.1964 271.9322 14.35478080140550", 360.0,
        2801.25607157, 5455.03931333, -3692.12865695, -0.595095864, -3.951923117, -6.298799125)]
    [TestCase("1 06251U 62025E   06176.82412014  .00008885  00000-0  12808-3 0  3985",
        "2 06251  58.0579  54.0425 0030035 139.1568 221.1854 15.56387291  6774", 0.0,
        3988.31022699, 5498.96657235, 0.90055879, -3.290032738, 2.357652820, 6.496623475)]
    public void Orbit_MatchesTheReferenceOutput(string line1, string line2, double minutes,
            double x, double y, double z, double vx, double vy, double vz) {
        var (p, v) = new Sgp4(line1, line2).At(minutes);
        Assert.That((p - new Vec3(x, y, z)).Length, Is.LessThan(1e-6), "position, km");
        Assert.That((v - new Vec3(vx, vy, vz)).Length, Is.LessThan(1e-8), "velocity, km/s");
    }

    [Test]
    public void Orbit_RefusesWhatNeedsTheDeepSpaceModel() {
        // One turn a day: a geostationary orbit.
        const string slow = "2 25544  00.0327  46.6228 0006381 185.8291 174.2624  1.00271502602242";
        Assert.Throws<NotSupportedException>(() => new Sgp4(Iss1, slow));
    }

    [Test]
    public void Passes_AreTheOnesFoundIndependently() {
        var (passes, _) = At(35, 139, 0).Find(From, 9.95, 0);
        // First moment, highest altitude while it can be seen, last moment.
        var expected = new (string Start, double Alt, string End, bool FromShadow, bool ToShadow)[] {
            ("2026-12-31T20:24:24Z", 68.3, "2026-12-31T20:28:40Z", true, false),
            ("2027-01-01T19:38:12Z", 25.0, "2027-01-01T19:39:58Z", true, false),
            ("2027-01-01T21:11:08Z", 17.3, "2027-01-01T21:15:38Z", false, false),
            ("2027-01-02T20:25:00Z", 32.4, "2027-01-02T20:28:02Z", true, false),
            ("2027-01-03T19:38:56Z", 18.0, "2027-01-03T19:39:54Z", true, false),
            ("2027-01-07T09:48:02Z", 15.4, "2027-01-07T09:48:50Z", false, true),
            ("2027-01-08T09:00:20Z", 17.6, "2027-01-08T09:02:46Z", false, true),
            ("2027-01-09T09:47:10Z", 41.9, "2027-01-09T09:49:32Z", false, true),
            ("2027-01-10T08:58:36Z", 59.4, "2027-01-10T09:03:18Z", false, true),
        };
        // The reference steps by 2 s, in which the ISS climbs up to half a degree.
        var within = TimeSpan.FromSeconds(2.5);
        Assert.That(passes, Has.Count.EqualTo(expected.Length));
        for (int i = 0; i < expected.Length; i++) {
            var (start, alt, end, fromShadow, toShadow) = expected[i];
            Assert.That(passes[i].Start.Utc, Is.EqualTo(DateTime.Parse(start).ToUniversalTime()).Within(within), start);
            Assert.That(passes[i].End.Utc, Is.EqualTo(DateTime.Parse(end).ToUniversalTime()).Within(within), start);
            Assert.That(passes[i].Highest.AltDeg, Is.EqualTo(alt).Within(0.6), start);
            Assert.That(passes[i].EndsInShadow, Is.EqualTo(toShadow), start);
            if (i != 2) Assert.That(passes[i].StartsInShadow, Is.EqualTo(fromShadow), start);
        }
    }

    // Closest approach, body radius (arcmin) and duration from astropy.
    [TestCase(12.2495, 147.1746, "Moon", "2027-01-10T07:20:46.66Z", 13.97, 14.92, 0.42)]
    [TestCase(-24.9449, -157.1542, "Moon", "2027-01-07T16:47:40.62Z", 0.52, 14.75, 2.40)]
    [TestCase(-47.7319, 108.2143, "Sun", "2027-01-10T00:37:36.98Z", 1.22, 16.26, 1.22)]
    public void Transit_AtTheSite_MatchesTheIndependentOne(double lat, double lon, string body, string utc,
            double sep, double radius, double seconds) {
        var (_, transits) = At(lat, lon, 2500).Find(From, 10, 5);
        var t = transits.Single(x => x.Visible);
        Assert.That(t.Body, Is.EqualTo(body));
        Assert.That(t.Utc, Is.EqualTo(DateTime.Parse(utc).ToUniversalTime()).Within(TimeSpan.FromSeconds(0.1)));
        Assert.That(t.SeparationArcmin, Is.EqualTo(sep).Within(0.2));
        Assert.That(t.BodyRadiusArcmin, Is.EqualTo(radius).Within(0.02));
        Assert.That(t.DurationSec, Is.EqualTo(seconds).Within(0.05));
    }

    [Test]
    public void Transit_ElsewhereNamesThePlaceWhereItIsCentral() {
        // 46.8 km away, to the southeast.
        var (_, transits) = At(-3.2, 78.8, 0).Find(From, 10, 100);
        var far = transits.First(x => !x.Visible && x.TravelKm > 20);

        var (_, there) = At(far.CenterLatitude, far.CenterLongitude, 0).Find(From, 10, 5);
        var same = there.Single(x => x.Body == far.Body && Math.Abs((x.Utc - far.Utc).TotalSeconds) < 5);
        Assert.That(same.Visible, Is.True);
        Assert.That(same.SeparationArcmin, Is.LessThan(0.3), "central where the list says");
        Assert.That(same.DurationSec, Is.EqualTo(far.DurationSec).Within(0.02));

        // Outside the distance asked for, it isn't listed.
        var (_, near) = At(-3.2, 78.8, 0).Find(From, 10, far.TravelKm - 1);
        Assert.That(near.Any(x => x.Body == far.Body && Math.Abs((x.Utc - far.Utc).TotalSeconds) < 5), Is.False);
    }
}
