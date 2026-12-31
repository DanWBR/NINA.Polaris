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

using NINA.Polaris.Services.PlateSolving;

namespace NINA.Polaris.Services;

/// <summary>
/// Dispatcher that picks a plate-solving backend based on configuration and
/// falls back to a blind-capable solver if the primary fails.
///
/// Selection priority:
///   1. Primary solver: <c>PlateSolve:PrimarySolver</c> (default "astap")
///   2. If the primary is Asterion and it fails or is missing, ASTAP (the
///      solver it replaces, and still the most proven local one)
///   3. If that fails AND <c>PlateSolve:UseBlindFallback</c> is true,
///      try <c>PlateSolve:BlindSolver</c> (default "astrometry-net-online")
///
/// All implementations live under <see cref="PlateSolving"/>; this class is
/// just routing + result aggregation, so the rest of the app can keep
/// calling <c>SolveAsync</c> without knowing which backend is in use.
/// </summary>
public class PlateSolveService {
    private readonly IConfiguration _config;
    private readonly ILogger<PlateSolveService> _logger;
    private readonly ProfileService? _profiles;
    private readonly IReadOnlyDictionary<string, IPlateSolver> _solvers;
    private readonly PlateSolverRegistry? _plugins;

    public PlateSolveService(IConfiguration config, ILogger<PlateSolveService> logger,
        AstapSolver astap, PlateSolve3Solver ps3,
        AstrometryNetOnlineSolver netOnline, AstrometryNetLocalSolver netLocal,
        AsterionSolver? asterion, ProfileService? profiles = null,
        CustomCommandSolver? custom = null, PlateSolverRegistry? plugins = null) {
        _config = config;
        _logger = logger;
        _profiles = profiles;
        _plugins = plugins;
        var solvers = new Dictionary<string, IPlateSolver>(StringComparer.OrdinalIgnoreCase) {
            [astap.Id] = astap,
            [ps3.Id] = ps3,
            [netOnline.Id] = netOnline,
            [netLocal.Id] = netLocal
        };
        if (asterion != null) solvers[asterion.Id] = asterion;
        if (custom != null) solvers[custom.Id] = custom;
        _solvers = solvers;
    }

    /// <summary>Backwards-compat constructor for tests that only need ASTAP.</summary>
    public PlateSolveService(IConfiguration config, ILogger<PlateSolveService> logger)
        : this(config, logger,
              new AstapSolver(config, new Microsoft.Extensions.Logging.Abstractions.NullLogger<AstapSolver>()),
              new PlateSolve3Solver(config, new Microsoft.Extensions.Logging.Abstractions.NullLogger<PlateSolve3Solver>()),
              new AstrometryNetOnlineSolver(config, new Microsoft.Extensions.Logging.Abstractions.NullLogger<AstrometryNetOnlineSolver>()),
              new AstrometryNetLocalSolver(config, new Microsoft.Extensions.Logging.Abstractions.NullLogger<AstrometryNetLocalSolver>()),
              null) { }

    /// <summary>The host's solvers, then the ones plugins registered.</summary>
    public IEnumerable<IPlateSolver> AllSolvers =>
        _plugins == null ? _solvers.Values : _solvers.Values.Concat(_plugins.Solvers);

    /// <summary>A solver by id, built-in or from a plugin.</summary>
    public IPlateSolver? FindSolver(string id) =>
        _solvers.TryGetValue(id, out var s) ? s : _plugins?.Find(id);

    /// <summary>The most recent successful solve (coords + when), shared so the
    /// capture pipeline can name the saved-frame folder from the actual sky
    /// position instead of "Unknown". Null until the first successful solve.</summary>
    public LastSolveInfo? LastSuccessfulSolve { get; private set; }

    private volatile CaptureWcsCalibration? _captureCalibration;
    internal CaptureWcsCalibration? CaptureCalibration => _captureCalibration;

    private void RecordSolve(PlateSolveResult r, PlateSolveOptions options) {
        if (!options.FromDisk) RecordSolve(r, options.CaptureContext);
    }

    internal void RecordSolve(PlateSolveResult r, CaptureWcsContext? captureContext) {
        if (r.Success) {
            LastSuccessfulSolve = new LastSolveInfo(r.RaHours, r.DecDeg, DateTime.UtcNow);
            if (captureContext != null)
                _captureCalibration = CaptureWcsCalibration.FromSolve(captureContext, r);
        }
    }

    public IPlateSolver PrimarySolver {
        get {
            // UI (profile) choice wins, then appsettings config.
            var id = !string.IsNullOrWhiteSpace(_profiles?.Active.PlateSolvePrimary)
                ? _profiles!.Active.PlateSolvePrimary
                : _config.GetValue("PlateSolve:PrimarySolver", "astap")!;
            return FindSolver(id) ?? _solvers["astap"];
        }
    }

    public IPlateSolver? BlindSolver {
        get {
            var useBlind = _profiles != null
                ? _profiles.Active.PlateSolveUseBlindFallback
                : _config.GetValue("PlateSolve:UseBlindFallback", true);
            if (!useBlind) return null;
            var id = !string.IsNullOrWhiteSpace(_profiles?.Active.PlateSolveBlindSolver)
                ? _profiles!.Active.PlateSolveBlindSolver!
                : _config.GetValue("PlateSolve:BlindSolver", "astrometry-net-online")!;
            var s = FindSolver(id);
            return s != null && s.SupportsBlindSolve ? s : null;
        }
    }

    /// <summary>True if at least one configured backend is ready.</summary>
    public bool IsAvailable => PrimarySolver.IsAvailable || (BlindSolver?.IsAvailable ?? false);

    /// <summary>Path of the primary solver (back-compat for existing tests).</summary>
    public string SolverPath => PrimarySolver is AstapSolver a ? a.SolverPath : "";

    public async Task<PlateSolveResult> SolveAsync(string fitsPath, PlateSolveOptions options,
            CancellationToken ct = default, Action<string>? onLog = null) {
        var primary = PrimarySolver;
        // A blind solve goes to Asterion when it is installed: it doesn't need
        // a starting position, while ASTAP spirals out from the one in the
        // FITS header and can take minutes when that position is wrong.
        if (options.Blind && primary is AstapSolver && primary is not AsterionSolver
                && _solvers.TryGetValue("asterion", out var blindFirst) && blindFirst.IsAvailable) {
            _logger.LogInformation("Blind solve: trying Asterion before {Name}", primary.DisplayName);
            primary = blindFirst;
        }
        string? primaryError = null;
        if (primary.IsAvailable) {
            try { onLog?.Invoke($"== {primary.DisplayName} =="); } catch { }
            var result = await primary.SolveAsync(fitsPath, options, ct, onLog);
            if (result.Success) { RecordSolve(result, options); return result; }
            primaryError = result.Error;
            _logger.LogWarning("Primary solver {Name} failed: {Err}", primary.DisplayName, result.Error);
        } else {
            primaryError = primary is CustomCommandSolver custom
                ? $"{custom.DisplayName} not available: {custom.Validate()}"
                : $"{primary.DisplayName} not available at {(primary as AstapSolver)?.SolverPath ?? "(unknown path)"}";
            _logger.LogInformation("Primary solver {Name} not available", primary.DisplayName);
        }

        // Asterion stands in for ASTAP, so ASTAP is its first fallback, before
        // any blind solver: still local, and proven over years of frames.
        if (primary is AsterionSolver && _solvers.TryGetValue("astap", out var astap) && astap.IsAvailable) {
            _logger.LogInformation("Asterion did not solve; trying ASTAP");
            try { onLog?.Invoke($"== fallback: {astap.DisplayName} =="); } catch { }
            var astapResult = await astap.SolveAsync(fitsPath, options, ct, onLog);
            if (astapResult.Success) { RecordSolve(astapResult, options); return astapResult; }
            primaryError = $"{primaryError}; {astap.DisplayName}: {astapResult.Error}";
        }

        ct.ThrowIfCancellationRequested();
        var blind = BlindSolver;
        // ASTAP (and Asterion) already tried blind recovery inside SolveAsync.
        // Other backends can use a same-backend retry when the first call was hinted.
        var retrySameBackend = primary is not AstapSolver
            && options.HintRa.HasValue && options.HintDec.HasValue;
        if (blind != null && blind.IsAvailable
                && (!string.Equals(blind.Id, primary.Id, StringComparison.OrdinalIgnoreCase) || retrySameBackend)) {
            _logger.LogInformation("Falling back to blind solver {Name}", blind.DisplayName);
            try { onLog?.Invoke($"== blind fallback: {blind.DisplayName} =="); } catch { }
            // ASTAP and Asterion keep the hint: with one they try it first, then
            // the whole sky, then the hint again at a coarser downsample.
            // Without it they skip straight to the whole-sky pass, and the
            // primary may have failed for a reason other than the hint
            // (missing index files, a timeout).
            var blindOptions = blind is AstapSolver ? options : options.ForBlindSolve();
            var blindResult = await blind.SolveAsync(fitsPath, blindOptions, ct, onLog);
            if (blindResult.Success) { RecordSolve(blindResult, options); return blindResult; }
            return PlateSolveResult.Failed(
                $"Primary ({primary.DisplayName}) failed: {primaryError}. " +
                $"Blind fallback ({blind.DisplayName}) failed: {blindResult.Error}");
        }

        return PlateSolveResult.Failed(
            primary.IsAvailable
                ? $"{primary.DisplayName} failed (no blind fallback configured): {primaryError}"
                : $"Primary solver {primary.DisplayName} is not available: {primaryError}");
    }
}

/// <summary>Last successful plate-solve result, used to name capture folders
/// from the real sky position. RA in hours, Dec in degrees, captured UTC.</summary>
public sealed record LastSolveInfo(double RaHours, double DecDeg, DateTime WhenUtc);

public class PlateSolveOptions {
    /// <summary>Remove the failed pointing constraint for the dispatcher's blind
    /// fallback, retaining optical/sampling hints and capture context without
    /// mutating the caller's options.</summary>
    internal PlateSolveOptions ForBlindSolve() {
        var blind = (PlateSolveOptions)MemberwiseClone();
        blind.HintRa = null;
        blind.HintDec = null;
        blind.SearchRadiusDeg = 180;
        return blind;
    }

    internal CaptureWcsContext? CaptureContext { get; set; }
    /// <summary>The frame is an old one from disk: where it points says nothing
    /// about the telescope now, so it must not name the folders of new
    /// captures.</summary>
    internal bool FromDisk { get; set; }
    /// <summary>The operator asked for a blind solve: the caller passes no
    /// position, and the dispatcher tries Asterion first when it is installed,
    /// because ASTAP can only spiral out from wherever it starts.</summary>
    public bool Blind { get; set; }
    /// <summary>Time limit in seconds for one solver run that searches the whole
    /// sky (no position, or a radius of 180°). Null keeps
    /// <c>PlateSolve:TimeoutSeconds</c>, which is sized for a hinted search;
    /// with a narrow field a whole-sky spiral can need several minutes.</summary>
    public int? WholeSkyTimeoutSeconds { get; set; }
    public double? HintRa { get; set; }
    public double? HintDec { get; set; }
    public double SearchRadiusDeg { get; set; } = 30;
    public double FovDeg { get; set; }
    public int Downsample { get; set; } = 2;
    /// <summary>True when <see cref="Downsample"/> is a deliberate decision for
    /// this one call and must beat the profile/config default. Only the retry
    /// ladder sets it: the escalation exists precisely to use a factor the
    /// operator's setting does not, and without this the profile value silently
    /// won and the "coarser" retry re-ran the command that had just failed.</summary>
    public bool DownsampleIsExplicit { get; set; }
    /// <summary>Approximate pixel scale in arcsec/pixel, required by PlateSolve3, optional hint for others.</summary>
    public double ScaleArcsecPerPixel { get; set; }
}

public class PlateSolveResult {
    public bool Success { get; set; }
    public string? Error { get; set; }
    public double RaHours { get; set; }
    public double RaDeg { get; set; }
    public double DecDeg { get; set; }
    public double ScaleArcsecPerPixel { get; set; }
    public double RotationDeg { get; set; }
    /// <summary>Id of the solver that produced this result (or attempted to).</summary>
    public string? SolverUsed { get; set; }

    /// <summary>Full WCS CD matrix (deg/pixel) when the solver exposes it
    /// (ASTAP does, via its .wcs output). Unlike the scalar
    /// <see cref="RotationDeg"/>, the CD matrix encodes rotation AND parity
    /// (mirror/flip), so annotation projection that uses it lands on the
    /// right objects for mirrored optical trains. Null for solvers that
    /// only report scale + rotation.</summary>
    public double? CD11 { get; set; }
    public double? CD12 { get; set; }
    public double? CD21 { get; set; }
    public double? CD22 { get; set; }
    /// <summary>Reference pixel (1-based, FITS convention) for the CD matrix.
    /// Defaults to the image centre when the solver omits it.</summary>
    public double CrPix1 { get; set; }
    public double CrPix2 { get; set; }

    /// <summary>True when the CD matrix is populated and usable.</summary>
    public bool HasCdMatrix => CD11.HasValue && CD12.HasValue
        && CD21.HasValue && CD22.HasValue
        && (CD11.Value * CD22.Value - CD12.Value * CD21.Value) != 0;

    /// <summary>Raw solver process output (stdout + stderr), surfaced to the UI
    /// so the operator can see what the backend did. Null when not captured.</summary>
    public string? Output { get; set; }

    /// <summary>True when the solver was stopped by its time limit instead of
    /// finishing its search.</summary>
    public bool TimedOut { get; set; }

    public static PlateSolveResult Failed(string error) =>
        new() { Success = false, Error = error };
}