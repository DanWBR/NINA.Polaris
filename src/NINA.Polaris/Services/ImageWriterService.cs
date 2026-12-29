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
using System.Linq;
using NINA.Core.Enum;
using NINA.Image.FileFormat.FITS;
using NINA.Image.FileFormat.XISF;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;

namespace NINA.Polaris.Services;

/// <summary>
/// Saves captured images to disk as FITS / XISF with extended headers built
/// from the currently-connected equipment state (telescope, filter wheel,
/// focuser, rotator, weather) and the active profile (observer, site, target).
///
/// File naming honours <c>ProfileService.Active.ImageNamePattern</c>; the
/// following placeholders are recognised (NINA convention):
///   {target}    {filter}   {exposure}   {gain}   {binning}   {bitdepth}
///   {date}      {time}     {datetime}   {framenr} {seq}
///   {camera}    {temp}     {imagetype}
/// Missing tokens are silently substituted with "Unknown" so the file always
/// has a well-formed name even if equipment isn't reporting metadata.
///
/// Files are organised under <c>ImageOutputDir</c> in a fixed layout so the
/// STUDIO panel can match calibration frames to lights without scanning
/// every header. The shape is:
///
///   ImageOutputDir/
///     {rig}/                                     ← active equipment-profile name
///       {target}/                                ← everything shot on one object
///         lights/{session}/light_*.fits          ← session = local night (noon-to-noon)
///         aux/{session}/...                      ← second camera, same object
///         stacked/{session}/...                  ← user-requested integrations
///         planetary/...                          ← SER clips + their stacks
///       calibration/{camera}/                    ← per sensor, reusable across sessions
///         dark/{exposure}s_g{gain}/dark_*.fits
///         bias/g{gain}/bias_*.fits
///         darkflat/{exposure}s_g{gain}/darkflat_*.fits
///         flat/{filter}_g{gain}/flat_*.fits
///         masters/master_*.fits                  (written by STUDIO ST-3)
///       calibrated/{target}/{filter}/...         (written by STUDIO ST-4)
///       integrated/{target}/{filter}/...         (written by STUDIO ST-5)
///       processed/{target}/...                   (written by STUDIO ST-7, TIFF/PNG/JPEG)
///
/// Rig + session rationale:
///   - **Rig as top-level** means each optical chain (different scope,
///     camera, focal reducer) gets its own self-contained archive. Master
///     darks/biases/flats belong to a specific sensor at a specific
///     temperature setpoint and gain, they're not transferable. Putting
///     them under the rig prevents cross-contamination when the user
///     switches setups.
///   - **Session = astronomical night**. A capture started at 02:30 local
///     time still belongs to the previous evening's session. Computed
///     with a noon-to-noon rollover so the date in the folder name is
///     the date the night *started*, matching how astronomers describe
///     observation runs.
///   - **Calibration is per-rig and per-camera, never per-session**, so
///     masters can be reused across nights but never across sensors. Raw cal
///     frames accumulate in the same bucket regardless of which night
///     they were shot, then STUDIO ST-3 integrates them into masters.
///
/// The order of the first levels is a setting, <c>ImageFolderLayout</c>:
///
///   target-first        {rig}/{target}/lights/{yyyy-MM-dd}  (the shape above)
///   night-first         {rig}/{yyyyMMdd}/{target}/lights     (a night at a time)
///   night-first-dashed  {rig}/{yyyy-MM-dd}/{target}/lights
///
/// It moves lights, aux and stacked together, so a night stays one folder
/// whichever way round it is. Calibration is not affected: it stays rig-level
/// so masters outlive the night. Changing it does not move anything already
/// written; both shapes are indexed, since the library reads FITS headers
/// rather than path segments.
///
/// The sub-path is derived from IMAGETYP. The filename pattern still
/// controls just the leaf name. Pre-existing flat layouts keep being
/// indexed by the FrameLibraryService scan since it walks recursively.
/// </summary>
public class ImageWriterService {
    private readonly EquipmentManager _equip;
    private readonly ProfileService _profile;
    private readonly ILogger<ImageWriterService> _logger;
    private readonly GuideRunawayGuard? _guideGuard;

    private int _sessionFrameNumber;
    private string? _lastWrittenPath;

    public string? LastWrittenPath => _lastWrittenPath;
    public int SessionFrameCount => _sessionFrameNumber;

    /// <summary>Raised with the absolute path right after a frame is written to
    /// disk. The single post-save choke point — every SaveImage call site
    /// (sequence, live stack, flat wizard, ADV sequencer) funnels through here.
    /// Used by <see cref="StoragePushService"/> to auto-push to network storage.
    /// Handlers must be fast + non-throwing; the invocation is wrapped so a
    /// subscriber can never break a capture.</summary>
    public event Action<string>? ImageSaved;

    private readonly SkyCatalogService? _sky;
    private readonly PlateSolveService? _plateSolve;
    private readonly ActiveGuiderProvider? _guiders;

    public ImageWriterService(EquipmentManager equip, ProfileService profile,
        ILogger<ImageWriterService> logger,
        SkyCatalogService? sky = null, PlateSolveService? plateSolve = null,
        ActiveGuiderProvider? guiders = null, GuideRunawayGuard? guideGuard = null) {
        _guideGuard = guideGuard;
        _equip = equip;
        _profile = profile;
        _logger = logger;
        _sky = sky;
        _plateSolve = plateSolve;
        _guiders = guiders;
    }

    public void ResetSessionCounter() => _sessionFrameNumber = 0;

    /// <summary>True when an image output directory is configured. When false,
    /// <see cref="SaveImage"/> silently no-ops, so callers (e.g. the live stack)
    /// can surface a "frames not being saved — set an output folder" warning
    /// instead of dropping frames quietly.</summary>
    public bool HasOutputDir =>
        !string.IsNullOrWhiteSpace(_profile.Active.ImageOutputDir);

    /// <summary>Save the image to disk and return the resulting path, or null
    /// if disabled / output dir missing.</summary>
    public string? SaveImage(IImageData imageData,
        string? targetName = null,
        string imageType = "LIGHT",
        int gain = 0,
        bool stacked = false,
        double? focalLengthMmOverride = null,
        string? cameraName = null,
        string stackedFolderName = "stacked")
        => PrepareSave(imageData, targetName, imageType, gain, stacked,
                       focalLengthMmOverride, cameraName, stackedFolderName)?.Commit();

    /// <summary>
    /// A save whose file has been named and whose metadata is final, but whose
    /// bytes are not on disk yet. <see cref="Commit"/> writes them.
    ///
    /// The split exists for the sequencers: writing a 64 MB DSLR RAW to a
    /// Raspberry Pi's SD card takes 1 to 3 s, and the camera idled through it
    /// before the next exposure. Everything that must be taken at capture
    /// time happens in <see cref="PrepareSave"/> on the caller's thread: the
    /// target resolved from the current pointing, the WCS from the current
    /// mount position (a dither moves it right after the sub), the frame
    /// number and the file name. Only the write is left for later, so the
    /// file comes out byte for byte as a synchronous save would have.
    /// </summary>
    public sealed class PendingSave {
        private readonly ImageWriterService _owner;
        private readonly IImageData _image;
        private readonly string _format;
        private readonly bool _hasRaw;
        private readonly RotatorMetaData? _rotator;
        private bool _committed;

        /// <summary>Where <see cref="Commit"/> will write.</summary>
        public string Path { get; }
        /// <summary>The on-disk extension, ".arw", ".fits", ".xisf".</summary>
        public string Extension { get; }

        internal PendingSave(ImageWriterService owner, IImageData image, string path,
                string extension, string format, bool hasRaw, RotatorMetaData? rotator) {
            _owner = owner; _image = image; Path = path; Extension = extension;
            _format = format; _hasRaw = hasRaw; _rotator = rotator;
        }

        /// <summary>Write the file. Returns the path, or null when the write
        /// failed (logged). Safe to call once; later calls return the path
        /// without writing again.</summary>
        public string? Commit() {
            if (_committed) return Path;
            _committed = true;
            try {
                if (_hasRaw) {
                    File.WriteAllBytes(Path, ((IHasRawFile)_image).RawFileBytes!);
                    _owner._logger.LogInformation("Saved RAW ({Ext}): {Path}", Extension, Path);
                } else if (_format == "xisf") {
                    XISFWriter.Write(_image, Path, rotator: _rotator);
                    _owner._logger.LogInformation("Saved XISF: {Path}", Path);
                } else {
                    FITSWriter.Write(_image, Path, rotator: _rotator);
                    _owner._logger.LogInformation("Saved FITS: {Path}", Path);
                }
                _owner._lastWrittenPath = Path;
                // Fire-and-forget notify for auto-push to network storage. Wrapped
                // so a misbehaving subscriber never fails the capture.
                try { _owner.ImageSaved?.Invoke(Path); }
                catch (Exception ex) { _owner._logger.LogDebug(ex, "ImageSaved handler threw"); }
                FileCacheRelease.InBackground(Path, _owner._logger);
                return Path;
            } catch (Exception ex) {
                _owner._logger.LogError(ex, "Failed to save {Path}", Path);
                return null;
            }
        }
    }

    /// <summary>The capture-time half of <see cref="SaveImage"/>: resolve the
    /// target, enrich the metadata, pick the file name and the WCS, but do not
    /// write. Returns null when saving is disabled or the preparation failed
    /// (logged), the same cases in which <see cref="SaveImage"/> returns null.</summary>
    public PendingSave? PrepareSave(IImageData imageData,
        string? targetName = null,
        string imageType = "LIGHT",
        int gain = 0,
        bool stacked = false,
        double? focalLengthMmOverride = null,
        string? cameraName = null,
        string stackedFolderName = "stacked") {

        var profile = _profile.Active;
        var dir = profile.ImageOutputDir;
        if (string.IsNullOrWhiteSpace(dir)) {
            _logger.LogWarning("ImageWriter: no output folder configured — frame NOT saved. " +
                "Set an image output folder in the FILES tab to keep individual frames.");
            return null;
        }

        try {
            Directory.CreateDirectory(dir);

            // Multi-camera: stamp the CAPTURING camera's name on the frame (aux /
            // extra imagers know their own device) so both the FITS header
            // (CAMERAID / INSTRUME) and the per-camera output folder are correct,
            // not the main camera the metadata fallback would otherwise fill in.
            if (!string.IsNullOrWhiteSpace(cameraName))
                imageData.MetaData.Camera.Name = cameraName;

            // When the caller didn't supply a meaningful target name (LIVE
            // "(unnamed)", a blank AUTORUN target, etc.), auto-resolve the
            // most important catalog object in the camera FOV at the current
            // pointing — preferring the last successful plate solve — so the
            // saved-frame folder gets a real name instead of "Unknown".
            // Only for science frames (lights/snaps); calibration frames are
            // foldered by exposure/filter and have no sky target.
            targetName = ResolveTargetName(targetName, imageType, imageData, profile);

            WarnOnCroppedSensorFrame(imageData, imageType, stacked);
            EnrichMetadata(imageData, profile, targetName, imageType, gain);
            // Aux camera frames carry the aux optics' focal length (different
            // OTA than the main rig), so FOV/plate-solve metadata is correct.
            if (focalLengthMmOverride is > 0)
                imageData.MetaData.Telescope.FocalLength = focalLengthMmOverride.Value;
            _sessionFrameNumber++;

            // DSLR / mirrorless drivers attach the camera-native RAW
            // bytes via IHasRawFile. When present, the raw is the
            // authoritative on-disk artefact, we save it verbatim
            // instead of generating a FITS / XISF (which would only
            // hold the embedded JPEG we use for the live preview).
            var hasRaw = imageData is IHasRawFile rf
                         && rf.RawFileBytes != null
                         && !string.IsNullOrEmpty(rf.RawFileExtension);

            var format = (profile.ImageFormat ?? "fits").Trim().ToLowerInvariant();
            var extension = hasRaw
                ? ((IHasRawFile)imageData).RawFileExtension!
                : (format switch { "xisf" => ".xisf", _ => ".fits" });

            var pattern = string.IsNullOrWhiteSpace(profile.ImageNamePattern)
                ? "{target}_{camera}_{filter}_{exposure}s_g{gain}_{temp}C_{datetime}_{seq}"
                : profile.ImageNamePattern;
            var fileName = SubstitutePattern(pattern, imageData, _sessionFrameNumber) + extension;
            // Sanitise illegal filename characters
            foreach (var c in Path.GetInvalidFileNameChars()) fileName = fileName.Replace(c, '_');
            // Spaces aren't illegal but make for awkward paths/URLs; collapse
            // them to underscores so e.g. a "M 31" target writes M_31_... ,
            // matching the underscore convention SanitizeFolder uses on dirs.
            fileName = fileName.Replace(' ', '_');

            // Standard subdirectory layout, keeps lights / calibration /
            // STUDIO outputs separated so the post-processing pipeline can
            // find matching darks by exposure+gain (and flats by filter+gain)
            // without scanning every header. Frames also bucketed under the
            // active rig and the astronomical session date.
            var rigName = _profile.ActiveEquipmentProfile?.Name ?? "Default";
            // Multi-camera rig => bucket each camera's frames under its own name.
            // A single-camera rig keeps the existing {rig}/{target}/... layout.
            var activeRig = _profile.ActiveEquipmentProfile;
            var multiCamera = activeRig != null
                && (activeRig.AuxEnabled || activeRig.ExtraImagers.Any(i => i.Enabled));
            var sessionDate = SessionDateForLocal(imageData.MetaData.CreationTime.ToLocalTime());
            // User-requested stacked saves go into their own "stacked" folder
            // ({rig}/{target}/stacked/{session}) so the integrated master sits
            // beside that target's subs without being mixed in with them.
            var subDir = stacked
                ? BuildStackedSubDir(imageData, rigName, sessionDate, stackedFolderName,
                                     profile.ImageFolderLayout)
                : BuildSubDir(imageType, imageData, profile, rigName, sessionDate, multiCamera);
            var targetDir = string.IsNullOrEmpty(subDir) ? dir : Path.Combine(dir, subDir);
            Directory.CreateDirectory(targetDir);
            var fullPath = Path.Combine(targetDir, fileName);

            // Avoid clobber: append _N if exists
            int copy = 1;
            while (File.Exists(fullPath)) {
                var name = Path.GetFileNameWithoutExtension(fileName);
                fullPath = Path.Combine(targetDir, $"{name}_{copy++}{extension}");
            }

            RotatorMetaData? rotMeta = null;
            if (_equip.Rotator != null && _equip.Rotator.IsConnected) {
                var ang = _equip.Rotator.Position;
                rotMeta = new RotatorMetaData {
                    Name = _equip.Rotator.DeviceName,
                    Angle = double.IsNaN(ang) ? 0 : ang
                };
            }

            // The WCS is taken now, from the pointing the frame was shot at;
            // a RAW is written verbatim and carries none.
            var toWrite = hasRaw ? imageData
                : WithCaptureWcs(imageData, imageType, stacked, focalLengthMmOverride);
            return new PendingSave(this, toWrite, fullPath, extension, format, hasRaw, rotMeta);
        } catch (Exception ex) {
            _logger.LogError(ex, "Failed to prepare a save in {Dir}", dir);
            return null;
        }
    }

    internal IImageData WithCaptureWcs(IImageData image, string imageType, bool stacked,
            double? focalLengthOverride) {
        if (image.Properties.Wcs != null || stacked || focalLengthOverride.HasValue
                || (!string.IsNullOrWhiteSpace(image.MetaData.Exposure.ImageType)
                    && !IsWcsScienceFrame(image.MetaData.Exposure.ImageType))
                || !IsWcsScienceFrame(imageType)) return image;
        var calibration = _plateSolve?.CaptureCalibration;
        var context = CaptureWcsContext.Create(_equip, _profile, image);
        if (calibration == null || context == null) return image;
        var wcs = calibration.ForFrame(context,
            context.Telescope.RightAscension, context.Telescope.Declination);
        return wcs == null ? image : new BaseImageData(image.Data,
            image.Properties with { Wcs = wcs }, image.MetaData);
    }

    private static bool IsWcsScienceFrame(string? type) =>
        string.Equals(type, "LIGHT", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "Light Frame", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "SNAP", StringComparison.OrdinalIgnoreCase);

    /// <summary>Warn when a science frame came back smaller than the sensor.
    ///
    /// A camera ROI is a VIDEO-only concept here, so a light/dark/flat/bias
    /// narrower than the full read is a stale ROI leaking into the capture, not
    /// a choice. Nothing used to notice: such a frame is named, foldered and
    /// headed exactly like a good one, and only refuses to stack weeks later.
    /// Field 2026-09-06: an SV605CC delivered 68 consecutive lights at 3000x3006
    /// of its 3008x3008 sensor, over 72 minutes, in silence.
    ///
    /// Scoped to the frame types that are by definition a full read of the MAIN
    /// camera. AUX / SNAP / MASTER saves also come through here carrying another
    /// sensor's frames (aux, guide scope) or an integration whose size is the
    /// stacker's business.</summary>
    private void WarnOnCroppedSensorFrame(IImageData imageData, string imageType, bool stacked) {
        if (stacked || !IsFullSensorFrameType(imageType)) return;
        var cam = _equip.Camera;
        if (cam == null || !cam.IsConnected) return;
        var bin = Math.Max(1, cam.BinX);
        // The driver's own CCD_INFO is the first reference, and the sensor size
        // configured on the rig is the second. Both are needed: a driver that
        // republishes CCD_INFO as the CURRENT region makes the first agree with
        // the crop, and then a check built only on it goes quiet -- which is
        // what a 5472x3672 night off a 5496x3672 IMX183 looked like, with no
        // warning anywhere. The rig's number is the operator's statement about
        // the sensor, so it does not move when a region does.
        //
        // The rig's number only counts when it describes THIS camera, though.
        // It is filled by the DSLR picker, and it stays on the rig when the
        // camera changes: a rig that once held a Canon R8 kept 6000x4000 after
        // it moved to an SV605CC (3008x3008), and every correct light of that
        // night was reported as a crop of a sensor it never had.
        var rigMaxX = _profile?.ActiveEquipmentProfile?.CameraMaxX ?? 0;
        var rigMaxY = _profile?.ActiveEquipmentProfile?.CameraMaxY ?? 0;
        if (!RigSensorDescribesCamera(rigMaxX, rigMaxY, cam.MaxX, cam.MaxY)) { rigMaxX = 0; rigMaxY = 0; }
        int fullW = Math.Max(cam.MaxX, rigMaxX) / bin;
        int fullH = Math.Max(cam.MaxY, rigMaxY) / bin;
        int w = imageData.Properties.Width, h = imageData.Properties.Height;
        if (!IsCroppedSensorFrame(w, h, fullW, fullH)) return;
        _logger.LogWarning(
            "{Type} frame is {W}x{H} but {Device} should read out {FullW}x{FullH} at bin {Bin} " +
            "(driver says {DrvX}x{DrvY}, rig says {RigX}x{RigY}): the capture is being cropped, " +
            "either by a region left in the driver or by the driver aligning the one we asked for. " +
            "Reconnect the camera (or set the VIDEO FOV back to the full sensor) before the whole " +
            "run is shot this way.",
            imageType, w, h, cam.DeviceName, fullW, fullH, bin,
            cam.MaxX, cam.MaxY, rigMaxX, rigMaxY);
    }

    /// <summary>The bigger of two sensor readings, ignoring a zero or negative
    /// one (a driver that has not published its geometry, or a rig field the
    /// operator never filled in).</summary>
    internal static int LargerSensorSide(int a, int b) => Math.Max(a > 0 ? a : 0, b > 0 ? b : 0);

    /// <summary>Does the sensor size stored on the rig describe the camera that
    /// is connected? Yes when the camera reports none (the DSLR case the field
    /// exists for), or when both sides are within 2% of what the driver
    /// reports, which still lets the rig expose a driver that republished its
    /// sensor as a slightly smaller region (5472 of 5496). A size from another
    /// camera, left behind when the rig's camera changed, is not.</summary>
    internal static bool RigSensorDescribesCamera(int rigX, int rigY, int camX, int camY) {
        if (rigX <= 0 || rigY <= 0) return false;
        if (camX <= 0 || camY <= 0) return true;
        return Math.Abs(rigX - camX) <= camX * 0.02 && Math.Abs(rigY - camY) <= camY * 0.02;
    }

    /// <summary>Last-resort FITS OFFSET for a backend that did not stamp the
    /// frame itself: what the camera reports it is running at. 0 means "write
    /// no card".
    ///
    /// Deliberately NOT the rig's configured offset. The rig records what a
    /// panel asked for, which is a different thing from what the sensor ran
    /// at: with the panel's field at 0 nothing was asked for at all, and on a
    /// camera whose driver exposes no offset control the request never went
    /// anywhere. Stamping the request is how a frame taken at 300 came to be
    /// labelled 50 (issue #26).</summary>
    internal static int ResolveHeaderOffset(int? driverOffset)
        => driverOffset is > 0 ? driverOffset.Value : 0;

    /// <summary>True when the delivered frame is smaller than the sensor read.
    /// A zero or negative sensor size means the driver has not published its
    /// geometry, which is not evidence of a crop.</summary>
    internal static bool IsCroppedSensorFrame(int width, int height, int fullWidth, int fullHeight)
        => fullWidth > 0 && fullHeight > 0 && (width < fullWidth || height < fullHeight);

    /// <summary>Frame types that are, by definition, a full read of the main
    /// sensor. Accepts both the short forms ("LIGHT") and the FITS IMAGETYP
    /// spellings ("Light Frame") that reach this method.</summary>
    internal static bool IsFullSensorFrameType(string? imageType) {
        // Blank and null are the same statement -- the caller did not say --
        // and both mean a light here. They used to differ: null defaulted to
        // LIGHT while "" fell through every prefix test and disabled the check.
        var t = (string.IsNullOrWhiteSpace(imageType) ? "LIGHT" : imageType).Trim().ToUpperInvariant();
        return t.StartsWith("LIGHT") || t.StartsWith("DARK")
            || t.StartsWith("BIAS") || t.StartsWith("FLAT");
    }

    /// <summary>Names that mean "no real target" and should trigger an
    /// auto-resolve from the sky position.</summary>
    private static readonly HashSet<string> PlaceholderTargetNames =
        new(StringComparer.OrdinalIgnoreCase) {
            "unnamed", "(unnamed)", "unknown", "default", "target", "none", "n/a", "na"
        };

    /// <summary>
    /// Resolve a meaningful target name for a science frame about to be saved.
    /// If the caller already supplied a real name it's kept; otherwise the most
    /// important catalog object inside the camera FOV at the current pointing is
    /// used — preferring a recent successful plate solve over the mount's
    /// open-loop coordinates. Keeps capture folders named (e.g. "M_42") instead
    /// of "Unknown". Returns the original value when nothing can be resolved.
    /// </summary>
    private string? ResolveTargetName(string? targetName, string imageType,
        IImageData imageData, UserProfile profile) {

        var trimmed = (targetName ?? "").Trim();
        if (!string.IsNullOrEmpty(trimmed) && !PlaceholderTargetNames.Contains(trimmed))
            return trimmed;   // caller gave a real name — respect it

        // Only science frames carry a sky target; calibration frames are
        // foldered by exposure/filter and have no object.
        var typeUpper = (imageType ?? "LIGHT").Trim().ToUpperInvariant();
        if (typeUpper is "DARK" or "BIAS" or "FLAT" or "DARKFLAT") return targetName;
        if (_sky == null) return targetName;

        // Pointing: mount RA/Dec when connected, plus the last successful solve.
        double? ra = null, dec = null;
        var tel = _equip.Telescope;
        bool mountOk = tel != null && tel.IsConnected
            && !double.IsNaN(tel.RightAscension) && !double.IsNaN(tel.Declination);
        if (mountOk) { ra = tel!.RightAscension; dec = tel.Declination; }

        var solve = _plateSolve?.LastSuccessfulSolve;
        if (solve != null) {
            // Prefer the solve when there's no mount reading, or when it agrees
            // with the mount pointing (it's the solve for THIS field, tighter
            // than open-loop coords). A stale solve on another target is
            // rejected by the 5° separation gate.
            if (!mountOk) { ra = solve.RaHours; dec = solve.DecDeg; }
            else if (AngularSepDeg(ra!.Value, dec!.Value, solve.RaHours, solve.DecDeg) <= 5.0) {
                ra = solve.RaHours; dec = solve.DecDeg;
            }
        }

        if (ra == null || dec == null) return targetName;

        double fovRadius = ComputeFovRadiusDeg(imageData);
        try {
            var hit = _sky.Identify(ra.Value, dec.Value, fovRadius);
            var name = hit?.Object?.Name;
            if (!string.IsNullOrWhiteSpace(name)) {
                _logger.LogInformation(
                    "Auto-resolved capture target '{Name}' at RA={Ra:F3}h Dec={Dec:F2}° (FOV r={Fov:F2}°)",
                    name, ra, dec, fovRadius);
                return name!.Trim();
            }
        } catch (Exception ex) {
            _logger.LogDebug(ex, "Target auto-resolve failed");
        }
        return targetName;
    }

    /// <summary>Half the larger camera FOV dimension (degrees) from the active
    /// rig focal length + camera pixel size + image dimensions. Falls back to
    /// 1° when the geometry isn't known.</summary>
    private double ComputeFovRadiusDeg(IImageData imageData) {
        try {
            double fl = _profile.ActiveEquipmentProfile?.FocalLengthMm ?? 0;
            double pix = _equip.Camera?.PixelSizeY ?? _equip.Camera?.PixelSizeX ?? 0;
            int w = imageData.Properties.Width, h = imageData.Properties.Height;
            if (fl > 0 && pix > 0 && w > 0 && h > 0) {
                double wmm = pix * w / 1000.0, hmm = pix * h / 1000.0;
                double fovW = 2.0 * Math.Atan(wmm / (2.0 * fl)) * (180.0 / Math.PI);
                double fovH = 2.0 * Math.Atan(hmm / (2.0 * fl)) * (180.0 / Math.PI);
                double r = Math.Max(fovW, fovH) / 2.0;
                if (r > 0 && r < 20) return r;
            }
        } catch { /* fall through to default */ }
        return 1.0;
    }

    /// <summary>Great-circle separation in degrees. RA in hours, Dec in degrees.</summary>
    private static double AngularSepDeg(double ra1H, double dec1D, double ra2H, double dec2D) {
        double D2R = Math.PI / 180.0;
        double ra1 = ra1H * 15.0 * D2R, ra2 = ra2H * 15.0 * D2R;
        double d1 = dec1D * D2R, d2 = dec2D * D2R;
        double dRa = ra2 - ra1, dDec = d2 - d1;
        double a = Math.Sin(dDec / 2) * Math.Sin(dDec / 2)
                 + Math.Cos(d1) * Math.Cos(d2) * Math.Sin(dRa / 2) * Math.Sin(dRa / 2);
        return 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a)) / D2R;
    }

    /// <summary>Fill <see cref="ImageMetaData.Guiding"/> from the guide steps
    /// recorded inside this frame's exposure window. No-ops when the frame
    /// already carries stats, when no guider is attached, or when the exposure
    /// time is unknown — the header then simply omits the guiding keys rather
    /// than claiming a zero RMS, which would read as perfect tracking.</summary>
    private void StampGuiding(ImageMetaData m) {
        if (m.Guiding.SampleCount > 0) return;
        var guider = _guiders?.Active;
        if (guider == null || !guider.IsConnected) return;
        var exposureSec = m.Exposure.ExposureTime;
        if (!(exposureSec > 0)) return;
        try {
            var end = m.CreationTime;
            var start = end.AddSeconds(-exposureSec);
            m.Guiding = GuidingStatsCollector.Summarise(
                guider.SnapshotSteps(), start, end, guider.Backend);
            // Mark the frame if the session was in a rough spell while it was
            // exposing. An unattended run does not stop for this; the mark is
            // what lets grading act on it afterwards.
            if (_guideGuard is { Degraded: true }) {
                m.Guiding.Degraded = true;
                m.Guiding.BaselineArcsec = _guideGuard.BaselineRmsArcsec ?? 0;
                _guideGuard.NoteDegradedFrame();
            }
        } catch (Exception ex) {
            // A header nicety must never cost a frame.
            _logger.LogDebug(ex, "Guiding stats for the frame header failed");
        }
    }

    private void EnrichMetadata(IImageData imageData, UserProfile profile,
        string? targetName, string imageType, int gain) {
        var m = imageData.MetaData;

        // Exposure
        if (string.IsNullOrEmpty(m.Exposure.ImageType)) m.Exposure.ImageType = imageType;
        m.Exposure.ExposureNumber = _sessionFrameNumber + 1;

        // Camera gain. Priority: whatever the capture already stamped >
        // the explicit gain arg from the caller > the live value read off
        // the connected camera. That last fallback is the fix for GAIN
        // missing from some saved FITS: several save paths don't pass a
        // gain (flat wizard, live-stack auto-save, client-saved stacks)
        // AND not every camera driver stamps Gain into the per-frame
        // metadata, so without reading the connected camera those frames
        // ended up with no GAIN header. (FITSWriter only emits GAIN when
        // it's non-zero, so a genuine 0-gain capture still omits it.)
        //
        // A camera that works in ISO is the exception: it has no analogue gain,
        // so the caller's gain argument there is only the capture panel's
        // gain field, which a DSLR never used, and it went into every frame as
        // GAIN=100. Its frames get the camera's own reported gain (the vendor
        // SDK drivers report ISO there) and an ISOSPEED card instead.
        var isoCam = _equip.Camera is { IsConnected: true } icam && icam.Capabilities.SupportsIso
            ? icam : null;
        if (m.Camera.Gain == 0) {
            if (gain > 0 && isoCam == null) m.Camera.Gain = gain;
            else if (_equip.Camera is { IsConnected: true } gcam && gcam.Gain > 0)
                m.Camera.Gain = gcam.Gain;
        }
        // ISO: the capture stamps the value its driver reported; this fills a
        // frame from a path that stamps nothing, from the connected camera.
        if (m.Camera.Iso == 0 && isoCam != null && isoCam.SelectedIso > 0)
            m.Camera.Iso = isoCam.SelectedIso;
        // No sensor temperature: a DSLR over gphoto reports 0 or nothing. Mark
        // it unknown (NaN) so the name leaves the temperature out instead of
        // saying 0C; the FITS writer already omits CCD-TEMP for it. A cooled
        // camera at 0 °C keeps its reading.
        if (TemperatureUnknown(m.Camera.Temperature, MainCameraIsCooled(m.Camera.Name)))
            m.Camera.Temperature = double.NaN;
        // Camera offset. The capture paths stamp this themselves, from the
        // settings they actually applied; this is only the gap-filler for a
        // backend that stamps nothing. FITSWriter emits OFFSET when non-zero,
        // matching the GAIN behaviour.
        if (m.Camera.Offset == 0) {
            m.Camera.Offset = ResolveHeaderOffset(
                _equip.Camera is { IsConnected: true } ocam ? ocam.DriverOffset : null);
        }

        // How the mount tracked DURING this exposure, so the night's subs can
        // be sorted by guiding and the effect on the stars judged from the
        // files. Scoped to the exposure window on purpose: the guider's own
        // running RMS covers the whole session, so one gust would drag every
        // frame's number down equally and the correlation would be lost.
        // CreationTime is stamped when the frame arrives, so the window ends
        // there and reaches back one exposure.
        StampGuiding(m);
        // Camera identity, same gap: fill from the connected camera when
        // the capture didn't stamp a name (drives CAMERAID / INSTRUME).
        if (string.IsNullOrEmpty(m.Camera.Name)
                && _equip.Camera is { IsConnected: true } ncam)
            m.Camera.Name = ncam.DeviceName;

        // Bayer pattern, same gap class — this is the fix for OSC frames
        // that occasionally save WITHOUT a BAYERPAT card and reopen as
        // "mono" (raw mosaic shown in the editor). Two distinct holes
        // funnel through this one chokepoint:
        //   (1) The ASI native SDK adapter only stamps
        //       Properties.BayerPattern, never MetaData.Camera.BayerPattern,
        //       yet both FITSWriter and XISFWriter emit BAYERPAT from the
        //       MetaData side — so ASI OSC saves never carried the card.
        //   (2) INDI OSC drivers advertise the CFA via the CCD_CFA property
        //       (read live per frame); when that property is momentarily
        //       absent (right after a reconnect / driver re-publish) a frame
        //       comes back with BayerPattern=None even on a colour sensor.
        // Priority: trust the frame's own Properties pattern first; fall
        // back to the per-rig override the operator configured for a driver
        // that mis-reports / omits the CFA. The override here is the native
        // (unflipped) sensor pattern: the relay's VerticalFlip row-shift is
        // a wire/display-only concern and the on-disk buffer is in native
        // orientation, so it must NOT be row-shifted.
        if (m.Camera.BayerPattern == BayerPatternEnum.None) {
            var effective = imageData.Properties.BayerPattern;
            if (effective == BayerPatternEnum.None)
                effective = ParseBayerOverride(
                    _profile.ActiveEquipmentProfile?.BayerPatternOverride)
                    ?? BayerPatternEnum.None;
            if (effective != BayerPatternEnum.None) {
                m.Camera.BayerPattern = effective;
                m.Camera.SensorType = effective switch {
                    BayerPatternEnum.RGGB => SensorType.RGGB,
                    BayerPatternEnum.BGGR => SensorType.BGGR,
                    BayerPatternEnum.GBRG => SensorType.GBRG,
                    BayerPatternEnum.GRBG => SensorType.GRBG,
                    _ => m.Camera.SensorType
                };
            }
        }

        // Telescope, focal length comes from the *active rig* (a per-rig
        // optic property), falling back to the legacy profile value only if
        // no rigs have been set up.
        if (_equip.Telescope != null && _equip.Telescope.IsConnected) {
            var rig = _profile.ActiveEquipmentProfile;
            var rigFocalLen = rig?.FocalLengthMm ?? 0;
            var focalLength = rigFocalLen > 0 ? rigFocalLen : profile.FocalLengthMm;
            m.Telescope.Name = _equip.Telescope.DeviceName;
            // OTA brand+model is a per-rig optic property kept distinct from the
            // mount device name (TELESCOP); it drives the "OTA" FITS/XISF keyword.
            var ota = string.Join(" ", new[] {
                rig?.TelescopeBrand ?? "",
                rig?.TelescopeModel ?? ""
            }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
            if (!string.IsNullOrWhiteSpace(ota))
                m.Telescope.OpticalTube = ota;
            m.Telescope.FocalLength = focalLength;
            if (focalLength > 0 && profile.SensorWidthMm > 0)
                m.Telescope.FocalRatio = focalLength /
                    Math.Max(profile.SensorWidthMm, 1);
            double ra = _equip.Telescope.RightAscension, dec = _equip.Telescope.Declination;
            if (double.IsFinite(ra) && double.IsFinite(dec)) {
                m.Telescope.RightAscension = ra;
                m.Telescope.Declination = dec;
            }
            var (scopeAlt, scopeAz) = MountHorizontal.Of(_equip.Telescope,
                _profile.Active.Latitude, _profile.Active.Longitude, DateTime.UtcNow);
            m.Telescope.Altitude = Safe(scopeAlt);
            m.Telescope.Azimuth = Safe(scopeAz);
            m.Telescope.SideOfPier = _equip.Telescope.SideOfPier;
        }

        // Filter wheel. Only a CONNECTED one says which filter is in the light
        // path: a wheel the rig names but that is not connected answered with
        // the last name it knew, and a DSLR dark with no wheel on the scope
        // came out FILTER='G'.
        if (_equip.FilterWheel is { IsConnected: true }) {
            m.FilterWheel.Name = _equip.FilterWheel.DeviceName;
            m.FilterWheel.Filter = _equip.FilterWheel.CurrentFilterName ?? "";
            m.FilterWheel.Position = _equip.FilterWheel.Position;
            if (string.IsNullOrEmpty(m.Exposure.Filter))
                m.Exposure.Filter = _equip.FilterWheel.CurrentFilterName ?? "";
        } else {
            // No filter wheel: stamp the active rig's fixed "Attached Filter"
            // code (a screwed-in LP / narrowband filter) so the FITS FILTER
            // keyword and the {filter} filename token still record it.
            var attached = _profile.ActiveEquipmentProfile?.AttachedFilter;
            if (string.IsNullOrEmpty(m.Exposure.Filter)
                    && !string.IsNullOrEmpty(attached))
                m.Exposure.Filter = attached;
        }

        // Focuser
        if (_equip.Focuser != null) {
            m.Focuser.Name = _equip.Focuser.DeviceName;
            m.Focuser.Position = _equip.Focuser.Position;
            var t = _equip.Focuser.Temperature;
            m.Focuser.Temperature = double.IsNaN(t) ? 0 : t;
        }

        // Weather
        if (_equip.Weather != null && _equip.Weather.IsConnected) {
            m.Weather.Temperature = Safe(_equip.Weather.Temperature);
            m.Weather.Humidity = Safe(_equip.Weather.Humidity);
            m.Weather.DewPoint = Safe(_equip.Weather.DewPoint);
            m.Weather.Pressure = Safe(_equip.Weather.Pressure);
            m.Weather.SkyQuality = Safe(_equip.Weather.SkyQuality);
        }

        // Observer / site
        m.Observer.Latitude = profile.Latitude;
        m.Observer.Longitude = profile.Longitude;
        m.Observer.Elevation = profile.Altitude;

        // Target
        if (!string.IsNullOrEmpty(targetName)) {
            m.Target.Name = targetName;
            // If telescope is slewed to a target, use its current coords as planned
            if (m.Telescope.HasCoordinates && !m.Target.HasCoordinates) {
                m.Target.RightAscension = m.Telescope.RightAscension;
                m.Target.Declination = m.Telescope.Declination;
            }
        }
    }

    private static double Safe(double v) => double.IsNaN(v) || double.IsInfinity(v) ? 0 : v;

    /// <summary>Parse a per-rig Bayer override string into a concrete
    /// pattern, or null when it's empty / "Auto" / "None" / unrecognised
    /// (in which case the caller leaves the pattern untouched). Mirrors the
    /// parsing rules in <c>ImageRelayService.ResolveBayerOverride</c> so the
    /// saved file and the live display agree on the sensor pattern.</summary>
    private static BayerPatternEnum? ParseBayerOverride(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (string.Equals(raw, "Auto", StringComparison.OrdinalIgnoreCase)) return null;
        if (Enum.TryParse<BayerPatternEnum>(raw, ignoreCase: true, out var p)
                && p != BayerPatternEnum.None
                && p != BayerPatternEnum.Auto) {
            return p;
        }
        return null;
    }

    /// <summary>
    /// Pick the structured subdirectory under ImageOutputDir for a frame
    /// based on the active rig + IMAGETYP. Lights live under
    /// {rig}/{target}/lights/{session}; calibration frames are
    /// grouped by the keys that matter for matching them to lights later
    /// (exposure + gain for darks, gain for bias, filter + gain for
    /// flats). Calibration is rig-level (no session bucket) so masters
    /// can be reused across nights.
    ///
    /// <para>The TARGET comes before the kind of frame, so everything shot on
    /// one object sits together: {rig}/IC_4592/lights, /aux, /stacked. The
    /// other order scattered one night's work across sibling trees.</para>
    ///
    /// <para>Lights are NOT foldered by filter. The filename carries the
    /// filter (the default pattern has {filter} in it) and so does the FITS
    /// header, which is where STUDIO reads it from, so the directory level
    /// only added depth to click through. Flats keep theirs: there it is not
    /// a label but the key a master is matched on.</para>
    ///
    /// <para>Frames already on disk are not moved. An existing install keeps
    /// writing new frames under the new shape and the old folders stay where
    /// they are; STUDIO indexes both, since it reads FITS headers rather than
    /// path segments.</para>
    /// </summary>
    public static string BuildSubDir(string imageType, IImageData img, UserProfile profile,
                                     string rigName, DateTime sessionDate, bool multiCamera = false) {
        var m = img.MetaData;
        var typeUpper = (imageType ?? "LIGHT").Trim().ToUpperInvariant();
        var rig      = SanitizeFolder(string.IsNullOrEmpty(rigName) ? "Default" : rigName);
        var filter   = SanitizeFolder(string.IsNullOrEmpty(m.Exposure.Filter) ? "L" : m.Exposure.Filter);
        var gainTag  = GainTag(m);
        var exposure = m.Exposure.ExposureTime;

        var layout = ParseFolderLayout(profile?.ImageFolderLayout);
        var target = SanitizeFolder(string.IsNullOrEmpty(m.Target.Name) ? "Unknown" : m.Target.Name);

        // Calibration is grouped by CAMERA first: a dark is a property of the
        // sensor that took it, and a rig can carry more than one (the imager,
        // the aux camera, and several on a multi-imager rig). Without this
        // level two cameras on one rig at the same exposure and gain drop
        // their darks into the same folder, and the only thing telling them
        // apart is a header. The camera is part of the MATCH now as well;
        // this level is so a human can find the right masters in a library.
        var camera = SanitizeFolder(string.IsNullOrWhiteSpace(m.Camera.Name) ? "Unknown" : m.Camera.Name);
        var cal = Path.Combine("calibration", camera);

        var subPath = typeUpper switch {
            "DARK"      => Path.Combine(cal, "dark",
                            FormattableString.Invariant($"{exposure:0.##}s_{gainTag}")),
            "BIAS"      => Path.Combine(cal, "bias", gainTag),
            "DARKFLAT"  => Path.Combine(cal, "darkflat",
                            FormattableString.Invariant($"{exposure:0.##}s_{gainTag}")),
            "FLAT"      => Path.Combine(cal, "flat",
                            FormattableString.Invariant($"{filter}_{gainTag}")),
            // PREVIEW-tab snaps live in their own tree so they don't
            // mix with the science lights from a sequence. Folder is
            // {rig}/snaps/{filter}_{session-date}/{snap_NNNN}.fits. No target
            // to lead with (a snap is a test shot), and the filter is part of
            // the folder NAME here rather than a level of its own.
            "SNAP"      => Path.Combine("snaps",
                            FormattableString.Invariant(
                                $"{filter}_{sessionDate:yyyy-MM-dd}")),
            // Auxiliary (second) camera frames sit beside the main camera's
            // lights under the same target, in their own aux/ folder so the
            // two never mix.
            "AUX"       => TargetKindPath(layout, target, "aux", sessionDate),
            _           => TargetKindPath(layout, target, "lights", sessionDate)
        };
        // Multi-camera rig: give each camera its own tree under the rig
        // ({rig}/{camera}/{target}/...) so frames from different cameras never
        // collide and the camera is obvious from the path. Single-camera rigs
        // keep the flat {rig}/{target}/... layout.
        if (multiCamera && !string.IsNullOrWhiteSpace(m.Camera.Name))
            return Path.Combine(rig, SanitizeFolder(m.Camera.Name), subPath);
        return Path.Combine(rig, subPath);
    }

    /// <summary>Subdirectory for planetary recordings and their stacks:
    /// <c>{rig}/{target}/planetary</c>, or <c>{rig}/planetary</c> when the clip
    /// was shot without naming a target.
    ///
    /// <para>These used to be written to <c>planetary/</c> at the capture root,
    /// outside the per-rig tree every other output uses. With two rigs the
    /// clips from both piled into one folder, and the reason the rig is the top
    /// level applies here as much as anywhere: a SER from a 2600MC on a
    /// refractor has nothing to do with one from a 585MC on a Newtonian.</para>
    ///
    /// <para>Stacks follow for free: the stacker writes into
    /// <c>{folder of the SER}/stacked</c>, so moving the recordings moves their
    /// results with them.</para></summary>
    public static string BuildPlanetarySubDir(string rigName, string? target = null) {
        var rig = SanitizeFolder(string.IsNullOrEmpty(rigName) ? "Default" : rigName);
        return string.IsNullOrWhiteSpace(target)
            ? Path.Combine(rig, "planetary")
            : Path.Combine(rig, SanitizeFolder(target), "planetary");
    }

    /// <summary>Subdirectory for a user-requested stacked master:
    /// {rig}/{target}/stacked/{session}, beside that target's lights so the
    /// integrated result is where its subs are, without being mixed in with
    /// them. No filter level, for the same reason lights have none: the
    /// filename and the header both carry it.</summary>
    public static string BuildStackedSubDir(IImageData img, string rigName, DateTime sessionDate,
                                            string folderName = "stacked", string? folderLayout = null) {
        var m = img.MetaData;
        var rig    = SanitizeFolder(string.IsNullOrEmpty(rigName) ? "Default" : rigName);
        var target = SanitizeFolder(string.IsNullOrEmpty(m.Target.Name) ? "Unknown" : m.Target.Name);
        var folder = SanitizeFolder(string.IsNullOrEmpty(folderName) ? "stacked" : folderName);
        return Path.Combine(rig, TargetKindPath(ParseFolderLayout(folderLayout), target, folder, sessionDate));
    }

    /// <summary>The three folder layouts the capture root can use.</summary>
    public enum FolderLayout {
        /// <summary>{target}/{kind}/{yyyy-MM-dd}: everything ever shot on one
        /// object under one folder. The original, and still the default. Its
        /// date format does not change, or an existing install would start
        /// writing beside its own folders instead of into them.</summary>
        TargetFirst,
        /// <summary>{yyyyMMdd}/{target}/{kind}: a night at a time, the way an
        /// ASIAIR card reads, with the compact date that sorts by itself in
        /// any file manager.</summary>
        NightFirst,
        /// <summary>{yyyy-MM-dd}/{target}/{kind}: the same, with the dashes.</summary>
        NightFirstDashed
    }

    public static FolderLayout ParseFolderLayout(string? value) => (value ?? "").Trim().ToLowerInvariant() switch {
        "night-first"        => FolderLayout.NightFirst,
        "night-first-dashed" => FolderLayout.NightFirstDashed,
        // The dashed shape was called -iso while this was being built. Nothing
        // shipped with it, but a profile written in between still reads.
        "night-first-iso"    => FolderLayout.NightFirstDashed,
        _                    => FolderLayout.TargetFirst
    };

    /// <summary>
    /// The part of the path below the rig for frames that belong to a target
    /// on a night: lights, aux and stacked. Calibration does not come through
    /// here, it is rig-level by design so masters outlive the night.
    ///
    /// <para>The night folder is the astronomical night (noon rollover), not
    /// the calendar day, so frames taken either side of midnight stay in one
    /// folder. That is the whole point of putting the date in the path.</para>
    /// </summary>
    public static string TargetKindPath(FolderLayout layout, string target, string kind, DateTime sessionDate) {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return layout switch {
            FolderLayout.NightFirst       => Path.Combine(sessionDate.ToString("yyyyMMdd", inv), target, kind),
            FolderLayout.NightFirstDashed => Path.Combine(sessionDate.ToString("yyyy-MM-dd", inv), target, kind),
            _                             => Path.Combine(target, kind, sessionDate.ToString("yyyy-MM-dd", inv))
        };
    }

    /// <summary>Subdirectory for the readable log of a capture run:
    /// <c>{rig}/logs/{yyyy-MM-dd}</c> with the target-first layout, and
    /// <c>{rig}/{night}/logs</c> with the night-first ones, so the log of a
    /// night sits with that night's frames and travels to the storage target
    /// with them. Written even when the run never saved a frame.</summary>
    public static string SessionLogSubDir(string rigName, string? folderLayout, DateTime sessionDate) {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var rig = SanitizeFolder(string.IsNullOrEmpty(rigName) ? "Default" : rigName);
        var sub = ParseFolderLayout(folderLayout) switch {
            FolderLayout.NightFirst       => Path.Combine(sessionDate.ToString("yyyyMMdd", inv), "logs"),
            FolderLayout.NightFirstDashed => Path.Combine(sessionDate.ToString("yyyy-MM-dd", inv), "logs"),
            _                             => Path.Combine("logs", sessionDate.ToString("yyyy-MM-dd", inv))
        };
        return Path.Combine(rig, sub);
    }

    /// <summary>
    /// Map a local timestamp to its astronomical session date, the date
    /// the *evening* started. A capture at 02:30 local time still belongs
    /// to the previous evening's session, so the rollover is local noon.
    /// This matches how observers describe sessions ("the night of May
    /// 21st" runs from May 21 sunset through May 22 sunrise).
    /// </summary>
    public static DateTime SessionDateForLocal(DateTime local) =>
        (local.Hour < 12 ? local.AddDays(-1) : local).Date;

    private static string SanitizeFolder(string s) {
        if (string.IsNullOrWhiteSpace(s)) return "Unknown";
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        // Also normalise spaces to underscore so paths stay shell-safe.
        return s.Replace(' ', '_');
    }

    /// <summary>"g120" for a camera with analogue gain, "iso1600" for one that
    /// works in ISO (a DSLR has no gain, and its frames were named and filed
    /// under "g0").</summary>
    internal static string GainTag(ImageMetaData m) =>
        UsesIso(m)
            ? "iso" + m.Camera.Iso.ToString(CultureInfo.InvariantCulture)
            : "g" + m.Camera.Gain.ToString(CultureInfo.InvariantCulture);

    private static bool UsesIso(ImageMetaData m) => m.Camera.Gain == 0 && m.Camera.Iso > 0;

    /// <summary>Whether a frame's sensor temperature is no reading at all:
    /// NaN, or exactly 0 from a camera without a cooler (a DSLR over gphoto
    /// publishes 0). A cooled camera can genuinely sit at 0 °C.</summary>
    internal static bool TemperatureUnknown(double tempC, bool cooledCamera) =>
        double.IsNaN(tempC) || (!cooledCamera && Math.Abs(tempC) < 0.001);

    /// <summary>True when the frame came from the connected main camera and
    /// that camera has a cooler.</summary>
    private bool MainCameraIsCooled(string? frameCamera) =>
        _equip.Camera is { IsConnected: true } cam
        && cam.Capabilities.SupportsCooler
        && (string.IsNullOrEmpty(frameCamera) || string.Equals(cam.DeviceName, frameCamera, StringComparison.Ordinal));

    // Stands in for a token with nothing to say (no filter on the light path),
    // so the token and the separator before it can be removed together.
    private const char Nothing = '\u0001';

    internal static string SubstitutePattern(string pattern, IImageData img, int seq) {
        var m = img.MetaData;
        var now = m.CreationTime.ToLocalTime();
        // A DSLR's frames say iso1600 where a gain camera's say g120: the
        // default pattern's literal "g{gain}" becomes "iso{iso}".
        if (UsesIso(m)) pattern = pattern.Replace("g{gain}", "iso{iso}");
        // No temperature reading: the token goes, and the default pattern's
        // literal "C" after it with it.
        bool noTemp = double.IsNaN(m.Camera.Temperature);
        if (noTemp) pattern = pattern.Replace("{temp}C", "{temp}");
        string Token(string key) => key switch {
            "target"    => string.IsNullOrEmpty(m.Target.Name) ? "Unknown" : m.Target.Name,
            // No filter wheel and no attached filter: nothing in the name. It
            // used to say "L", a filter that was not there either.
            "filter"    => string.IsNullOrEmpty(m.Exposure.Filter) ? Nothing.ToString() : m.Exposure.Filter,
            "exposure"  => m.Exposure.ExposureTime.ToString("0.##", CultureInfo.InvariantCulture),
            "gain"      => UsesIso(m)
                            ? m.Camera.Iso.ToString(CultureInfo.InvariantCulture)
                            : m.Camera.Gain.ToString(CultureInfo.InvariantCulture),
            "iso"       => m.Camera.Iso.ToString(CultureInfo.InvariantCulture),
            "binning"   => $"{m.Camera.BinX}x{m.Camera.BinY}",
            "bitdepth"  => img.Properties.BitDepth.ToString(CultureInfo.InvariantCulture),
            "date"      => now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "time"      => now.ToString("HH-mm-ss", CultureInfo.InvariantCulture),
            "datetime"  => now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture),
            "framenr"   => seq.ToString("0000"),
            "seq"       => seq.ToString("0000"),
            "camera"    => string.IsNullOrEmpty(m.Camera.Name) ? "cam" : m.Camera.Name,
            "temp"      => noTemp ? Nothing.ToString() : m.Camera.Temperature.ToString("0", CultureInfo.InvariantCulture),
            "imagetype" => m.Exposure.ImageType ?? "LIGHT",
            _           => "{" + key + "}"
        };

        var name = System.Text.RegularExpressions.Regex.Replace(pattern, @"\{(\w+)\}", match => Token(match.Groups[1].Value));
        // Drop an empty token with the separator before it, or after it when
        // the token leads the name.
        name = System.Text.RegularExpressions.Regex.Replace(name, @"[_\-. ]?\u0001", "");
        name = System.Text.RegularExpressions.Regex.Replace(name, @"^[_\-. ]+", "");
        return name;
    }
}