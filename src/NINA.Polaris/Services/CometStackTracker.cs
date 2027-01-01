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
using NINA.Image.ImageAnalysis;
using NINA.Image.Interfaces;
using NINA.Polaris.Services.PlateSolving;

namespace NINA.Polaris.Services;

/// <summary>
/// Keeps a live stack on a comet. Every frame is still aligned on the stars;
/// this adds how far the comet moved against them since the first frame, from
/// its orbit, so the comet stays in place and the stars trail.
///
/// <para>To turn that motion into pixels it needs the scale and the orientation
/// of the frames, which come from one plate solve at the start of the
/// stack.</para>
/// </summary>
public sealed class CometStackTracker {
    /// <summary>After this many failed solves the stack goes on with the stars.
    /// Only the first frame is in it by then, so both kinds don't mix.</summary>
    internal const int MaxSolveAttempts = 3;

    private readonly CometEphemerisService _comets;
    private readonly ProfileService? _profiles;
    private readonly ILogger<CometStackTracker> _logger;
    private readonly Func<IImageData, CancellationToken, Task<PlateSolveResult>> _solve;
    private readonly Func<IReadOnlyList<CometInField>?> _inFrame;
    private readonly object _gate = new();

    // The stack in progress.
    private CometElements? _comet;
    private DateTime _start;
    private (double Ra, double Dec) _tangent;      // degrees, where the solved frame points
    private (double A, double B, double C, double D)? _toStack;   // degrees on the sky -> stack pixels
    private PlateSolveResult? _solved;             // of the frame being added
    private bool _elsewhere;                       // the stack starts where the chosen comet isn't
    private int _failures;
    private string _state = "off";
    private double _shift;

    public CometStackTracker(CometEphemerisService comets, PlateSolveService solver, EquipmentManager equipment,
                             ProfileService profiles, CometFieldService field, ILogger<CometStackTracker> logger)
        : this(comets, profiles, logger, (image, ct) => SolveAsync(solver, equipment, profiles, image, ct),
               () => field.InFrame(DateTime.UtcNow)) { }

    internal CometStackTracker(CometEphemerisService comets, ProfileService? profiles, ILogger<CometStackTracker> logger,
                               Func<IImageData, CancellationToken, Task<PlateSolveResult>> solve,
                               Func<IReadOnlyList<CometInField>?>? inFrame = null) {
        _comets = comets;
        _profiles = profiles;
        _logger = logger;
        _solve = solve;
        _inFrame = inFrame ?? (() => null);
    }

    /// <summary>The comet to stack on, or null for the stars. A stack that
    /// already has frames keeps what it started with, and one that starts with
    /// this comet out of the frame is on the stars.</summary>
    public string? Selected { get; private set; }

    /// <summary>Choose the comet by name; null or empty goes back to the stars.
    /// False when it isn't known.</summary>
    public bool Select(string? name) {
        if (string.IsNullOrWhiteSpace(name)) { Selected = null; return true; }
        var found = _comets.Find(name, 1).FirstOrDefault();
        if (found == null) return false;
        Selected = found.Name;
        return true;
    }

    /// <summary>The stack in progress follows a comet.</summary>
    public bool Active { get { lock (_gate) return _comet != null; } }

    /// <summary>For the LIVE tab. State: "off", "solving", "tracking",
    /// "no-solve" or "not-in-field"; with the last two the stack is on the
    /// stars.</summary>
    public CometStackStatus Status {
        get { lock (_gate) return new(Selected, _comet?.Name, _state, Math.Round(_shift, 1)); }
    }

    internal CometSite? Site => SiteOf(_profiles);

    /// <summary>The observing site, or null while it isn't set.</summary>
    internal static CometSite? SiteOf(ProfileService? profiles)
        => profiles?.Active is { } p && (p.Latitude != 0 || p.Longitude != 0) ? new CometSite(p.Latitude, p.Longitude, p.Altitude) : null;

    /// <summary>Forget the stack in progress, not the choice.</summary>
    public void Reset() {
        lock (_gate) { _comet = null; _toStack = null; _solved = null; _failures = 0; _state = "off"; _shift = 0; }
    }

    /// <summary>Solve this frame when the stack needs it. Called before the
    /// frame is added; <paramref name="first"/> when it starts the stack.</summary>
    public async Task PrepareAsync(IImageData frame, bool first, CancellationToken ct) {
        lock (_gate) {
            _solved = null;
            if (first) {
                _elsewhere = Selected is { } name && _inFrame() is { } here && here.All(c => c.Name != name);
                if (Selected == null || _elsewhere) return;
            } else if (_comet == null || _toStack != null) return;
        }
        PlateSolveResult result;
        try { result = await _solve(frame, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { result = PlateSolveResult.Failed(ex.Message); }
        if (!result.Success) _logger.LogWarning("Comet stacking: the plate solve failed: {Error}", result.Error);
        lock (_gate) _solved = result;
    }

    /// <summary>The frame exposed around <paramref name="middle"/> starts the
    /// stack.</summary>
    public void Begin(DateTime middle, int width, int height, int bin) {
        lock (_gate) {
            var solved = _solved;
            Reset();
            _comet = Selected is { } name && !_elsewhere ? _comets.Find(name, 1).FirstOrDefault() : null;
            if (_comet == null) return;
            _start = middle;
            _state = "solving";
            _solved = solved;
            TakeSolution(middle, null, width, height, bin);
        }
    }

    /// <summary>
    /// <paramref name="aligned"/> (frame to stack, from the stars) with the motion
    /// of the comet taken out. Null when the frame can't be placed yet, because
    /// no frame has been solved.
    /// </summary>
    public AffineTransform? Follow(AffineTransform aligned, DateTime middle, int width, int height, int bin) {
        lock (_gate) {
            if (_comet == null) return aligned;
            if (_toStack == null) TakeSolution(middle, aligned, width, height, bin);
            if (_comet == null) return aligned;
            if (_toStack is not { } m) return null;
            var a = Project(_start);
            var b = Project(middle);
            double dx = m.A * (b.X - a.X) + m.B * (b.Y - a.Y), dy = m.C * (b.X - a.X) + m.D * (b.Y - a.Y);
            _shift = Math.Sqrt(dx * dx + dy * dy);
            return new AffineTransform {
                M00 = aligned.M00, M01 = aligned.M01, M10 = aligned.M10, M11 = aligned.M11,
                Tx = aligned.Tx - dx, Ty = aligned.Ty - dy
            };
        }
    }

    // Width and height are the stack's; the solve is of the whole sensor.
    private void TakeSolution(DateTime middle, AffineTransform? aligned, int width, int height, int bin) {
        if (_solved is not { } r) return;
        _solved = null;
        bin = Math.Max(1, bin);
        var wcs = !r.Success ? null
            : r.HasCdMatrix ? WcsHeaders.FromCdMatrix(r.RaHours * 15, r.DecDeg, r.CrPix1, r.CrPix2,
                r.CD11!.Value, r.CD12!.Value, r.CD21!.Value, r.CD22!.Value, width * bin, height * bin)
            : r.ScaleArcsecPerPixel > 0 ? WcsHeaders.FromSolveResult(r.RaHours * 15, r.DecDeg, r.ScaleArcsecPerPixel,
                r.RotationDeg, width * bin, height * bin) : null;
        double det = wcs == null ? 0 : wcs.CD11 * wcs.CD22 - wcs.CD12 * wcs.CD21;
        if (wcs == null || !double.IsFinite(det) || det == 0) {
            if (++_failures < MaxSolveAttempts) return;
            _logger.LogWarning("Comet stacking: no plate solve after {N} frames, so the stack stays on the stars", _failures);
            GiveUp("no-solve");
            return;
        }
        _tangent = (r.RaHours * 15, r.DecDeg);
        // Sky to pixels of the solved frame, then to pixels of the stack.
        double ia = wcs.CD22 / det, ib = -wcs.CD12 / det, ic = -wcs.CD21 / det, id = wcs.CD11 / det;
        var at = Project(middle);
        double x = wcs.RefPixelX + ia * at.X + ib * at.Y, y = wcs.RefPixelY + ic * at.X + id * at.Y;
        if (!at.InFront || x < 0 || y < 0 || x > width * bin || y > height * bin) {
            _logger.LogWarning("Comet stacking: {Comet} isn't in this field, so the stack stays on the stars", _comet!.Name);
            GiveUp("not-in-field");
            return;
        }
        double m00 = aligned?.M00 ?? 1, m01 = aligned?.M01 ?? 0, m10 = aligned?.M10 ?? 0, m11 = aligned?.M11 ?? 1;
        _toStack = ((m00 * ia + m01 * ic) / bin, (m00 * ib + m01 * id) / bin,
                    (m10 * ia + m11 * ic) / bin, (m10 * ib + m11 * id) / bin);
        _state = "tracking";
        var (speed, pa) = _comets.Motion(_comet!, middle, Site);
        _logger.LogInformation("Comet stacking: following {Comet}, {Speed:F2}\"/min towards {Pa:F0}°, at {X:F0},{Y:F0} in the frame",
            _comet!.Name, speed, pa, x, y);
    }

    private void GiveUp(string state) { _comet = null; _toStack = null; _state = state; _shift = 0; }

    // Where the comet is on the plane that touches the sky at the solved centre,
    // in degrees: x east, y north (the plane of the FITS TAN projection).
    private (double X, double Y, bool InFront) Project(DateTime utc) {
        const double deg = Math.PI / 180;
        var p = _comets.Compute(_comet!, utc, Site);
        double a = (p.RaHours * 15 - _tangent.Ra) * deg, d = p.DecDeg * deg, d0 = _tangent.Dec * deg;
        double z = Math.Sin(d0) * Math.Sin(d) + Math.Cos(d0) * Math.Cos(d) * Math.Cos(a);
        return (Math.Cos(d) * Math.Sin(a) / z / deg,
                (Math.Cos(d0) * Math.Sin(d) - Math.Sin(d0) * Math.Cos(d) * Math.Cos(a)) / z / deg, z > 0.1);
    }

    private static async Task<PlateSolveResult> SolveAsync(PlateSolveService solver, EquipmentManager equipment,
            ProfileService profiles, IImageData image, CancellationToken ct) {
        if (!solver.IsAvailable) return PlateSolveResult.Failed("No plate solver configured / installed.");
        var file = Path.Combine(Path.GetTempPath(), $"polaris_comet_{Guid.NewGuid():N}.fits");
        try {
            var focal = profiles.ActiveEquipmentProfile?.FocalLengthMm ?? 0;
            var camera = equipment.Camera;
            PlateSolveHints.StampFocalLength(image, focal);
            FITSWriter.Write(image, file);
            var scope = equipment.Telescope;
            bool pointing = scope is { IsConnected: true } && !double.IsNaN(scope.RightAscension) && !double.IsNaN(scope.Declination);
            var options = new PlateSolveOptions {
                CaptureContext = CaptureWcsContext.Create(equipment, profiles, image),
                HintRa = pointing ? scope!.RightAscension : null,
                HintDec = pointing ? scope!.Declination : null,
                SearchRadiusDeg = profiles.Active.PlateSolveSearchRadiusDeg
            };
            PlateSolveHints.Apply(options, PlateSolveHints.From(focal,
                camera?.PixelSizeY > 0 ? camera.PixelSizeY : camera?.PixelSizeX ?? 0, image.Properties.Height, camera?.MaxY ?? 0));
            return await solver.SolveAsync(file, options, ct);
        } finally {
            try { File.Delete(file); } catch { /* the temp folder is cleaned anyway */ }
        }
    }
}

/// <param name="Selected">What the next stack follows, null for the stars.</param>
/// <param name="Following">What this one follows.</param>
/// <param name="ShiftPx">How far the comet moved since the first frame, in
/// pixels of the stack.</param>
public sealed record CometStackStatus(string? Selected, string? Following, string State, double ShiftPx);
