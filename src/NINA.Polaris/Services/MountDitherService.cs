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

using NINA.Core.Enum;
using NINA.Image.Interfaces;

namespace NINA.Polaris.Services;

/// <summary>
/// Dithers without a guider, by sending the guide pulses to the mount itself.
/// The same idea as the "Mount Dither" guider of N.I.N.A. desktop.
///
/// <para>Each dither goes to a random offset around the point the session
/// started from, normally distributed with the dither amount as its spread, and
/// the pulses cover the way from the previous offset. So the field stays around
/// the target however long the session is. The amount is in pixels of the
/// IMAGING camera, because there is no guide camera to measure in.</para>
///
/// <para>Off unless the rig asks for it (<c>EquipmentProfile.DitherWithMount</c>),
/// and it only stands in for a guider that isn't in use. A guider that lost its
/// star, is calibrating, paused or settling will want the mount back in a
/// moment, and a PHD2 whose connection dropped may still be guiding.</para>
/// </summary>
public sealed class MountDitherService {
    private const double SiderealArcsecPerSec = 15.041067;

    /// <summary>Longest single pulse. Some mounts cap a pulse at a few seconds,
    /// so a longer move goes in several.</summary>
    internal const int MaxPulseMs = 2000;

    /// <summary>Longest total move of one axis, for a rig whose settings ask for
    /// something absurd (a focal length typed in wrong, say).</summary>
    internal const int MaxAxisMs = 30_000;

    /// <summary>For how long a guider that vanished while guiding is taken for
    /// one that may still be guiding.</summary>
    private static readonly TimeSpan GuidedRecently = TimeSpan.FromMinutes(30);

    private readonly EquipmentManager _equipment;
    private readonly ProfileService _profiles;
    private readonly ILogger<MountDitherService> _logger;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Random _random = new();
    private (double Ra, double Dec) _offset;
    private DateTime _lastGuiding = DateTime.MinValue;

    public MountDitherService(EquipmentManager equipment, ProfileService profiles, ILogger<MountDitherService> logger) {
        _equipment = equipment;
        _profiles = profiles;
        _logger = logger;
    }

    /// <summary>The rig's choice.</summary>
    public bool Enabled => _profiles.ActiveEquipmentProfile?.DitherWithMount == true;

    /// <summary>Whether a dither this guider can't do now is the mount's to do:
    /// the rig asks for it and the guider isn't in use. Call it every time a
    /// dither comes due, because it also remembers when guiding was last
    /// seen.</summary>
    public bool StandsInFor(IGuider? guider) {
        if (guider is { IsConnected: true, IsGuiding: true }) {
            _lastGuiding = DateTime.UtcNow;
            return false;
        }
        return Enabled && IsIdle(guider, DateTime.UtcNow - _lastGuiding < GuidedRecently);
    }

    internal static bool IsIdle(IGuider? g, bool guidedRecently) {
        if (g == null || !g.IsConnected) return !guidedRecently;
        return !g.IsGuiding && !g.IsCalibrating && !g.IsPaused && !g.IsSettling
            && g.AppState is "Stopped" or "Looping" or "Selected";
    }

    /// <summary>Why the mount can't dither now, or null when it can.</summary>
    public string? Obstacle() {
        var mount = _equipment.Telescope;
        if (mount == null || !mount.IsConnected) return "mount not connected";
        if (!mount.Capabilities.SupportsPulseGuide) return "the mount driver doesn't take guide pulses";
        if (mount.IsParked) return "mount parked";
        if (mount.IsSlewing) return "mount slewing";
        if (!mount.IsTracking) return "mount not tracking";
        if (PixelScale() <= 0) return "set the focal length and the pixel size of the camera first";
        return null;
    }

    // Arcsec per pixel of the frames as they are taken.
    private double PixelScale() {
        var cam = _equipment.Camera;
        double focal = _profiles.ActiveEquipmentProfile?.FocalLengthMm ?? 0;
        double pixel = cam?.PixelSizeX ?? 0;
        return focal > 0 && pixel > 0 ? 206.265 * pixel * Math.Max(1, cam!.BinX) / focal : 0;
    }

    /// <summary>
    /// Move the mount to the next offset, then wait <paramref name="settleSeconds"/>
    /// for it to come to rest. Returns false, with the reason in the log, when it
    /// couldn't move.
    /// </summary>
    public async Task<bool> DitherAsync(double pixels, bool raOnly, int settleSeconds, CancellationToken ct = default) {
        var why = Obstacle();
        if (why != null) {
            _logger.LogInformation("Mount dither skipped: {Why}", why);
            return false;
        }
        if (!await _one.WaitAsync(0, ct)) return false;
        try {
            var mount = _equipment.Telescope!;
            double scale = PixelScale();
            var target = NextOffset(_random, Math.Abs(pixels), raOnly, _offset);
            var (raRate, decRate) = Rates(mount.GuideRateArcsecPerSec);
            // A pulse turns the RA axis by its rate; on the sky that shrinks
            // with the cosine of the declination.
            double cosDec = double.IsFinite(mount.Declination)
                ? Math.Max(0.2, Math.Cos(mount.Declination * Math.PI / 180)) : 1;
            int raMs = Milliseconds((target.Ra - _offset.Ra) * scale / (raRate * cosDec));
            int decMs = Milliseconds((target.Dec - _offset.Dec) * scale / decRate);
            _logger.LogInformation(
                "Mount dither: offset ({FromRa:F1}, {FromDec:F1}) to ({ToRa:F1}, {ToDec:F1}) px at {Scale:F2} arcsec/px, "
                + "{RaMs} ms {RaDir}, {DecMs} ms {DecDir}",
                _offset.Ra, _offset.Dec, target.Ra, target.Dec, scale,
                Math.Abs(raMs), raMs >= 0 ? "east" : "west", Math.Abs(decMs), decMs >= 0 ? "north" : "south");

            // One axis after the other: not every mount takes both at once.
            await MoveAsync(mount, raMs >= 0 ? GuideDirections.guideEast : GuideDirections.guideWest, Math.Abs(raMs), ct);
            _offset = (target.Ra, _offset.Dec);
            await MoveAsync(mount, decMs >= 0 ? GuideDirections.guideNorth : GuideDirections.guideSouth, Math.Abs(decMs), ct);
            _offset = target;

            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settleSeconds, 0, 300)), ct);
            return true;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.LogWarning(ex, "Mount dither failed, continuing without it");
            return false;
        } finally {
            _one.Release();
        }
    }

    private static async Task MoveAsync(ITelescope mount, GuideDirections direction, int totalMs, CancellationToken ct) {
        for (int left = totalMs; left > 0; left -= MaxPulseMs) {
            int ms = Math.Min(left, MaxPulseMs);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await mount.PulseGuideAsync(direction, ms, ct);
            // Some drivers return at once and pulse on their own, others return
            // when the pulse is over: wait only for what is left of it.
            int rest = ms - (int)clock.ElapsedMilliseconds;
            if (rest > 0) await Task.Delay(rest, ct);
            for (int i = 0; i < 50 && mount.IsPulseGuiding; i++) await Task.Delay(100, ct);
        }
    }

    private static int Milliseconds(double seconds) =>
        (int)Math.Round(Math.Clamp(seconds * 1000, -MaxAxisMs, MaxAxisMs));

    /// <summary>The rates the mount reports, or half the sidereal rate for one
    /// that is missing or makes no sense.</summary>
    internal static (double Ra, double Dec) Rates((double Ra, double Dec)? reported) {
        static double Sane(double r) =>
            double.IsFinite(r) && r >= 0.05 * SiderealArcsecPerSec && r <= 4 * SiderealArcsecPerSec
                ? r : SiderealArcsecPerSec / 2;
        return reported is { } r ? (Sane(r.Ra), Sane(r.Dec)) : (SiderealArcsecPerSec / 2, SiderealArcsecPerSec / 2);
    }

    /// <summary>
    /// The next place around the starting point, in pixels: at a normally
    /// distributed distance with <paramref name="pixels"/> as its spread, three
    /// times that at most, in a random direction. It is drawn again if it falls
    /// closer than half the amount to where the mount already is, since a move
    /// that small leaves the pattern noise where it was.
    /// </summary>
    internal static (double Ra, double Dec) NextOffset(Random random, double pixels, bool raOnly,
                                                       (double Ra, double Dec) from) {
        var to = from;
        for (int i = 0; i < 50; i++) {
            double gauss = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            double distance = Math.Clamp(gauss, -3, 3) * pixels, angle = raOnly ? 0 : random.NextDouble() * Math.PI;
            to = (distance * Math.Cos(angle), raOnly ? from.Dec : distance * Math.Sin(angle));
            double dx = to.Ra - from.Ra, dy = to.Dec - from.Dec;
            if (dx * dx + dy * dy >= pixels * pixels / 4) break;
        }
        return to;
    }
}
