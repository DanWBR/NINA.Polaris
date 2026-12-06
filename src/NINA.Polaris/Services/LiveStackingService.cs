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
using System.Runtime;
using System.Threading.Tasks;
using NINA.Core.Enum;
using NINA.Image.Gpu;
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.Image.FileFormat.FITS;
using NINA.Polaris.Services.Bge;
using NINA.Polaris.Services.External;

namespace NINA.Polaris.Services;

/// <summary>Async handler invoked once per integrated frame. Handlers
/// run sequentially inside the caller's await chain, a long-running
/// handler (e.g. an auto-focus run) naturally pauses the next capture
/// because the caller is awaiting AddFrameAsync. This is the
/// LiveStackTriggersService integration point (LSTR-1).</summary>
public delegate Task LiveStackFrameHandler(LiveStackFrameInfo info);

public record LiveStackFrameInfo(
    int FrameCount,        // count AFTER this integration
    IImageData Frame,      // the raw frame integrated (not the running stack)
    double MedianHfr,      // median HFR of stars detected in this frame
    int StarCount,
    DateTime At,
    double FrameSnr = 0,       // background SNR of the incoming frame
    double CumulativeSnr = 0); // SNR of the running-mean accumulator

/// <summary>
/// Per-frame stacking: StarDetector + StarMatcher + AffineTransform +
/// ImageResampler + running-mean accumulator, all on the server. The
/// server holds the accumulated stack and pushes it as the live preview.
///
/// There used to be a second mode that ran the accumulator in the browser
/// (WASM) and left the server doing detection only. After enough field
/// sessions the server proved capable on every supported board, so the
/// browser is a renderer again and this is the only path.
/// </summary>
public class LiveStackingService {
    private readonly ImageRelayService _relay;
    // Optional: null in unit tests that don't exercise SaveFramesToDisk.
    // Production DI always supplies it because both singletons are
    // registered in Program.cs and the service constructor resolves
    // strictly via the registered graph.
    private readonly ImageWriterService? _writer;
    private readonly ILogger<LiveStackingService> _logger;
    private IGpuCompute _gpu = new CpuGpuCompute();
    private readonly StarDetector _detector = new() { MaxStars = 200 };
    private readonly object _lock = new();

    private float[]? _stackBuffer;
    private int[]? _countBuffer;
    // Colour (OSC) accumulators, used only when ColorStacking is on AND
    // the session is Bayered. Each is a full-resolution plane; the running
    // mean divides by _countBuffer (shared, coverage is per-pixel). When
    // these are non-null the live preview is broadcast as an RGB JPEG.
    private float[]? _stackR, _stackG, _stackB;
    private bool _colorActive;
    private BayerPatternEnum _bayerPattern = BayerPatternEnum.None;
    // Last non-None Bayer pattern seen this session. Frames occasionally arrive
    // with BayerPattern=None when the driver transiently drops CCD_CFA; relaying
    // such a frame as mono makes the LIVE display flip colour->mono->colour. We
    // stamp the relayed (mono-branch) frame with this last-good pattern so the
    // client debayers consistently.
    private BayerPatternEnum _lastGoodBayer = BayerPatternEnum.None;
    // Bayer-dropout guard for the FIRST frame's colour decision. If the very
    // first frame of a colour session arrives with BayerPattern=None (a CFA
    // dropout), committing to mono here poisons the WHOLE session — every
    // subsequent frame stacks as grey until restart. Instead we DEFER: drop
    // the frame and wait for one that actually carries a pattern (or use the
    // per-rig override). Capped so a genuinely-mono camera that somehow has
    // colour stacking enabled still eventually stacks (in mono).
    //
    // The cap has to be SMALL, and bounded in wall-clock time as well as in
    // frames. A CFA dropout is a driver hiccup that clears in a frame or two;
    // a mono camera never carries a pattern at all, and it is indistinguishable
    // from a dropout on the first frame. The frame cap used to be 30, which on
    // 120 s subs meant a mono operator watched an hour of "waiting for a Bayer
    // pattern" before the stack started: reported in the field as "live
    // stacking does not work with a mono camera".
    private int _colorDeferrals;
    private DateTime? _colorDeferStart;
    private const int MaxColorDeferrals = 3;
    private const double MaxColorDeferSeconds = 20;
    private int _width;
    private int _height;
    // Last frame's bit depth + metadata, retained so SaveCurrentStack can
    // stamp the written master with the same camera/target/telescope
    // headers the live frames carried (and pick the right BITPIX).
    private int _lastBitDepth = 16;
    private ImageMetaData? _lastMetaData;
    private int _frameCount;
    private int _framesSavedToDisk;
    private List<DetectedStar>? _referenceStars;

    // Only widen the alignment search (below) when both star lists carry at
    // least this many: with a full field the offset-vote histogram has a clear
    // winner even at 250 px, but a handful of stars widened would let an
    // accidental alignment through.
    private const int WideMatchMinStars = 8;
    // Search radii, px, tried in turn once the tight window fails.
    private static readonly double[] WideMatchRadii = { 250.0, 800.0 };
    // Agreeing star pairs a wide search must find before it is believed.
    private const int WideMatchMinVotes = 8;

    /// <summary>
    /// Whether the 180 degree orientation may be tried for a frame.
    ///
    /// <para>A mount that reports its pier side says whether it flipped: with
    /// the side unchanged a rotated match can only be a coincidence, and one
    /// put a frame that was merely shifted into the stack upside down. Only
    /// a mount that does not report the side leaves it to the stars.</para>
    /// </summary>
    internal static bool MayProbeFlipped(PierSide reference, PierSide current, bool alreadyFlipped) {
        if (reference == PierSide.pierUnknown || current == PierSide.pierUnknown) return true;
        // Already stacking rotated frames: the reference orientation stays
        // available (the mount may flip back), and so does the rotated one.
        if (alreadyFlipped) return true;
        return current != reference;
    }

    // ---- Meridian flip (Part B) ---------------------------------
    // The accumulator stays in the REFERENCE orientation. After a GEM
    // meridian flip, incoming frames arrive ~180-deg rotated; we detect
    // that and warp them back onto the reference grid so the stack keeps
    // growing without ghosting.
    //
    // _flipped tracks the orientation incoming frames are currently in
    // relative to the reference (true = arriving 180-deg rotated). Once
    // set we probe that orientation first to avoid a wasted match.
    private bool _flipped;
    // Pier side captured at the reference frame. A later frame reporting a
    // different pier side is a proactive hint that the next frame is
    // flipped (B2) -- purely an optimisation, B1's auto-detect is the
    // guarantee.
    private PierSide _referencePier = PierSide.pierUnknown;
    /// <summary>Count of meridian-flip orientation changes the stacker
    /// re-oriented and kept stacking through during the current session.
    /// Surfaced on the WS status payload + LIVE tab. Reset in
    /// <see cref="Reset"/>.</summary>
    public int MeridianFlipsHandled { get; private set; }
    /// <summary>Register frames with a second-order warp when it fits the
    /// stars clearly better than the affine (field rotation over hours, low
    /// altitude). See <see cref="PolynomialWarp"/>.</summary>
    public bool PolynomialAlignment { get; set; } = true;
    /// <summary>Frames this session registered with the second-order warp.</summary>
    public int PolynomialFrames { get; private set; }
    // Default: stacking is OFF. The session comes up disarmed so frames
    // flow through the relay (and are saved when SaveFramesToDisk is on)
    // without silently integrating into a stack the user never asked
    // for. The operator explicitly arms it from the LIVE tab via
    // Start() / Resume() when they want stacking.
    private bool _isRunning = false;
    private DateTime? _startedAt;
    // Integration-time stopwatch. ElapsedSeconds must reflect the time
    // spent ACTIVELY stacking, not raw wall-clock since the first frame:
    // a stopped/paused stack (or one past the duration cap) has to FREEZE
    // (field report — the "Total integration time" counter kept climbing
    // after Stop). _elapsedAccrued banks completed running segments;
    // _elapsedSegmentStart marks the start of the segment currently
    // running (null while paused/stopped). Reset() clears both.
    private TimeSpan _elapsedAccrued = TimeSpan.Zero;
    private DateTime? _elapsedSegmentStart;

    /// <summary>When true, every raw frame received via
    /// <see cref="AddFrameAsync"/> is also persisted to disk via
    /// <see cref="ImageWriterService.SaveImage"/> with imageType
    /// "LIGHT", landing in {rig}/{target}/lights/{date}
    /// like a regular sequence capture. Default ON — most users
    /// want both the integrated preview AND an archive of the raw
    /// frames so they can re-stack offline in Siril / PixInsight
    /// later. UI checkbox in LIVE tab persists the choice per-rig
    /// via PUT /api/livestack/save-frames.</summary>
    public bool SaveFramesToDisk { get; set; } = true;

    /// <summary>Explicit colour-stacking override. null (the default) means
    /// AUTO: decide from the camera, which is what <see cref="ColourWanted"/>
    /// does. Set to true/false only by PUT /api/livestack/color.
    ///
    /// This used to be a plain `bool = false` whose doc claimed it was "loaded
    /// on rig change in Program.cs". No such load existed, and the LIVE tab's
    /// toggle had already been removed in favour of automatic detection, so
    /// nothing ever wrote it: colour stacking was unreachable. Every OSC
    /// session took the mono branch, which relays the WARPED CFA mosaic and
    /// tells the client to debayer it — the alignment has already destroyed the
    /// Bayer phase by then, so frame #0 looked right and everything after it
    /// came out grey with mosaic banding (field, Q6A, 2026-08-09).</summary>
    public bool? ColorStacking { get; set; }

    /// <summary>Whether colour is wanted judging by the camera alone.
    ///
    /// AUTO by design: the camera knows what it is, so ask it instead of asking
    /// the user. ICamera.IsColorSensor is tri-state and implemented by INDI,
    /// ASCOM, Alpaca and all five native SDKs.
    ///
    /// POSITIVE EVIDENCE ONLY. `null` (the backend cannot tell yet, which is
    /// the normal INDI state before the first frame) must NOT count as colour:
    /// wanting colour arms the Bayer-dropout deferral downstream, so treating
    /// unknown as colour made every pattern-less frame get deferred and a mono
    /// session produced nothing for dozens of frames. Frame-level evidence is
    /// handled by <see cref="ColourWantedFor"/>, which is what the session
    /// actually decides on.</summary>
    public bool ColourWanted
        => ColorStacking ?? (_equipment?.Camera?.IsColorSensor == true);

    /// <summary>The colour decision for a concrete frame. The frame's own CFA
    /// is the strongest evidence available and it arrives even when the backend
    /// still reports IsColorSensor = null, which is exactly the OSC-over-INDI
    /// case that was stacking mono in the field.</summary>
    private bool ColourWantedFor(BayerPatternEnum pattern)
        => ColorStacking ?? (_equipment?.Camera?.IsColorSensor == true
                             || (pattern != BayerPatternEnum.None
                                 && pattern != BayerPatternEnum.Auto));

    /// <summary>True once the current session is integrating in colour
    /// (ColorStacking + a Bayered reference frame). Drives the colour
    /// broadcast + colour save path.</summary>
    public bool ColorActive { get { lock (_lock) { return _colorActive; } } }

    /// <summary>Per-rig opt-in: per-pixel kappa-sigma outlier rejection on the
    /// live stack. When on, each incoming sample is compared to the pixel's
    /// running mean +/- <see cref="SigmaKappa"/> * sigma (Welford, over the
    /// already-accepted samples); samples past that are dropped instead of
    /// folded in, so cosmic rays, plane/satellite trails and dithered hot
    /// pixels stay out of the integration. OFF (default) keeps the plain
    /// running-mean accumulate (GPU fast path). Pays off most WITH dithering.
    /// Set via PUT /api/livestack/sigma-rejection, persisted per-rig.</summary>
    public bool SigmaRejection { get; set; } = true;

    /// <summary>Rejection threshold in sigmas (default 3.0). Lower = more
    /// aggressive clipping.</summary>
    public double SigmaKappa { get; set; } = 3.0;

    // Frames must build a spread estimate before any sample can be rejected,
    // so the first few always seed each pixel's statistics.
    private const int SigmaMinFrames = 10;

    /// <summary>Shift each frame's background (per colour channel or CFA
    /// site) to the reference frame's before integrating it, so a sky that
    /// changes through the session (cloud, moon, the hour) does not leave
    /// steps where the frames' coverage differs. See <see cref="LiveStackFrameNorm"/>.</summary>
    public bool BackgroundNormalization { get; set; } = true;

    /// <summary>Weight each frame by its signal-to-noise against the
    /// reference, so a cloudy or hazy frame counts for less than a clear one
    /// instead of the same. See <see cref="LiveStackFrameNorm"/>.</summary>
    public bool FrameWeighting { get; set; } = true;

    /// <summary>Weight the last integrated frame received (1 = the reference's).</summary>
    public double LastFrameWeight { get; private set; } = 1;

    // Reference frame's background (per plane / CFA site), noise and star
    // signal, measured when the reference is taken.
    private double[]? _refBackground;
    private double _refNoise;
    private double _refSignal;
    // Per-pixel sum of weights, the mean's denominator while FrameWeighting is
    // on (_countBuffer stays the number of frames, for rejection + coverage).
    private float[]? _weightBuffer;
    private ushort[]? _scratchNorm;
    // Last reference-orientation alignment, the prediction for the next frame.
    private AffineTransform? _lastAligned;
    // Last post-flip (180-deg) alignment, the prediction for the next flipped frame.
    private AffineTransform? _lastAlignedFlipped;

    // Welford M2 (sum of squared deviations) per pixel, allocated only while
    // SigmaRejection is on. Mono uses _stackBuffer as the running sum; colour
    // keeps a separate luminance running sum (_lumSumBuffer) since the three
    // channel accumulators aren't a luminance.
    private float[]? _m2Buffer;
    private float[]? _lumSumBuffer;

    // MEMOPT: session-scoped scratch buffers for the per-frame transients
    // that never leave AddFrameAsync (calibrated frame, debayered planes,
    // warped planes, SNR reconstruction). Frame geometry is constant within
    // a session, so reusing these instead of new[]-ing per frame removes
    // ~150 MB of large-object-heap churn PER FRAME on a 9 MP OSC camera —
    // the churn (not the accumulators) was what ballooned RSS to ~1 GB.
    // Only buffers that are consumed inside AddFrameAsync may live here;
    // anything handed to the relay/writer escapes and must stay per-frame.
    // All are lazily sized on first use and nulled in Reset().
    /// <summary>Working-resolution divisor locked for the current session
    /// (0 = not resolved yet). Locked on the first frame so the accumulator
    /// geometry can never change mid-stack; cleared by Reset.</summary>
    private int _stackBin;

    private IImageData? _lastFullResFrame;

    /// <summary>The most recent sub at SENSOR resolution, kept only while the
    /// stack is reduced (_stackBin > 1).
    ///
    /// The stacked image only exists at the stacking resolution, so anything
    /// that plate-solves "the current image" during a reduced live stack was
    /// handed a frame with half or a quarter of the sampling. On a rig that is
    /// already undersampled that puts the stars below a pixel and ASTAP has
    /// nothing to centroid: field report 2026-08-07, 100% solve failure at 1:2
    /// and an instant solve at 1:1 on the same sky. The stacking resolution
    /// exists to bound the accumulator's memory; the solver gains nothing from
    /// it and loses the stars.
    ///
    /// Costs one sub held in memory (~52 MB on a 26 MP sensor, about 4% of the
    /// measured 1:2 working set) and only when reduction is actually in force -
    /// at 1:1 the relayed image is already full resolution and this stays null.
    /// Replaced each frame, so it never accumulates.</summary>
    public IImageData? LastFullResolutionFrame {
        get { lock (_lock) { return _lastFullResFrame; } }
    }

    private ushort[]? _scratchCal;
    private ushort[]? _scratchCosmetic;
    private ushort[]? _dbR, _dbG, _dbB;
    private ushort[]? _warpR, _warpG, _warpB, _warpMono;
    private ushort[]? _scratchSnr;

    private static void EnsureScratch(ref ushort[]? buf, int length) {
        if (buf == null || buf.Length != length) buf = new ushort[length];
    }

    /// <summary>
    /// Pick the live-stack working resolution when the operator left it on auto:
    /// the largest resolution (smallest bin) whose per-pixel working set still
    /// fits a slice of the machine's RAM.
    ///
    /// <para>A session costs roughly 38 bytes per pixel in colour (4 count + 12
    /// RGB accumulators + 16 scratch planes + transient) and ~30 in mono, so an
    /// 11.7 MP OSC frame is ~440 MB at 1:1 and a 26 MP one ~990 MB. Budgeting a
    /// quarter of physical RAM keeps that from crowding out the capture path,
    /// INDI and the OS — which is exactly what pushed a 1 GB board over.</para>
    /// </summary>
    /// <summary>Resolve the divisor for this session: the operator's per-rig
    /// choice when they made one, otherwise the auto pick. Auto is only the
    /// INITIAL state — once a value is stored it always wins.</summary>
    private int ResolveStackBinning(ImageProperties props) {
        var configured = _profiles?.ActiveEquipmentProfile?.LiveStackBinning ?? 0;
        if (configured is 1 or 2 or 4) return configured;
        bool colour = ColourWantedFor(props.BayerPattern)
                      && props.BayerPattern != BayerPatternEnum.None
                      && props.BayerPattern != BayerPatternEnum.Auto;
        long ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return ResolveAutoBinning((long)props.Width * props.Height, colour, ram, ExtraBytesPerPixel());
    }

    /// <summary>Per-pixel buffers on top of the measured base cost: the
    /// rejection statistics (M2 + a luminance running sum, 8 B) and the frame
    /// weights (4 B). The 96 B/px base was measured with neither.</summary>
    internal long ExtraBytesPerPixel() {
        var rig = _profiles?.ActiveEquipmentProfile;
        bool rej = rig?.LiveStackSigmaRejection ?? SigmaRejection;
        bool wt = rig?.LiveStackWeightFrames ?? FrameWeighting;
        return (rej ? 8 : 0) + (wt ? 4 : 0);
    }

    /// <summary>Per-pixel working-set cost of a live-stack session, in bytes.
    ///
    /// This used to be 38 (colour), derived by adding up the buffers on paper:
    /// 4 count + 12 accumulators + 16 scratch + ~6 transient. Measured on a
    /// Radxa Dragon Q6A against an IMX571-class OSC, that accounting is off by
    /// roughly 3x, because it counts the buffers the design names and not the
    /// churn around them (debayer and warp working per plane, the encoder's
    /// copy, GC headroom before a collection actually lands):
    ///
    ///     1:2  3124x2088  =  6.52 Mpx  ->  1305 MB RSS peak
    ///     1:1  6248x4176  = 26.09 Mpx  ->  3096 MB RSS peak
    ///
    /// Two points: (3096-1305) MiB / 19.57 Mpx = 96 B/px with a ~710 MiB floor.
    /// Both points then reproduce to under 1%. The figure predicts the PEAK,
    /// which is what runs a host out of memory; steady state sits ~1 GiB lower
    /// because much of the difference is per-frame garbage. That was measured
    /// directly: with the stack idle at 26 frames and nothing released, RSS
    /// decayed from 2801 to 1965 MiB on its own as allocation pressure stopped.
    ///
    /// Caveat worth keeping: an earlier bench on an OrangePi 5 Pro (4 GiB,
    /// 11.7 Mpx) measured 903 MiB where this model predicts 1780. The likely
    /// reason is that the .NET GC sizes its heap to the machine, so cost is
    /// partly a function of available RAM rather than of pixels alone. Until
    /// that is measured on a small board, treat this as calibrated for
    /// 5 GiB-class hosts and do not tighten the Fits rule on its strength.
    ///
    /// The mono figure keeps the old 0.79 ratio to colour. It is NOT measured:
    /// there was no mono sensor on the bench.</summary>
    internal static long StackBytesPerPixel(bool colour) => colour ? 96 : 76;

    /// <summary>Fixed cost of a session regardless of frame size: the decoded
    /// sub, the preview JPEG, the star lists and the per-session scratch that
    /// does not scale with the stacking resolution. Measured as the intercept
    /// of the two points above. Its absence is why 1:4 Quarter used to be
    /// advertised at ~59 MB when it cannot cost less than the floor.</summary>
    internal const long StackFloorBytes = 710L * 1024 * 1024;

    /// <summary>Peak working set a live-stack session would reach at this
    /// pixel count, in bytes. One place, so the estimate the UI shows and the
    /// rule that picks Auto can never drift apart.</summary>
    internal static long EstimateStackBytes(long pixelCount, bool colour, long extraBytesPerPixel = 0) =>
        pixelCount <= 0 ? 0 : StackFloorBytes + (pixelCount * (StackBytesPerPixel(colour) + extraBytesPerPixel));

    /// <summary>How much of the machine a live stack may claim.
    ///
    /// Was TotalAvailableMemoryBytes/4, which paired with the old 3x-low
    /// per-pixel figure to look about right by cancelling error. With a
    /// truthful estimate a quarter of RAM would reject options that demonstrably
    /// run: 1:2 on this 5 GiB board measures 1206 MB against a 1.27 GiB
    /// quarter-budget. Reserve room for the OS and the rest of Polaris instead,
    /// and let the stack have what is genuinely left.
    ///
    /// The reserve is what the rest of the host needs while a stack runs: the
    /// kernel, indiserver and its drivers, a plate solve on a 26 MP frame (a
    /// few hundred MB of ASTAP on its own), the storage push. On an OrangePi
    /// 5 Pro (3910 MiB) a 768 MiB reserve let a 26 MP colour stack through at
    /// 1:1 with 43 MiB to spare on paper, and the kernel OOM-killed the process
    /// at 2.5 GiB RSS during the session. So the reserve is 1.25 GiB or a
    /// quarter of RAM, whichever is larger: that board now gets 1:2, a 5 GiB
    /// host still gets 1:1 (measured 3096 MiB peak against a 3840 MiB budget).
    ///
    /// Deliberately not tighter than that: with a real floor in the estimate a
    /// strict budget would refuse every option on a 2 GiB board. Better to
    /// advertise an honest number than to block a resolution that may well run.</summary>
    internal static long StackBudgetBytes(long totalRamBytes) {
        long reserve = Math.Max(1280L * 1024 * 1024, totalRamBytes / 4);
        return Math.Max(96L * 1024 * 1024, totalRamBytes - reserve);
    }

    /// <summary>
    /// What each working-resolution option would COST for the camera that is
    /// actually attached, so the UI can show the number and grey out the ones
    /// that do not fit instead of letting the operator pick something that
    /// takes the host down mid-session. Driven by the computed cost rather
    /// than a blanket "low RAM" rule: a 1.2 MP guide-class sensor fits 1:1 on
    /// any board, while a 26 MP OSC does not fit even on some big ones.
    /// </summary>
    public IReadOnlyList<StackBinningOption> GetBinningOptions() {
        var cam = _equipment?.Camera;
        long w = cam?.MaxX ?? 0, h = cam?.MaxY ?? 0;
        if (w <= 0 || h <= 0) { w = _width; h = _height; }
        long px = w * h;
        bool colour = ColourWanted;
        long ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long budget = StackBudgetBytes(ram);
        var list = new List<StackBinningOption>();
        foreach (var bin in new[] { 1, 2, 4 }) {
            long cost = EstimateStackBytes(px / ((long)bin * bin), colour, ExtraBytesPerPixel());
            list.Add(new StackBinningOption(
                Bin: bin,
                EstimatedMB: (int)(cost / (1024 * 1024)),
                Fits: px <= 0 || cost <= budget,
                Width: (int)(w / bin), Height: (int)(h / bin)));
        }
        return list;
    }

    /// <summary>Memory budget the options are measured against (MB).</summary>
    public int StackBudgetMB =>
        (int)(StackBudgetBytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) / (1024 * 1024));

    internal static int ResolveAutoBinning(long pixelCount, bool colour, long totalRamBytes,
            long extraBytesPerPixel = 0) {
        if (pixelCount <= 0) return 1;
        // Same estimate and same budget the dropdown shows. This used to carry
        // its own copy of the per-pixel constant, so a correction in one place
        // would have left Auto picking against the old number.
        long budget = StackBudgetBytes(totalRamBytes);
        foreach (var bin in new[] { 1, 2, 4 }) {
            if (EstimateStackBytes(pixelCount / ((long)bin * bin), colour, extraBytesPerPixel) <= budget) return bin;
        }
        return 4;
    }

    /// <summary>Mosaic-free view of a CFA frame, at FULL resolution, for star
    /// detection only. Every output pixel is the mean of the 2x2 block starting
    /// at it, so it carries one R, two G and one B: the per-channel pedestals
    /// average out, a robust noise estimate over the result measures noise
    /// instead of the channel gap, and star positions and sizes stay exactly
    /// where they were. Cheaper and blunter than a debayer, which is all the
    /// detector needs; the pixels that get stacked are still the untouched
    /// mosaic.</summary>
    internal static ushort[] CfaPseudoLuminance(ushort[] src, int w, int h) {
        if (src == null || w < 2 || h < 2) return src!;
        var dst = new ushort[src.Length];
        for (int y = 0; y < h; y++) {
            int y1 = y + 1 < h ? y + 1 : y;
            int r0 = y * w, r1 = y1 * w;
            for (int x = 0; x < w; x++) {
                int x1 = x + 1 < w ? x + 1 : x;
                dst[r0 + x] = (ushort)((src[r0 + x] + src[r0 + x1]
                                        + src[r1 + x] + src[r1 + x1]) >> 2);
            }
        }
        return dst;
    }

    /// <summary>
    /// Box-average the frame down by <paramref name="bin"/>. For a CFA frame the
    /// reduction works on whole 2x2 Bayer cells and averages the pixels sharing a
    /// cell position, so the output is still a valid mosaic with the SAME pattern
    /// and everything downstream (debayer, warp, accumulate) keeps working
    /// unchanged. Returns <paramref name="src"/> itself when bin &lt;= 1.
    /// </summary>
    internal static ushort[] BinFrame(ushort[] src, int w, int h, int bin, bool bayer,
                                      out int newWidth, out int newHeight) {
        newWidth = w; newHeight = h;
        if (bin <= 1 || src == null || w <= 0 || h <= 0) return src!;

        if (bayer) {
            int cellsX = w / (2 * bin), cellsY = h / (2 * bin);
            if (cellsX <= 0 || cellsY <= 0) return src;
            newWidth = cellsX * 2; newHeight = cellsY * 2;
            var dst = new ushort[newWidth * newHeight];
            int n = bin * bin;
            for (int cy = 0; cy < cellsY; cy++) {
                for (int cx = 0; cx < cellsX; cx++) {
                    // q walks the 4 positions inside the Bayer cell (R,G,G,B).
                    for (int q = 0; q < 4; q++) {
                        int qy = q >> 1, qx = q & 1;
                        int sum = 0;
                        for (int by = 0; by < bin; by++) {
                            int rowBase = ((cy * bin + by) * 2 + qy) * w + qx;
                            for (int bx = 0; bx < bin; bx++) {
                                sum += src[rowBase + (cx * bin + bx) * 2];
                            }
                        }
                        dst[(cy * 2 + qy) * newWidth + cx * 2 + qx] = (ushort)(sum / n);
                    }
                }
            }
            return dst;
        }

        newWidth = w / bin; newHeight = h / bin;
        if (newWidth <= 0 || newHeight <= 0) { newWidth = w; newHeight = h; return src; }
        var outp = new ushort[newWidth * newHeight];
        int cnt = bin * bin;
        for (int y = 0; y < newHeight; y++) {
            for (int x = 0; x < newWidth; x++) {
                int sum = 0;
                for (int by = 0; by < bin; by++) {
                    int rb = (y * bin + by) * w + x * bin;
                    for (int bx = 0; bx < bin; bx++) sum += src[rb + bx];
                }
                outp[y * newWidth + x] = (ushort)(sum / cnt);
            }
        }
        return outp;
    }

    /// <summary>Count of individual pixel samples rejected as outliers during
    /// the current session (diagnostic; surfaced on the status payload).</summary>
    public long RejectedPixels { get; private set; }

    /// <summary>When > 0, stacking auto-pauses after this many
    /// seconds elapsed since the first frame of the current stack
    /// (i.e. since the last Reset). 0 = run indefinitely. Frames
    /// arriving past the cap are still relayed to clients + saved
    /// to disk (when <see cref="SaveFramesToDisk"/> is on), but
    /// don't update the running mean. Reset clears the timer too.
    /// Set via PUT /api/livestack/max-duration.</summary>
    public int MaxDurationSeconds { get; set; }

    /// <summary>Max dimension (px, longest side) for the COLOUR live-stack
    /// preview. Mirrors the client's Appearance "Preview quality"
    /// (previewMaxDim: 2048 / 4096 / 0=native). Lower = fewer pixels
    /// downsampled before they go on the wire (the RAM and bandwidth lever);
    /// higher = sharper zoom. Pushed by the client via
    /// POST /api/livestack/preview-dim.</summary>
    public int PreviewMaxDim { get; set; } = 4096;

    /// <summary>Hard ceiling on the longest side of the RAW colour frame that
    /// goes on the wire, whatever the operator picked above.
    ///
    /// <para>The colour stack now travels as 16-bit RGB rather than a JPEG, so
    /// the browser can stretch it and build a truthful histogram. That costs
    /// about ten times the bytes: at 1536 a frame is ~9 MB before LZ4, at 2048
    /// ~17 MB, and at a 4144x2822 native size 70 MB. One integrated frame every
    /// few seconds at 9 MB is already a real load on a field WiFi link, and
    /// "native" would be hopeless — so the native sentinel maps here instead of
    /// to full resolution.</para></summary>
    public int RawColorPreviewMaxDim { get; set; } = 1536;

    /// <summary>When the current stack started (first frame after
    /// the most recent Reset). Null when no frame has been
    /// integrated yet. Used to drive the elapsed counter shown in
    /// the LIVE tab and the auto-pause check against
    /// <see cref="MaxDurationSeconds"/>.</summary>
    public DateTime? StartedAt => _startedAt;

    /// <summary>Seconds of ACTIVE integration for the current stack:
    /// banked running segments plus the live segment if stacking is
    /// currently running. Freezes while stopped/paused and past the
    /// duration cap. 0 when no frame has been integrated yet.</summary>
    public double ElapsedSeconds {
        get {
            var accrued = _elapsedAccrued;
            if (_elapsedSegmentStart is { } s) accrued += DateTime.UtcNow - s;
            return accrued.TotalSeconds;
        }
    }

    /// <summary>True when <see cref="MaxDurationSeconds"/> is set and
    /// the elapsed time has crossed it. UI uses this to render a
    /// "complete" badge instead of "running" once the cap fires.</summary>
    public bool DurationCapReached =>
        MaxDurationSeconds > 0 && ElapsedSeconds >= MaxDurationSeconds;

    /// <summary>Counter of frames actually written to disk during
    /// the current live-stack session. Resets along with
    /// <see cref="FrameCount"/> in <see cref="Reset"/>. Exposed on
    /// the status payload so the UI can show "12 saved" next to
    /// the toggle as live confirmation that the writes are landing.</summary>
    public int FramesSavedToDisk => _framesSavedToDisk;

    /// <summary>True when the user asked to keep frames (<see cref="SaveFramesToDisk"/>)
    /// but no image output folder is configured, so every save silently no-ops.
    /// Surfaced on the status payload so the LIVE tab can warn instead of the
    /// user discovering an empty lights/ folder after a whole session.</summary>
    public bool SaveFramesNoOutputDir =>
        SaveFramesToDisk && _writer != null && !_writer.HasOutputDir;

    /// <summary>Persist one frame to disk if the user enabled it. Centralises
    /// the save so both the stacking path (<see cref="AddFrameAsync"/>) and the
    /// server LIVE loop's non-stacking branch archive frames identically.
    /// No-op (and harmless) when saving is off or no writer is wired.</summary>
    public void SaveFrameIfEnabled(IImageData imageData) {
        if (!SaveFramesToDisk || _writer == null) return;
        try {
            var savedPath = _writer.SaveImage(imageData, imageType: "LIGHT");
            if (savedPath != null) {
                Interlocked.Increment(ref _framesSavedToDisk);
                _logger.LogDebug("Live stack: saved frame to {Path}", savedPath);
            }
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Live stack: failed to save frame to disk");
        }
    }

    // Frame-integrated subscribers (LSTR-1). Append-only list guarded
    // by _handlersLock for snapshotting; handlers awaited sequentially
    // inside AddFrameAsync so a slow handler (AF run, recenter) blocks
    // the caller and naturally pauses the next capture.
    private readonly List<LiveStackFrameHandler> _frameHandlers = new();
    private readonly object _handlersLock = new();

    public bool IsRunning => _isRunning;
    public int FrameCount => _frameCount;

    /// <summary>Raised after a frame is added to the stack, with its offset
    /// from the reference frame.</summary>
    public event Action<LiveFrameAlignment>? FrameAligned;
    public int Width => _width;
    public int Height => _height;

    /// <summary>Imaging-camera slot whose frames feed this stack: 0 = main
    /// (default), 1 = aux, 2+ = an extra imager. In the parallel multi-camera
    /// model every enabled camera keeps capturing; this only selects which one's
    /// frames the single live stack integrates and displays.</summary>
    public int SourceIndex { get; private set; } = 0;

    /// <summary>Switch the live-stack source camera. A different camera means a
    /// different framing and registration reference, so the current stack is
    /// discarded. No-op when the source is unchanged.</summary>
    public void SetSource(int index) {
        if (index < 0) index = 0;
        if (index == SourceIndex) return;
        SourceIndex = index;
        Reset();
    }

    /// <summary>True while a frame is actively being detected / aligned /
    /// integrated (the stacking math is running). Surfaced so the UI can show a
    /// "Stacking…" indicator instead of leaving the operator guessing whether
    /// anything is happening between frames.</summary>
    private volatile bool _isStacking;
    public bool IsStacking => _isStacking;

    /// <summary>Why the most recent rejected frame was dropped (alignment failed,
    /// size mismatch, meridian flip in progress, …), null until one is rejected.
    /// Frames are silently skipped otherwise — this makes the reason visible.</summary>
    public string? LastRejectReason { get; private set; }
    /// <summary>UTC time of the last rejected frame (null until one happens).</summary>
    public DateTime? LastRejectAt { get; private set; }
    /// <summary>How many frames were dropped this session (not integrated).</summary>
    public int RejectedFrames { get; private set; }
    /// <summary>Frames that failed to align since the last frame that went
    /// into the stack. Reset when a frame is integrated or the stack is reset.</summary>
    public int AlignmentFailuresInARow { get; private set; }
    /// <summary>True when a meridian flip ran after the last frame that went
    /// into the stack, so a run of alignment failures can be tied to it.</summary>
    public bool FlipSinceLastIntegrated { get; private set; }

    /// <summary>Raised after a frame fails to align, with the number of
    /// alignment failures in a row. Handlers must not block.</summary>
    public event Action<int>? AlignmentFailed;

    public double LastFrameMedianHfr { get; private set; }
    public int LastFrameStarCount { get; private set; }
    // SNR-4: background SNR per-frame + cumulative-stack. CumulativeSnr
    // is the headline number in the LIVE-tab "stack quality" widget —
    // it's the SNR of the running-mean accumulator, growing ~√N as
    // frames stack.
    public double LastFrameSnr { get; private set; }
    public double CumulativeSnr { get; private set; }
    // Plain mean of the latest incoming sub, surfaced for the LIVE-tab
    // "Mean" readout. Populated every frame regardless of mono/colour or
    // compute mode (the client stats bar used to only get this from the
    // retired client-side capture loop, so it read blank in server-owned live).
    public double LastFrameMean { get; private set; }

    // Robust sky-background proxy (median ADU) and peak pixel of the latest raw
    // frame, computed alongside LastFrameSnr in one pass. The sub-exposure
    // advisor derives the sky rate (median − offset, per second) and a
    // saturation ceiling (peak vs full well) from these.
    public double LastFrameBackgroundAdu { get; private set; }
    public double LastFramePeakAdu { get; private set; }

    /// <summary>One point on the LIVE quality timeline: the stack state
    /// right after integrating a frame. The (frame, CumulativeSnr) pair
    /// feeds <see cref="SnrEtaCalculator"/>; the full record backs the
    /// LIVE SNR/HFR chart, the checkpoint manifest, the sub-exposure
    /// advice and the cloud/drift alerts. <c>ElapsedSec</c> is
    /// integration time (frozen while paused), so predictions can be
    /// time-based, not only frame-based.</summary>
    public sealed record LiveStackQualitySample(
        int Frame, double ElapsedSec, double CumulativeSnr,
        double FrameSnr, double MedianHfr, int StarCount, double FrameMean);

    /// <summary>Rolling quality timeline used by the ETA fit, the LIVE
    /// chart, and the report/alert helpers. Capped at 300 entries —
    /// enough to draw a whole session and fit the √N model, and trivial
    /// in memory.</summary>
    public IReadOnlyList<LiveStackQualitySample> QualityHistory => _qualityHistory;
    private readonly List<LiveStackQualitySample> _qualityHistory = new(300);
    private const int QualityHistoryCap = 300;
    /// <summary>Cached last ETA result. Recomputed each AddFrame so
    /// the WS broadcaster can serve it without re-fitting.</summary>
    public SnrEtaCalculator.EtaResult? LastEta { get; private set; }


    // LSPP-3+4: per-frame pre-processing. Settings read from the active
    // rig on every frame so live toggles take effect without a restart.
    // PreProcessor is the singleton (Program.cs); null in unit-test
    // doubles -- splice is no-op when null. Status fields broadcast via
    // the WS payload so the LIVE-tab UI can show counters in real time.
    private readonly LiveStackPreProcessor? _preProcessor;
    private readonly ProfileService? _profiles;
    // Part B: optional in unit tests (the doubles construct without DI).
    // _equipment provides the pier-side hint; _meridian lets us pause
    // integration while a flip slew is in progress. Both null -> the
    // alignment-based auto-detect (B1) still handles a flip on its own.
    private readonly EquipmentManager? _equipment;
    private readonly MeridianFlipService? _meridian;
    // Optional GraXpert backend, still used by the FILES tab's file-oriented
    // operations. The per-frame background path no longer goes through it.
    private readonly GraXpertService? _graxpert;
    // Where a per-frame background model gets computed: an accelerator in this
    // process, or the operator's browser. Null in the unit-test doubles, which
    // construct without DI; BGE is then simply off.
    private readonly BgeProducerRouter? _bgeRouter;
    // Created on the first frame that wants a background and kept for the
    // session, because it owns the current model and the recompute cadence.
    private BgeFrameCorrector? _bgeCorrector;
    public LiveStackPreProcStatus PreProcStatus { get; } = new();

    /// <summary>
    /// Whether a background model can be computed right now, read live so the
    /// LIVE settings panel is right while idle and not just mid-stack.
    ///
    /// True when the chosen path can serve a request: an accelerator in this
    /// process (Rockchip NPU, Hexagon, or a Vulkan GPU through ncnn), or a
    /// browser that is polling for work. False is a legitimate state and not an
    /// error: on a board with no accelerator and no tab open, subs are stacked
    /// with their gradient and counted.
    ///
    /// The GraXpert CLI is deliberately not a path here. It is the right
    /// fallback for a file in Studio and the wrong one inside a capture loop,
    /// where it costs seconds to tens of seconds of a session per sub.
    /// </summary>
    public bool BgeSupported => _bgeRouter?.CanRun ?? false;

    /// <summary>"host", "client" or "none": where a background model would be
    /// computed right now. Reported rather than inferred, so Auto's decision is
    /// visible instead of guessed at.</summary>
    public string BgeWhereChosen => _bgeRouter?.Name ?? "none";

    /// <summary>The accelerator the host path last used ("npu-rknn",
    /// "npu-qnn", "gpu-ncnn"), or null if it has not served one.</summary>
    public string? BgeHostLane => _bgeRouter?.HostLane;

    /// <summary>How many frames old the background in hand is, and how long the
    /// model took. Zero and null before the first one arrives.
    ///
    /// On the client path this is the whole round trip, which includes the
    /// browser noticing the job, so it is several seconds while the forward pass
    /// itself is tens of milliseconds. The browser reports its own pass to the
    /// status line; this number is what the session actually waited for, except
    /// that the session never waits, which is the point.</summary>
    public int BgeBackgroundAgeFrames { get; private set; }
    public double? BgeLastInferenceMs => _bgeCorrector?.Current?.ElapsedMs;

    /// <summary>Subs stacked without a correction this session.</summary>
    public int BgeFramesUncorrected => _bgeCorrector?.FramesUncorrected ?? 0;

    public LiveStackingService(ImageRelayService relay,
                                ILogger<LiveStackingService> logger,
                                ImageWriterService? writer = null,
                                ProfileService? profiles = null,
                                LiveStackPreProcessor? preProcessor = null,
                                EquipmentManager? equipment = null,
                                MeridianFlipService? meridian = null,
                                IGpuCompute? gpu = null,
                                GraXpertService? graxpert = null,
                                BgeProducerRouter? bgeRouter = null) {
        _relay = relay;
        _writer = writer;
        _logger = logger;
        _profiles = profiles;
        _preProcessor = preProcessor;
        _equipment = equipment;
        _meridian = meridian;
        _graxpert = graxpert;
        _bgeRouter = bgeRouter;
        // GPU compute is optional; null (and the test doubles) get the CPU path.
        _gpu = gpu ?? new CpuGpuCompute();
        // SNR-3: keep TargetSnr aligned with the active rig until the
        // user explicitly overrides via /api/livestack/target-snr.
        // ProfileService is optional in the ctor so the existing test
        // doubles (which instantiate without DI) keep working.
        if (profiles != null) {
            TargetSnr = profiles.ActiveEquipmentProfile?.TargetSnr;
            profiles.EquipmentProfileActivated += rig => {
                // Refresh only if no override is in place — the user's
                // session-level number sticks until they clear it.
                if (_targetSnrOverride == null) TargetSnr = rig?.TargetSnr;
                // LSPP-3: switching rigs invalidates the master cache
                // (different rig = different gain/binning likely).
                _preProcessor?.Reset();
                PreProcStatus.Reset();
            };
        }
    }
    /// <summary>
    /// Correct one frame for its background, and start a new model request when
    /// one is due.
    ///
    /// The model is a fixed 256x256 window whatever the sensor, so it is small
    /// enough to compute rarely and reuse: the gradient is optics plus sky in
    /// sensor coordinates and barely moves between subs. Everything frame-sized
    /// around it is plain arithmetic and stays here.
    ///
    /// This never waits for a producer. <c>AddFrameAsync</c> is awaited by the
    /// capture loop, so a frame corrects with the model already in hand and
    /// picks up a newer one when it arrives. Until the first one does, subs go
    /// into the stack with their gradient and are counted.
    ///
    /// What it replaces: a full-frame FITS written to a temporary file, a
    /// GraXpert subprocess (a venv Python interpreter on an SBC) and another
    /// FITS read back, per sub. About 100 MB of file traffic on a 26 MP frame
    /// before any inference began.
    /// </summary>
    private ushort[] ApplyBge(ushort[] data, ImageProperties props,
                              LiveStackPreProcSettings settings, string? filter) {
        if (_bgeRouter == null) return data;

        _bgeRouter.Where = settings.BgeWhere switch {
            "Host" => BgeWhere.Host,
            "Client" => BgeWhere.Client,
            _ => BgeWhere.Auto,
        };

        var corrector = _bgeCorrector ??= new BgeFrameCorrector(_bgeRouter, _logger);
        corrector.RecomputeEveryFrames = Math.Max(1, settings.BgeRecomputeEveryFrames);
        corrector.Correction = string.IsNullOrWhiteSpace(settings.BgeCorrection)
            ? "Subtraction" : settings.BgeCorrection;

        try {
            // Pre-debayer, so one plane: the mosaic. A background model wants
            // the low-frequency sky, which survives the downsample to 256x256
            // whether or not the CFA has been separated.
            var res = corrector.Apply(data, props.Width, props.Height, channels: 1,
                frameIndex: _frameCount + 1, filter: filter);
            BgeBackgroundAgeFrames = res.BackgroundAgeFrames;
            // A sub with no model yet is counted, not reported: it is the
            // ordinary start of a session, and LastBgeError never clears, so a
            // benign message here would sit in the red row all night.
            PreProcStatus.RecordServerBge(res.Corrected,
                res.Corrected || _bgeRouter.CanRun
                    ? null : "no background model path is available");
            return res.Pixels;
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Live-stack background extraction error on frame {N}",
                _frameCount + 1);
            PreProcStatus.RecordServerBge(ok: false, error: ex.Message);
            return data;
        }
    }

    private double? _targetSnrOverride;
    /// <summary>Called by the /api/livestack/target-snr endpoint to
    /// distinguish a session override from a rig-default refresh.</summary>
    public void SetTargetSnrOverride(double? value) {
        _targetSnrOverride = value;
        TargetSnr = value;
        RecomputeEta();
    }

    /// <summary>Subscribe to per-frame integration events. Handlers
    /// are awaited sequentially inside <see cref="AddFrameAsync"/>;
    /// a slow handler pauses the upstream capture loop. Returns an
    /// IDisposable that removes the subscription.</summary>
    public IDisposable SubscribeFrameIntegrated(LiveStackFrameHandler handler) {
        lock (_handlersLock) _frameHandlers.Add(handler);
        return new HandlerSub(this, handler);
    }

    /// <summary>Run the frame-integrated subscribers for one frame.
    ///
    /// <para>Snapshot the handlers and await them sequentially. A handler that
    /// throws is logged and swallowed: one bad subscriber cannot poison the
    /// chain. Slow handlers (auto-focus, recenter, dither) deliberately pause
    /// the upstream capture loop by extending this await.</para>
    ///
    /// <para>Its own method so the trigger chain can be exercised on a
    /// synthetic frame, which is the only way to test decisions that depend on
    /// equipment state at the instant a frame lands.</para></summary>
    internal async Task RaiseFrameIntegratedAsync(LiveStackFrameInfo info) {
        LiveStackFrameHandler[] handlers;
        lock (_handlersLock) handlers = _frameHandlers.ToArray();
        foreach (var h in handlers) {
            try { await h(info); }
            catch (Exception ex) {
                _logger.LogWarning(ex, "LiveStack frame handler threw (continuing)");
            }
        }
    }

    private sealed class HandlerSub : IDisposable {
        private readonly LiveStackingService _svc;
        private readonly LiveStackFrameHandler _h;
        public HandlerSub(LiveStackingService svc, LiveStackFrameHandler h) { _svc = svc; _h = h; }
        public void Dispose() {
            lock (_svc._handlersLock) _svc._frameHandlers.Remove(_h);
        }
    }

    /// <summary>Clear the accumulator + reference + counters and
    /// start a fresh stack on the next incoming frame. Does NOT
    /// flip IsRunning off — stacking stays armed and the new
    /// stack begins immediately when the next frame arrives. Used
    /// when the user switches targets and wants to start over.</summary>
    public void Reset() {
        // Outside the lock: the relay has its own gate and nothing here waits
        // on it. Without this the preview endpoint keeps answering with the
        // stack we are about to throw away.
        _relay.ClearStack();
        lock (_lock) {
            _stackBuffer = null;
            _countBuffer = null;
            // Re-resolve the working resolution on the next session (the rig or
            // the operator's choice may have changed since).
            _stackBin = 0;
            _lastFullResFrame = null;
            _stackR = null;
            _stackG = null;
            _stackB = null;
            _m2Buffer = null;
            _lumSumBuffer = null;
            _weightBuffer = null;
            _scratchNorm = null;
            _lastAligned = null;
            _lastAlignedFlipped = null;
            _refBackground = null;
            _refNoise = 0;
            _refSignal = 0;
            LastFrameWeight = 1;
            _scratchCal = null;
            _scratchCosmetic = null;
            _dbR = null; _dbG = null; _dbB = null;
            _warpR = null; _warpG = null; _warpB = null; _warpMono = null;
            _scratchSnr = null;
            RejectedPixels = 0;
            _colorActive = false;
            _bayerPattern = BayerPatternEnum.None;
            _lastGoodBayer = BayerPatternEnum.None;
            _colorDeferrals = 0;
            _colorDeferStart = null;
            _referenceStars = null;
            _flipped = false;
            _referencePier = PierSide.pierUnknown;
            MeridianFlipsHandled = 0;
            PolynomialFrames = 0;
            _frameCount = 0;
            _framesSavedToDisk = 0;
            _width = 0;
            _height = 0;
            _lastMetaData = null;
            _lastBitDepth = 16;
            _startedAt = null;
            _elapsedAccrued = TimeSpan.Zero;
            _elapsedSegmentStart = null;
            LastFrameMedianHfr = 0;
            LastFrameStarCount = 0;
            LastFrameSnr = 0;
            CumulativeSnr = 0;
            LastFrameMean = 0;
            LastFrameBackgroundAdu = 0;
            LastFramePeakAdu = 0;
            RejectedFrames = 0;
            AlignmentFailuresInARow = 0;
            FlipSinceLastIntegrated = false;
            LastRejectReason = null;
            LastRejectAt = null;
            _qualityHistory.Clear();
            LastEta = null;
            // LSPP-3+4: target switch -> drop the master cache so the
            // next frame re-resolves with the new filter/exposure/gain.
            _preProcessor?.Reset();
            PreProcStatus.Reset();
            // Drop the background model: a new target, binning or filter means a
        // different gradient, and reusing the old shape would bias the stack.
        _bgeCorrector?.Reset();
        BgeBackgroundAgeFrames = 0;
            _logger.LogInformation("Live stacking reset");
        }
        // MEMOPT: a session just released ~300+ MB of accumulators, scratch
        // and master-cache LOH arrays. Without an explicit compacting
        // collection the freed segments linger as fragmented LOH and RSS
        // never comes down on the SBC. Reset is a user-paced action
        // (target switch / stop), so a one-off blocking full GC here is
        // invisible; NEVER do this per frame. Outside the lock so a
        // concurrent frame isn't stalled behind the collection.
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    /// <summary>Pick the Bayer pattern to lock for a whole colour session,
    /// preferring dropout-proof sources over the per-frame CFA:
    ///   1. The frame's own <c>props.BayerPattern</c> if it carries one.
    ///   2. The per-rig BayerPatternOverride (camera-quirks map, else the
    ///      legacy per-rig field) — user-set, so it never drops out.
    /// Returns None when nothing resolves (mono camera, or an OSC frame-0
    /// CFA dropout with no override — the caller then DEFERS rather than
    /// commit the session to mono). Mirrors ImageRelayService's override
    /// resolution so the stack and the raw relay agree on the pattern.</summary>
    private BayerPatternEnum ResolveSessionBayer(ImageProperties props) {
        if (props.BayerPattern != BayerPatternEnum.None
                && props.BayerPattern != BayerPatternEnum.Auto) {
            return props.BayerPattern;
        }
        var raw = _profiles?.GetActiveCameraQuirks()?.BayerPatternOverride;
        if (string.IsNullOrWhiteSpace(raw))
            raw = _profiles?.ActiveEquipmentProfile?.BayerPatternOverride;
        if (!string.IsNullOrWhiteSpace(raw)
                && !string.Equals(raw, "Auto", StringComparison.OrdinalIgnoreCase)
                && Enum.TryParse<BayerPatternEnum>(raw, ignoreCase: true, out var p)
                && p != BayerPatternEnum.None
                && p != BayerPatternEnum.Auto) {
            return p;
        }
        // Last resort, and the one that stops a session flipping to mono
        // halfway through: a pattern this session already stacked with.
        //
        // A CFA dropout is a driver hiccup, not a change of sensor. Without
        // this the resolver answered None on the dropped frame, the deferral
        // budget (per session, never reset) eventually ran out, and the
        // re-init at that point locked _colorActive to false - so the operator
        // watched a colour stack turn monochrome mid-run with nothing in the
        // UI to explain it. The sensor did not stop being a colour sensor
        // because one frame arrived without its header.
        if (_lastGoodBayer != BayerPatternEnum.None
                && _lastGoodBayer != BayerPatternEnum.Auto) {
            return _lastGoodBayer;
        }
        return BayerPatternEnum.None;
    }

    /// <summary>Arm stacking AND clear the current accumulator. The
    /// "fresh start" path — use when the operator wants to begin a
    /// new target / discard whatever was stacked before. Prefer
    /// <see cref="Resume"/> when the operator paused mid-session
    /// and wants to keep building on the existing stack.</summary>
    public void Start() {
        Reset();
        _isRunning = true;
        // Segment starts when the first frame actually integrates
        // (BeginElapsedSegment in the AddFrame first-frame path), so
        // the counter reflects real integration, not arm-to-first-frame
        // dead time. Reset() already cleared the accumulator.
        _logger.LogInformation("Live stacking started (buffer reset)");
    }

    /// <summary>Begin (or resume) accruing integration time from now.
    /// No-op if a segment is already running. Called on the first
    /// integrated frame and on Resume(). Lock-guarded (Monitor is
    /// reentrant, so callers already holding _lock are fine).</summary>
    private void BeginElapsedSegment() {
        lock (_lock) _elapsedSegmentStart ??= DateTime.UtcNow;
    }

    /// <summary>Bank the running segment and stop accruing. Freezes
    /// ElapsedSeconds. Called on Stop() and when the duration cap
    /// fires. No-op if nothing is running. Lock-guarded so it can't
    /// race with a concurrent freeze on the frame path.</summary>
    private void FreezeElapsedSegment() {
        lock (_lock) {
            if (_elapsedSegmentStart is { } s) {
                _elapsedAccrued += DateTime.UtcNow - s;
                _elapsedSegmentStart = null;
            }
        }
    }

    /// <summary>Re-arm stacking WITHOUT clearing the accumulator. New
    /// frames continue to integrate into the running mean. Lets the
    /// operator pause (e.g. clouds rolled in), fix things, then pick
    /// up where they left off — typical workflow when wifi drops or
    /// you need to disconnect the laptop for a minute.</summary>
    public void Resume() {
        if (_frameCount == 0) {
            // Nothing to resume FROM — fall through to Start so the
            // first frame still establishes the reference. Avoids a
            // confusing state where Resume succeeds but the next
            // frame can't align to an empty buffer.
            Start();
            return;
        }
        _isRunning = true;
        // Resume accruing integration time from now (banks stay from the
        // earlier running segment(s)).
        BeginElapsedSegment();
        _logger.LogInformation("Live stacking resumed at {Count} frames", _frameCount);
    }

    /// <summary>Disarm stacking. Frames still flow through the relay
    /// + per-frame save path but no longer update the running mean.
    /// Pair with <see cref="Resume"/> to continue or
    /// <see cref="Start"/> to begin a new stack.</summary>
    public void Stop() {
        _isRunning = false;
        // Freeze the integration-time counter — a stopped stack must
        // not keep climbing (field report).
        FreezeElapsedSegment();
        // MEMOPT2: release the per-frame SCRATCH (~200 MB at 11 MP) while the
        // stack is stopped/paused. These are all reallocated lazily by
        // EnsureScratch on the next frame, so dropping them is invisible to a
        // resume — which CONTINUES the same stack, so the accumulators
        // (_stackR/G/B, _countBuffer, _m2/_lumSum) must stay resident and are
        // deliberately NOT freed here (that's what Reset() is for). Under the
        // lock so we don't null a buffer a frame in flight is mid-write on.
        lock (_lock) {
            _scratchCal = null;
            _dbR = null; _dbG = null; _dbB = null;
            _warpR = null; _warpG = null; _warpB = null; _warpMono = null;
            _scratchSnr = null;
            // Same reasoning for the retained full-resolution sub (~52 MB on a
            // 26 MP sensor): it only serves solves of a LIVE frame, and no new
            // frames arrive while stopped. The recentre path does not depend on
            // it either - SlewCenterService captures its own frame at bin 1.
            _lastFullResFrame = null;
        }
        _logger.LogInformation("Live stacking stopped after {Count} frames", _frameCount);
        // User-paced action (Stop button): compact the freed LOH scratch so RSS
        // actually comes back down on the SBC. Same rationale as Reset; NEVER
        // per frame. Outside the lock so a concurrent frame isn't stalled.
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    /// <summary>Record that a frame was dropped (not integrated) with the reason,
    /// so it surfaces in the WS status + LIVE tab instead of vanishing silently.</summary>
    private void RecordReject(string reason) {
        LastRejectReason = reason;
        LastRejectAt = DateTime.UtcNow;
        RejectedFrames++;
        _logger.LogInformation("Live stack: frame rejected — {Reason} (total dropped {N})",
            reason, RejectedFrames);
    }

    public async Task AddFrameAsync(IImageData imageData, CancellationToken ct = default,
            DateTime? exposureEndedUtc = null) {
        // Disk persistence runs INDEPENDENTLY of whether the stacker
        // is currently armed and INDEPENDENTLY of whether the
        // duration cap was reached — the user opted to keep raw
        // frames, so we should keep ALL of them. Stacking math
        // below short-circuits when disarmed / past cap, but the
        // archive doesn't.
        SaveFrameIfEnabled(imageData);

        if (!_isRunning) return;

        // Duration cap. Once the elapsed time crosses
        // MaxDurationSeconds, stop touching the accumulator —
        // further frames are saved to disk (above) and relayed to
        // clients, but the stacked preview holds steady at the
        // master that completed at the cap. Reset clears _startedAt
        // and the timer restarts on the next frame.
        if (DurationCapReached) {
            // Freeze the integration counter at the cap — past-cap frames
            // are saved/relayed but don't integrate, so they must not
            // advance the "total integration time" either.
            FreezeElapsedSegment();
            _logger.LogDebug("Live stack: duration cap reached ({Cap}s), skipping accumulation",
                MaxDurationSeconds);
            return;
        }

        // Part B3: while a meridian flip is running the mount is slewing
        // and settling, so any frame captured now is trailed/blurred.
        // Skip integration until the flip returns to Idle -- the frame is
        // still saved to disk (above) and the first good frame afterwards
        // is re-oriented by the alignment probe in B1. The exception is the
        // exposure the flip waited for: it ended guided, before the mount
        // moved, and only reaches the stacker once the flip has started.
        if (_meridian != null && _meridian.State != MeridianFlipState.Idle
                && _meridian.MountMovedBefore(exposureEndedUtc ?? DateTime.UtcNow)) {
            FlipSinceLastIntegrated = true;
            RecordReject($"meridian flip in progress ({_meridian.State})");
            return;
        }

        var props = imageData.Properties;
        var data = imageData.Data;

        _logger.LogInformation("Live stack: processing frame {N} ({W}x{H})",
            _frameCount + 1, props.Width, props.Height);

        // Mark the stacking math as active for the whole detect/align/integrate
        // pass (cleared in the finally below, even on a reject or throw) so the
        // UI can show a "Stacking…" indicator.
        _isStacking = true;
        try {

        // LSPP-4: per-frame pre-processing splice. Calibration runs here,
        // so the pixels we feed into StarDetector below are the calibrated
        // ones.
        var preProcSettings = _profiles?.ActiveEquipmentProfile?.LiveStackPreProcessing
                              ?? new LiveStackPreProcSettings();
        // Keep the stored flag in sync during stacking; BgeSupported is the
        // live source of truth (also valid while idle) the WS payload reads.
        PreProcStatus.BgeSupportedThisSession = BgeSupported;
        if (preProcSettings.CalibrationEnabled && _preProcessor != null) {
            // MEMOPT: calibrated pixels never escape AddFrameAsync (the relay
            // retains the RAW frame, the writer saves the RAW frame), so the
            // calibrated copy is written into session scratch instead of a
            // fresh ~18 MB array per frame.
            EnsureScratch(ref _scratchCal, imageData.Data.Length);
            var res = await _preProcessor.ApplyAsync(imageData, preProcSettings, _scratchCal, ct);
            if (res.Success && (res.MasterDarkUsed != null
                                || res.MasterFlatUsed != null
                                || res.MasterBiasUsed != null)) {
                // Calibration applied successfully -- swap in the
                // calibrated pixels for the rest of the pipeline.
                data = res.Pixels;
                PreProcStatus.RecordCalibrationApplied(res);
            } else if (!res.Success) {
                // Math threw / master corrupted -- fall back to raw
                // pixels so the session continues. Operator sees the
                // counter increment via WS, and the warning lands in
                // the debug log via the helper.
                _logger.LogWarning(
                    "Live-stack calibration failed for frame {N}: {Err}",
                    _frameCount + 1, res.Error);
                PreProcStatus.RecordCalibrationFallback(res.Error);
            } else {
                // Success but no masters matched (auto-match empty).
                // Don't penalise the counter as fallback -- nothing
                // went wrong, there just wasn't anything to apply.
                PreProcStatus.RecordCalibrationNoMatch();
            }
        }

        // Background extraction, so a Bortle 8 session can see its target
        // instead of the gradient. The model runs on the host's accelerator or
        // in the operator's browser and is reused across several subs; the
        // correction itself happens on every frame. Fully graceful: a frame
        // with no model yet goes into the stack uncorrected and counted.
        if (preProcSettings.BgeEnabled && _bgeRouter != null) {
            data = ApplyBge(data, props, preProcSettings, imageData.MetaData?.FilterWheel?.Filter);
        }

        // HOTPX: per-sub cosmetic correction. Kill fixed hot/cold sensor pixels
        // at the SOURCE — full-res, sensor orientation, BEFORE debayer + warp.
        // Debayer (bilinear) + warp (bilinear) smear a single hot Bayer site into
        // a sub-pixel-wandering fractional cloud, so per-pixel sigma rejection
        // never sees any one contribution exceed kappa*sigma yet the sum builds a
        // visible (usually green) trail. Removing it here fixes that from frame 1,
        // with or without dithering, no master dark required. CFA-aware on an OSC
        // mosaic so it samples same-Bayer neighbours instead of smearing it.
        // Complements sigma rejection (fixed defects here; transients there).
        // Binning happens AFTER this (masters + the mosaic must be full-res).
        if (_profiles?.ActiveEquipmentProfile?.LiveStackCosmetic ?? true) {
            // Never mutate the RAW frame the relay + writer retain; SaveFrameIfEnabled
            // already archived it above. Copy to scratch only when no earlier stage
            // (calibration / BGE) already handed us a private buffer.
            if (ReferenceEquals(data, imageData.Data)) {
                EnsureScratch(ref _scratchCosmetic, data.Length);
                Array.Copy(data, _scratchCosmetic!, data.Length);
                data = _scratchCosmetic!;
            }
            // Prefer the frame's own pattern; fall back to the last good one so a
            // transient CCD_CFA drop doesn't flip us to a non-CFA pass mid-session.
            var cfaPat = props.BayerPattern != BayerPatternEnum.None
                         && props.BayerPattern != BayerPatternEnum.Auto
                         ? props.BayerPattern : _lastGoodBayer;
            bool cosmeticCfa = cfaPat != BayerPatternEnum.None && cfaPat != BayerPatternEnum.Auto;
            try {
                var (cold, hot) = NINA.Image.ImageAnalysis.CosmeticCorrection.Apply(
                    data, props.Width, props.Height, 1,
                    sigmaCold: 5.0, sigmaHot: 3.0, amount: 1.0, cfa: cosmeticCfa);
                if ((cold + hot) > 0 && (_frameCount % 20) == 0)
                    _logger.LogInformation(
                        "Live stack cosmetic: {Hot} hot / {Cold} cold px removed (cfa={Cfa})",
                        hot, cold, cosmeticCfa);
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Live-stack cosmetic correction failed; feeding the uncorrected frame");
            }
        }

        // MEMOPT3: reduce the WORKING resolution of the stack. Every per-pixel
        // buffer of a session (count, R/G/B accumulators, the eight scratch
        // planes) scales with this, ~38 B/px in colour — 440 MB for an 11.7 MP
        // OSC frame at 1:1, ~990 MB for a 26 MP one, which simply does not fit
        // a 1-1.5 GB SBC. Binning happens AFTER calibration/BGE (their masters
        // are full-resolution) and AFTER SaveFrameIfEnabled, so the subs on disk
        // are always full res — only the EAA preview is reduced. Star detection
        // and alignment also get ~bin^2 cheaper, which helps the SBC keep
        // cadence. Reassigning `props` propagates the new size to everything
        // downstream, which all reads props.Width/Height.
        if (_stackBin <= 0) {
            _stackBin = ResolveStackBinning(props);
            if (_stackBin > 1) {
                _logger.LogInformation(
                    "Live stack: working resolution 1:{Bin} ({W}x{H} -> {NW}x{NH}){Auto}",
                    _stackBin, props.Width, props.Height,
                    props.Width / _stackBin, props.Height / _stackBin,
                    (_profiles?.ActiveEquipmentProfile?.LiveStackBinning ?? 0) <= 0 ? " [auto]" : "");
            }
        }
        if (_stackBin > 1) {
            bool isBayer = props.BayerPattern != BayerPatternEnum.None
                        && props.BayerPattern != BayerPatternEnum.Auto;
            data = BinFrame(data, props.Width, props.Height, _stackBin, isBayer,
                            out int binW, out int binH);
            props = props with { Width = binW, Height = binH };
            // Keep this sub at sensor resolution for anything that needs to
            // plate-solve. See LastFullResolutionFrame: from here on, every
            // downstream consumer sees the reduced geometry, and a solver
            // handed that has no stars left to work with.
            lock (_lock) { _lastFullResFrame = imageData; }
        }

        // StarDetector feeds StarMatcher for alignment and provides the HFR +
        // star count the trigger orchestrator (LSTR-3) runs on.
        //
        // CFA: detect on a pseudo-luminance, never on the raw mosaic. The
        // detector sets its threshold at median + 5 * MAD * 1.4826, and on a
        // mosaic the MAD does not measure noise at all: it measures the gap
        // between the R, G and B pedestals, which on an OSC sensor is thousands
        // of counts. Measured on a real 60 s light (ASI585MC, RGGB, gain 200,
        // 2026-09-05): mosaic MAD 3215, so the threshold landed at 37705 while
        // the frame's 99.99th percentile was 23221 — nothing but saturated
        // pixels could clear it, and the detector reported 2 to 3 stars in a
        // whole 8 MP frame while live stacking rejected perfectly good frames
        // for "alignment failed". The same frame through the 2x2 mean: MAD 162,
        // threshold 15423, 85 stars. BinFrame does not help here, it keeps the
        // mosaic by design so debayer still works downstream.
        var detectSrc = (props.BayerPattern != BayerPatternEnum.None
                         && props.BayerPattern != BayerPatternEnum.Auto)
            ? CfaPseudoLuminance(data, props.Width, props.Height)
            : data;
        var stars = _detector.Detect(detectSrc, props.Width, props.Height);
        _logger.LogDebug("Detected {Count} stars in frame", stars.Count);

        // Integration. A plain block: this was the server arm of an if/else
        // against a mode that handed the accumulator to the browser, and
        // keeping the block avoids re-flowing 300 lines to delete a condition.
        {
            ushort[]? alignedData;
            // Transform that aligned THIS frame onto the reference grid
            // (null for the reference frame / identity). In colour mode we
            // apply it per-debayered-plane instead of warping the raw CFA.
            AffineTransform? usedTransform = null;
            // Second-order refinement of usedTransform, when it clearly fits
            // the stars better (see PolynomialWarp); null = warp with the affine.
            PolynomialWarp? usedWarp = null;
            // This frame starts the session: it sets the background and
            // weight references and is never shifted or reweighted.
            bool isReference = false;

            lock (_lock) {
                // "First frame" means the first frame THIS BRANCH sees, not
                // the first of the session. The removed browser-side mode
                // counted frames without ever allocating an accumulator, so a
                // mid-session switch arrived here with a non-zero count and
                // null buffers, and integration dereferenced them:
                // NullReferenceException on every frame from then on, the frame
                // counter frozen, and nothing new to show when the operator
                // came back. Field log (Q6A, 30 Jul): the tablet stopped
                // reporting, the watchdog flipped the mode to Full at 23:55,
                // and every frame after that threw.
                bool needsInit = _frameCount == 0
                    || _countBuffer == null
                    || (_colorActive ? _stackR == null : _stackBuffer == null);
                if (needsInit && _frameCount > 0) {
                    _logger.LogInformation(
                        "Live stack: taking over the accumulation on the server after {N} client-side frame(s); "
                        + "this frame becomes the reference", _frameCount);
                    // Those frames were counted, never accumulated here, so the
                    // stack starts now: keeping the count would report an
                    // integration time the pixels do not have.
                    _frameCount = 0;
                }
                if (needsInit) {
                    // Resolve the effective Bayer pattern for the whole
                    // session from the most reliable source: the frame's own
                    // CFA, else the per-rig override (dropout-proof — the user
                    // set it, it never disappears). See ResolveSessionBayer.
                    var effectivePattern = ResolveSessionBayer(props);
                    bool wantColour = ColourWantedFor(effectivePattern);
                    bool haveUsablePattern = effectivePattern != BayerPatternEnum.None
                        && effectivePattern != BayerPatternEnum.Auto;

                    // Bayer-dropout DEFER: colour is wanted but the first
                    // frame carries no pattern and no override is set. Don't
                    // lock the session to mono on a transient CFA drop — skip
                    // this frame (LIVE keeps the last good frame) and retry on
                    // the next, which almost always carries the pattern. Cap
                    // it so a genuinely-mono setup with colour left on still
                    // proceeds (in mono) after a few seconds.
                    //
                    // Unless the backend positively reports a MONO sensor, in
                    // which case there is nothing to wait for: stack in mono on
                    // frame one. Only `false` short-circuits; `null` means the
                    // backend cannot tell and the deferral still applies.
                    bool knownMono = _equipment?.Camera?.IsColorSensor == false;
                    if (wantColour && !haveUsablePattern && knownMono) {
                        _logger.LogInformation(
                            "Live stack: the camera reports a mono sensor, so stacking in mono. Colour stacking is on for this rig but there is no CFA to wait for");
                    }
                    if (wantColour && !haveUsablePattern && !knownMono) {
                        _colorDeferStart ??= DateTime.UtcNow;
                        var waited = (DateTime.UtcNow - _colorDeferStart.Value).TotalSeconds;
                        if (_colorDeferrals < MaxColorDeferrals && waited < MaxColorDeferSeconds) {
                            _colorDeferrals++;
                            _logger.LogWarning(
                                "Live stack: first frame has no Bayer pattern (CFA dropout) but colour is on — deferring init ({N}/{Max}, {Waited:F0}s of {Budget:F0}s) instead of falling back to mono",
                                _colorDeferrals, MaxColorDeferrals, waited, MaxColorDeferSeconds);
                            RecordReject("waiting for a Bayer pattern (CFA dropout on first frame)");
                            return;
                        }
                        // Budget spent: this is a mono camera, not a hiccup.
                        // Say so plainly, and name the setting to change, or
                        // the operator only sees the deferral warnings.
                        _logger.LogInformation(
                            "Live stack: no Bayer pattern after {N} frame(s) / {Waited:F0}s, so this is a mono sensor. Stacking in mono; turn Colour stacking off for this rig (or set a Bayer pattern override) to skip the wait",
                            _colorDeferrals, waited);
                    }

                    // First frame: initialize buffers and set as reference.
                    // Stamp _startedAt (the "stack began" timestamp) and
                    // start accruing integration time. Reset clears both;
                    // the next first frame restarts the timer.
                    _startedAt = DateTime.UtcNow;
                    BeginElapsedSegment();
                    _width = props.Width;
                    _height = props.Height;
                    int pixelCount = _width * _height;
                    _countBuffer = new int[pixelCount];
                    _referenceStars = stars;
                    // Colour session? OSC frame + the per-rig toggle. Allocate
                    // the 3 plane accumulators once; the rest of the session
                    // debayers + integrates in colour. The mono accumulator is
                    // only allocated in the mono branch — a colour session
                    // never writes it, so allocating it there was ~35 MB of
                    // dead weight on a 9 MP sensor (MEMOPT).
                    _bayerPattern = effectivePattern;
                    _colorActive = wantColour && haveUsablePattern;
                    if (_colorActive) _lastGoodBayer = effectivePattern;
                    if (_colorActive) {
                        _stackR = new float[pixelCount];
                        _stackG = new float[pixelCount];
                        _stackB = new float[pixelCount];
                        _logger.LogInformation("Live stack: colour mode ON (pattern {P})", _bayerPattern);
                    } else {
                        _stackBuffer = new float[pixelCount];
                    }
                    // The rig's saved choices are the source of truth for a new
                    // session. The rejection toggle used to reach the stacker only
                    // when the operator clicked it, so after a restart the LIVE
                    // tab showed it on while the stacker ran with it off.
                    var rigLs = _profiles?.ActiveEquipmentProfile;
                    if (rigLs != null) {
                        SigmaRejection = rigLs.LiveStackSigmaRejection;
                        SigmaKappa = rigLs.LiveStackSigmaKappa > 0 ? rigLs.LiveStackSigmaKappa : SigmaKappa;
                        BackgroundNormalization = rigLs.LiveStackNormalizeBackground;
                        FrameWeighting = rigLs.LiveStackWeightFrames;
                    }
                    isReference = true;
                    _lastAligned = null;
                    _lastAlignedFlipped = null;
                    _refBackground = null;
                    LastFrameWeight = 1;
                    if (FrameWeighting) _weightBuffer = new float[pixelCount];
                    // Kappa-sigma rejection buffers (opt-in). Mono reuses
                    // _stackBuffer as the running sum + one M2 buffer; colour
                    // needs a separate luminance running sum since the channel
                    // accumulators aren't a luminance, and so does mono when
                    // frames are weighted (the sum is then a weighted one).
                    if (SigmaRejection) {
                        _m2Buffer = new float[pixelCount];
                        if (_colorActive || FrameWeighting) _lumSumBuffer = new float[pixelCount];
                        _logger.LogInformation("Live stack: kappa-sigma rejection ON (k={K})", SigmaKappa);
                    }
                    _logger.LogInformation("Live stack: background matching {Bg}, frame weighting {W}",
                        BackgroundNormalization ? "ON" : "off", FrameWeighting ? "ON" : "off");
                    // Part B2: remember the pier side at the reference so a
                    // later change can hint a flip before alignment proves it.
                    _referencePier = _equipment?.Telescope?.SideOfPier ?? PierSide.pierUnknown;
                    _flipped = false;
                    alignedData = data;
                } else {
                    if (props.Width != _width || props.Height != _height) {
                        RecordReject($"size mismatch {props.Width}x{props.Height} vs {_width}x{_height}");
                        return;
                    }

                    // Part B1+B2: orientation-aware alignment. Probe the
                    // orientation we expect first (the one we last matched,
                    // or "flipped" when the pier side changed), then the
                    // other. The reference accumulator never rotates -- a
                    // post-flip frame is warped back onto it.
                    var curPier = _equipment?.Telescope?.SideOfPier ?? PierSide.pierUnknown;
                    bool pierFlipHint = _referencePier != PierSide.pierUnknown
                        && curPier != PierSide.pierUnknown
                        && curPier != _referencePier;
                    // Probe the flipped orientation first when either the
                    // pier hint says so or we're already tracking a flip.
                    bool flippedFirst = _flipped || pierFlipHint;

                    alignedData = TryAlignOriented(stars, data, flippedFirst,
                        MayProbeFlipped(_referencePier, curPier, _flipped), out bool usedFlipped, out usedTransform,
                        out usedWarp);
                    if (alignedData == null) {
                        RecordReject($"alignment failed ({stars.Count} stars detected)");
                        AlignmentFailuresInARow++;
                        // A flip that the mount reports also counts when the
                        // flip ran outside this service's view (by hand).
                        if (pierFlipHint) FlipSinceLastIntegrated = true;
                        try { AlignmentFailed?.Invoke(AlignmentFailuresInARow); }
                        catch (Exception ex) { _logger.LogDebug(ex, "AlignmentFailed handler threw"); }
                        return;
                    }

                    if (usedFlipped != _flipped) {
                        // Orientation toggled -> a meridian flip happened
                        // (or the mount flipped back). Count it and keep
                        // probing this orientation first from now on.
                        _flipped = usedFlipped;
                        MeridianFlipsHandled++;
                        _logger.LogInformation(
                            "Live stack: meridian flip handled, now stacking {Orient} frames (total flips={N})",
                            usedFlipped ? "180-deg-rotated" : "reference-orientation",
                            MeridianFlipsHandled);
                    }
                }

                if (_colorActive) {
                    // Colour: debayer the ORIGINAL frame to RGB, then warp
                    // each plane with the transform that aligned it (null =
                    // reference, no warp). Interpolation stays within a
                    // colour channel, so no CFA smear. Accumulate per channel
                    // into the 3 buffers, sharing one coverage count.
                    // MEMOPT: both stages write into session scratch — these
                    // planes are consumed by the accumulate loop below and
                    // never escape, so 6× ushort[N] (~108 MB on 9 MP) of
                    // per-frame LOH churn becomes a fixed session allocation.
                    int pc = _width * _height;
                    EnsureScratch(ref _dbR, pc);
                    EnsureScratch(ref _dbG, pc);
                    EnsureScratch(ref _dbB, pc);
                    BayerDebayer.Bilinear(data, _width, _height, _bayerPattern, _dbR!, _dbG!, _dbB!);
                    ushort[] r = _dbR!, g = _dbG!, b = _dbB!;
                    // Background + noise on the unwarped planes (the warp's
                    // empty border would bias them).
                    var nst = (BackgroundNormalization || FrameWeighting)
                        ? LiveStackFrameNorm.ForPlanes(new[] { r, g, b }, _width, _height) : null;
                    double w = NoteFrameStats(nst, stars, isReference);
                    if (usedTransform != null) {
                        EnsureScratch(ref _warpR, pc);
                        EnsureScratch(ref _warpG, pc);
                        EnsureScratch(ref _warpB, pc);
                        if (usedWarp != null) {
                            r = ImageResampler.ApplyWarp(r, _width, _height, usedWarp, _warpR!);
                            g = ImageResampler.ApplyWarp(g, _width, _height, usedWarp, _warpG!);
                            b = ImageResampler.ApplyWarp(b, _width, _height, usedWarp, _warpB!);
                        } else {
                            r = ImageResampler.ApplyTransform(r, _width, _height, usedTransform, _warpR!);
                            g = ImageResampler.ApplyTransform(g, _width, _height, usedTransform, _warpG!);
                            b = ImageResampler.ApplyTransform(b, _width, _height, usedTransform, _warpB!);
                        }
                    }
                    if (BackgroundNormalization && nst != null && _refBackground is { Length: 3 } rb && !isReference) {
                        LiveStackFrameNorm.Subtract(r, nst.Background[0] - rb[0]);
                        LiveStackFrameNorm.Subtract(g, nst.Background[1] - rb[1]);
                        LiveStackFrameNorm.Subtract(b, nst.Background[2] - rb[2]);
                    }
                    int accN = Math.Min(r.Length, _stackR!.Length);
                    bool rej = SigmaRejection && _m2Buffer != null && _lumSumBuffer != null;
                    float wf = (float)w;
                    var wbuf = _weightBuffer;
                    for (int i = 0; i < accN; i++) {
                        // Off-canvas after warp is 0 in all three planes.
                        if (r[i] > 0 || g[i] > 0 || b[i] > 0) {
                            if (rej) {
                                // Reject on luminance: an outlier in brightness
                                // (cosmic ray, hot pixel) drops the whole RGB
                                // triple so colour balance isn't skewed.
                                double lum = 0.299 * r[i] + 0.587 * g[i] + 0.114 * b[i];
                                if (!KappaSigmaStack.Accept(_lumSumBuffer!, _countBuffer!, _m2Buffer!,
                                        i, lum, SigmaMinFrames, SigmaKappa)) {
                                    RejectedPixels++;
                                    continue;
                                }
                                _stackR![i] += wf * r[i];
                                _stackG![i] += wf * g[i];
                                _stackB![i] += wf * b[i];
                                if (wbuf != null) wbuf[i] += wf;
                                // Update increments the shared count for us.
                                KappaSigmaStack.Update(_lumSumBuffer!, _countBuffer!, _m2Buffer!, i, lum);
                            } else {
                                _stackR![i] += wf * r[i];
                                _stackG![i] += wf * g[i];
                                _stackB![i] += wf * b[i];
                                if (wbuf != null) wbuf[i] += wf;
                                _countBuffer![i]++;
                            }
                        }
                    }
                } else {
                    // Mono: accumulate the aligned CFA/mono frame (running
                    // average), on the GPU when available, CPU otherwise.
                    bool cfaMono = props.BayerPattern != BayerPatternEnum.None
                                   && props.BayerPattern != BayerPatternEnum.Auto;
                    var nst = (BackgroundNormalization || FrameWeighting)
                        ? LiveStackFrameNorm.ForMosaic(data, _width, _height, cfaMono) : null;
                    double w = NoteFrameStats(nst, stars, isReference);
                    if (BackgroundNormalization && nst != null && _refBackground is { } rb
                            && rb.Length == nst.Background.Length && !isReference) {
                        var offs = nst.Background.Select((v, k) => v - rb[k]).ToArray();
                        if (offs.Any(o => Math.Abs(o) >= 0.5)) {
                            // Never shift the camera's own buffer, which the
                            // relay and the writer still hold.
                            if (ReferenceEquals(alignedData, imageData.Data)) {
                                EnsureScratch(ref _scratchNorm, alignedData.Length);
                                Array.Copy(alignedData, _scratchNorm!, alignedData.Length);
                                alignedData = _scratchNorm!;
                            }
                            LiveStackFrameNorm.SubtractMosaic(alignedData, _width, _height, offs);
                        }
                    }
                    int accN = Math.Min(alignedData.Length, _stackBuffer!.Length);
                    float wf = (float)w;
                    if (SigmaRejection && _m2Buffer != null && _lumSumBuffer != null) {
                        // Weighted frames: the Welford statistics run on their
                        // own running sum, since _stackBuffer is a weighted one.
                        for (int i = 0; i < accN; i++) {
                            ushort v = alignedData[i];
                            if (v == 0) continue;
                            if (!KappaSigmaStack.Accept(_lumSumBuffer, _countBuffer!, _m2Buffer,
                                    i, v, SigmaMinFrames, SigmaKappa)) {
                                RejectedPixels++;
                                continue;
                            }
                            _stackBuffer[i] += wf * v;
                            if (_weightBuffer != null) _weightBuffer[i] += wf;
                            KappaSigmaStack.Update(_lumSumBuffer, _countBuffer!, _m2Buffer, i, v);
                        }
                    } else if (_weightBuffer != null) {
                        // Weighted running mean on the CPU (the GPU kernel adds
                        // whole frames with a count, not a weight).
                        var wb = _weightBuffer;
                        var sb = _stackBuffer;
                        var cb = _countBuffer!;
                        var ad = alignedData;
                        Parallel.For(0, accN / 65536 + 1, part => {
                            int a = part * 65536, e = Math.Min(accN, a + 65536);
                            for (int i = a; i < e; i++) {
                                if (ad[i] == 0) continue;
                                sb[i] += wf * ad[i];
                                wb[i] += wf;
                                cb[i]++;
                            }
                        });
                    } else if (SigmaRejection && _m2Buffer != null) {
                        // Kappa-sigma path: per-pixel Welford + reject before
                        // folding in (no GPU kernel; runs on CPU).
                        for (int i = 0; i < accN; i++) {
                            if (alignedData[i] > 0 &&
                                !KappaSigmaStack.Accumulate(_stackBuffer, _countBuffer!, _m2Buffer,
                                    i, alignedData[i], SigmaMinFrames, SigmaKappa)) {
                                RejectedPixels++;
                            }
                        }
                    } else if (!_gpu.TryAccumulate(alignedData, _stackBuffer!, _countBuffer!, accN)) {
                        for (int i = 0; i < accN; i++) {
                            if (alignedData[i] > 0) {
                                _stackBuffer[i] += alignedData[i];
                                _countBuffer![i]++;
                            }
                        }
                    }
                }

                _frameCount++;
                AlignmentFailuresInARow = 0;
                FlipSinceLastIntegrated = false;
                // Retain for SaveCurrentStack: the master inherits the
                // last frame's BITPIX + camera/target headers.
                _lastBitDepth = props.BitDepth;
                _lastMetaData = imageData.MetaData;
            }

            // Where this frame sat against the reference: the pointing
            // watchdog compares it with what the mount says it did.
            try {
                FrameAligned?.Invoke(new LiveFrameAlignment(_frameCount,
                    usedTransform?.Tx ?? 0, usedTransform?.Ty ?? 0, _flipped, DateTime.UtcNow));
            } catch (Exception ex) {
                _logger.LogDebug(ex, "FrameAligned subscriber failed");
            }

            // LIVE-TRACE (FIELD6-8): one line per integrated frame answering
            // "why is the LIVE view mono?" end-to-end. Deliberately verbose and
            // deliberately at Information so it lands in the in-app LOG panel —
            // LIVE frames are minutes apart, so this is not spam. Reads:
            //   in{}      what the camera/driver actually handed us THIS frame
            //             (bayer=None here on an OSC == a CCD_CFA dropout)
            //   session{} the decisions latched on frame #0 and never revisited:
            //             colorActive is THE switch that picks the branch below
            //   align{}   identity on the reference frame; "warped" afterwards.
            //             In the mono branch the warp is applied to the RAW CFA
            //             mosaic, which destroys the Bayer phase — if out{} then
            //             still claims bayer=<pattern>, the client debayers
            //             mush and renders grey. That combination is the bug.
            //   out{}     what we are about to tell the client this frame IS
            var traceIn = $"in{{bayer={props.BayerPattern} ch={props.Channels} bd={props.BitDepth} {props.Width}x{props.Height}}}";
            // Log the DECISION and its inputs, not just the override. The
            // previous line printed only the override, so a session reading
            // `colorStackingToggle=False` looked like a user setting when it
            // was really "nobody ever set this" — which is what hid the bug.
            var traceOverride = ColorStacking?.ToString() ?? "auto";
            var traceSensor = _equipment?.Camera?.IsColorSensor?.ToString() ?? "unknown";
            var traceSession = $"session{{colorActive={_colorActive} pattern={_bayerPattern} lastGood={_lastGoodBayer} deferrals={_colorDeferrals} colourWanted={ColourWanted} override={traceOverride} sensorIsColour={traceSensor}}}";
            var traceAlign = $"align{{{(usedTransform == null ? "identity(reference,no-warp)" : "WARPED")}}}";
            _logger.LogInformation(
                "LIVE-TRACE frame=#{N} {In} {Session} {Align} out{{branch={Branch}}}",
                _frameCount, traceIn, traceSession, traceAlign,
                _colorActive ? "COLOUR(debayer-per-plane -> RGB JPEG)"
                             : "MONO(raw-CFA stack -> single-channel relay)");

            // Generate stacked result and relay to clients.
            if (_colorActive) {
                // Colour: broadcast the debayered RGB stack as a DOWNSAMPLED
                // 16-bit raw frame, three planes in one payload. The client
                // stretches it and builds its histogram from it, exactly as it
                // already does for a mono stack.
                var rgbPixels = GetStackedResultRgb();
                var rgbProps = new ImageProperties {
                    Width = _width, Height = _height, BitDepth = props.BitDepth,
                    Channels = 3,
                    IsBayered = false,
                    BayerPattern = BayerPatternEnum.None
                };
                var rgbImage = new BaseImageData(rgbPixels, rgbProps, imageData.MetaData);
                // 16-bit RGB is roughly ten times the bytes of the JPEG this
                // replaced, so the cap is not optional: a full-frame 4144x2822
                // colour stack is 70 MB on the wire. PreviewMaxDim is the
                // operator's existing Appearance "Preview quality" lever; the
                // 0/native sentinel is deliberately NOT honoured here, because
                // native means tens of megabytes per integrated frame over a
                // field WiFi link. The full-resolution stack is still what the
                // relay caches for annotate, plate solve and the preview
                // endpoint — only the wire copy is reduced.
                int rawDim = PreviewMaxDim <= 0
                    ? RawColorPreviewMaxDim
                    : Math.Clamp(PreviewMaxDim, 512, RawColorPreviewMaxDim);
                _logger.LogInformation(
                    "LIVE-TRACE   -> RelayRgbRawAsync kind=LiveStack ch=3 bayer=None rawDim={Dim} (client stretches and builds its own histogram)",
                    rawDim);
                await _relay.RelayRgbRawAsync(rgbImage, maxDim: rawDim,
                                              kind: FrameKind.LiveStack, ct: ct);
            } else {
                // Stabilize the relayed Bayer pattern: a single frame whose
                // CCD_CFA was momentarily empty (BayerPattern=None) must not
                // flip the LIVE display to mono. Reuse the last good pattern.
                if (props.BayerPattern != BayerPatternEnum.None
                        && props.BayerPattern != BayerPatternEnum.Auto)
                    _lastGoodBayer = props.BayerPattern;
                var relayBayer = (props.BayerPattern != BayerPatternEnum.None
                        && props.BayerPattern != BayerPatternEnum.Auto)
                    ? props.BayerPattern : _lastGoodBayer;
                var stackedPixels = GetStackedResult();
                var stackedProps = new ImageProperties {
                    Width = _width,
                    Height = _height,
                    BitDepth = props.BitDepth,
                    IsBayered = relayBayer != BayerPatternEnum.None,
                    BayerPattern = relayBayer
                };
                var stackedImage = new BaseImageData(stackedPixels, stackedProps, imageData.MetaData);
                // LIVE-TRACE: the smoking-gun line. If this says bayer=<pattern>
                // AND the align{} above said WARPED, we are handing the client a
                // CFA mosaic whose Bayer phase the warp already destroyed and
                // telling it to debayer anyway -> grey. Frame #0 (identity) looks
                // right, every frame after it degrades: exactly "colour flashes,
                // then B&W". Same defect the WASM client-mode stacker had
                // (fixed 7f2a7d17 by debayering+warping per plane, then
                // re-mosaicing) — the server's mono branch never got that fix.
                _logger.LogInformation(
                    "LIVE-TRACE   -> RelayImageAsync kind=LiveStack ch=1 isBayered={IsB} bayer={Bayer} (client WILL debayer this) srcBayerThisFrame={Src} usedLastGoodFallback={Fallback}",
                    stackedProps.IsBayered, relayBayer, props.BayerPattern,
                    props.BayerPattern != relayBayer);
                await _relay.RelayImageAsync(stackedImage, FrameKind.LiveStack, ct);
            }
        }

        // Compute median HFR from the already-detected stars (no extra
        // pixel pass). Falls back to 0 when no stars, handlers that
        // care about HFR should treat 0 as "no data this frame".
        double medianHfr = 0;
        if (stars.Count > 0) {
            var sorted = stars.Select(s => s.HFR).Where(h => h > 0).OrderBy(h => h).ToList();
            if (sorted.Count > 0) medianHfr = sorted[sorted.Count / 2];
        }
        LastFrameMedianHfr = medianHfr;
        LastFrameStarCount = stars.Count;

        // SNR-4: per-frame + cumulative background SNR.
        // - LastFrameSnr is the snap-quality of the incoming frame.
        //   Cheap (one extra pixel pass that piggy-backs on the same
        //   median/MAD we already need for the stretch path).
        // - CumulativeSnr is the SNR of the running-mean accumulator,
        //   computed from _accumulator.
        try {
            var (fSnr, fMedian, fMax) = ImageStatistics.ComputeBackgroundSnrWithStats(imageData.Data);
            LastFrameSnr = fSnr;
            LastFrameBackgroundAdu = fMedian;
            LastFramePeakAdu = fMax;
            LastFrameMean = ImageStatistics.ComputeMean(imageData.Data);
            CumulativeSnr = ComputeCumulativeSnrFromAccumulator();
            RecordQualitySample(_frameCount, medianHfr, stars.Count);
            RecomputeEta();
        } catch (Exception ex) {
            _logger.LogDebug(ex, "Live stack: SNR computation failed (non-fatal)");
        }

        _logger.LogInformation("Live stack: frame {N} added, {Stars} stars (HFR={Hfr:F2}, snr={Snr:F1} cum={Cum:F1})",
            _frameCount, stars.Count, medianHfr, LastFrameSnr, CumulativeSnr);


        await RaiseFrameIntegratedAsync(new LiveStackFrameInfo(
            _frameCount, imageData, medianHfr, stars.Count, DateTime.UtcNow,
            FrameSnr: LastFrameSnr, CumulativeSnr: CumulativeSnr));
        } finally {
            _isStacking = false;
        }
    }

    // ===== Meridian-flip alignment helpers (Part B) ==============
    //
    // Callers hold _lock (these read _referenceStars / _width / _height).

    /// <summary>
    /// Try to align <paramref name="data"/> onto the reference grid in both
    /// orientations, probing <paramref name="flippedFirst"/> first. Returns
    /// the warped pixels (reference orientation) or null if neither
    /// orientation registers. <paramref name="usedFlipped"/> reports which
    /// orientation won so the caller can track flip state.
    /// </summary>
    private ushort[]? TryAlignOriented(List<DetectedStar> stars, ushort[] data,
                                       bool flippedFirst, bool mayFlip, out bool usedFlipped,
                                       out AffineTransform? used, out PolynomialWarp? warp) {
        usedFlipped = false;
        used = null;
        warp = null;
        var order = !mayFlip ? new[] { false }
            : flippedFirst ? new[] { true, false } : new[] { false, true };
        foreach (var flip in order) {
            if (!flip) {
                // Every frame matches against the FIRST frame's stars, so the
                // offset to recover grows with the session: tracking drift and
                // each dither walk the pointing away from where frame 1 sat.
                // The 50 px default is the fast common case (consecutive frames
                // barely move); when it fails on a frame that plainly has stars,
                // the cause is almost always that the accumulated offset simply
                // exceeded that window — a long pause and resume is the extreme
                // of it (field, 2026-08-13: a resumed stack dropped frame after
                // frame, each with 200 stars, until a reset re-anchored). So on
                // failure, retry once with the wide radius the flip path uses,
                // gated on enough stars that the vote histogram stays trustworthy
                // (a sparse field widened would invite a false match).
                // Predict from the last frame that aligned: carried through its
                // transform, this frame's stars sit a frame's drift (plus a
                // dither) from the reference stars, well inside the tight
                // window however far the session has drifted overall.
                AffineTransform? t = null;
                var prior = _lastAligned;
                if (prior != null) {
                    var residual = StarMatcher.Match(_referenceStars!, TransformStars(stars, prior));
                    if (residual != null) {
                        t = AffineTransform.Compose(residual, prior);
                        if (CentreShift(t, prior) > MaxPredictedJumpPx) t = null;
                        else t = Supported(t, stars, "predicted");
                    }
                }
                if (t == null) {
                    // From scratch against the reference. Once the drift is past
                    // the 50 px window this search has no true votes left, and
                    // three chance coincidences can carry a false solution that
                    // still passes as rigid: on Abell 370 (2026-11-07) eight
                    // frames 65 px out landed at dx=147 dy=-75, each a ghost copy
                    // of the field in the stack. A result that far from the last
                    // aligned frame goes to the wide search, which asks for more
                    // agreement, instead of straight into the stack.
                    t = StarMatcher.Match(_referenceStars!, stars);
                    if (t != null && prior != null && CentreShift(t, prior) > MaxPredictedJumpPx) {
                        _logger.LogInformation(
                            "Live stack: tight match dx={Tx:F0} dy={Ty:F0} jumps {J:F0} px from the last aligned frame; "
                            + "checking it with the wide search", t.Tx, t.Ty, CentreShift(t, prior));
                        t = null;
                    }
                    if (t != null) t = Supported(t, stars, "tight");
                }
                if (t == null
                        && stars.Count >= WideMatchMinStars
                        && (_referenceStars?.Count ?? 0) >= WideMatchMinStars) {
                    // Then wider still: a rig that shifts by a few arcminutes
                    // (a cable pulling, the tripod settling) lands 250+ px away
                    // on a fine pixel scale, and every frame after it was
                    // dropped until a reset.
                    foreach (var radius in WideMatchRadii) {
                        t = StarMatcher.Match(_referenceStars!, stars, maxSearchRadius: radius,
                            minVotes: WideMatchMinVotes);
                        if (t != null) t = Supported(t, stars, "wide");
                        if (t != null) break;
                    }
                    if (t != null) {
                        _logger.LogInformation(
                            "Frame aligned only at the wide radius: drift dx={Tx:F0} dy={Ty:F0} px "
                            + "from the reference — the tight window would have dropped it",
                            t.Tx, t.Ty);
                    }
                }
                if (t != null) {
                    usedFlipped = false;
                    used = t;
                    _lastAligned = t;
                    _logger.LogDebug("Frame aligned (reference orientation): dx={Tx:F1} dy={Ty:F1}",
                        t.Tx, t.Ty);
                    warp = RefineWarp(stars, t);
                    return Warp(data, t, warp);
                }
            } else {
                // The composed transform takes the frame's own star positions
                // to the reference, so the warp and its refinement use the
                // unrotated frame.
                var composed = AlignFlipped(stars);
                if (composed == null) continue;
                usedFlipped = true;
                used = composed;
                _lastAlignedFlipped = composed;
                _logger.LogDebug("Frame aligned (flipped): rotation {Deg:F2} deg, dx={Tx:F1} dy={Ty:F1}",
                    RotationDeg(composed), composed.Tx, composed.Ty);
                warp = RefineWarp(stars, composed);
                return Warp(data, composed, warp);
            }
        }
        return null;
    }

    /// <summary>
    /// Align a frame that arrives rotated by about 180 degrees after a meridian
    /// flip, or null when it doesn't register. Callers hold _lock.
    ///
    /// <para>The matcher only searches a translation: it votes on star offsets
    /// in 5 px bins, so a rotation left in the stars scatters the votes. A
    /// session has always rotated a little since its reference frame (polar
    /// alignment is never perfect: 1.2 degrees in two hours on T Cep), and the
    /// frames before the flip only aligned because each was predicted through
    /// the last one. Rotating a post-flip frame by exactly 180 degrees left that
    /// rotation in, which on a large sensor moves the corners tens of pixels,
    /// and every frame after the flip was dropped as "alignment failed" with
    /// plenty of stars in it. So this rotates by 180 degrees plus the rotation
    /// the session had reached, tries a few angles around it, and searches the
    /// translation as widely as the reference-orientation path does, because a
    /// recentering after the flip puts the frame back on the target, not where
    /// the reference was. Once a flipped frame aligned, the next ones are
    /// predicted from it, like the frames before the flip.</para>
    /// </summary>
    private AffineTransform? AlignFlipped(List<DetectedStar> stars) {
        if (_referenceStars == null) return null;

        var prior = _lastAlignedFlipped;
        if (prior != null) {
            var residual = StarMatcher.Match(_referenceStars, TransformStars(stars, prior));
            if (residual != null) {
                var t = AffineTransform.Compose(residual, prior);
                if (CentreShift(t, prior) <= MaxPredictedJumpPx && Supported(t, stars, "flipped, predicted") is { } ok)
                    return ok;
            }
        }
        if (stars.Count < WideMatchMinStars || _referenceStars.Count < WideMatchMinStars) return null;

        // The rotation the session last aligned at, beyond the 180 degrees.
        double baseDeg = prior != null ? NormalizeDeg(RotationDeg(prior) - 180)
            : _lastAligned != null ? RotationDeg(_lastAligned) : 0;
        foreach (double offset in FlipAngleOffsetsDeg) {
            var start = RotationAbout(180 + baseDeg + offset, _width, _height);
            var rotStars = TransformStars(stars, start);
            foreach (double radius in WideMatchRadii) {
                var r = StarMatcher.Match(_referenceStars, rotStars, maxSearchRadius: radius,
                    minVotes: WideMatchMinVotes);
                if (r == null) continue;
                var t = Supported(AffineTransform.Compose(r, start), stars, "flipped");
                if (t == null) continue;
                if (offset != 0 || radius > WideMatchRadii[0])
                    _logger.LogInformation(
                        "Live stack: post-flip frame aligned at {Deg:F2} deg beyond 180 (searched from {Base:F2}), "
                        + "dx={Tx:F0} dy={Ty:F0} px", NormalizeDeg(RotationDeg(t) - 180), baseDeg, t.Tx, t.Ty);
                return t;
            }
        }
        return null;
    }

    /// <summary>Angles tried around the session's rotation for a post-flip
    /// frame, nearest first. Half a degree apart keeps the corners of a 6000 px
    /// sensor within the matcher's reach between two tries.</summary>
    private static readonly double[] FlipAngleOffsetsDeg = { 0, 0.5, -0.5, 1, -1, 1.5, -1.5, 2, -2, 3, -3 };

    /// <summary>Rotation by <paramref name="deg"/> about the frame centre.</summary>
    internal static AffineTransform RotationAbout(double deg, int width, int height) {
        double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
        double cx = (width - 1) / 2.0, cy = (height - 1) / 2.0;
        return new AffineTransform {
            M00 = c, M01 = -s, M10 = s, M11 = c,
            Tx = cx - c * cx + s * cy,
            Ty = cy - s * cx - c * cy
        };
    }

    /// <summary>Rotation angle of an alignment, in degrees (-180..180].</summary>
    internal static double RotationDeg(AffineTransform t) => Math.Atan2(t.M10, t.M00) * 180 / Math.PI;

    private static double NormalizeDeg(double d) {
        d %= 360;
        if (d > 180) d -= 360;
        if (d <= -180) d += 360;
        return d;
    }

    /// <summary>Affine warp + bilinear resample, on the GPU when available
    /// (<see cref="IGpuCompute"/>) and on the CPU otherwise. The CPU helper is
    /// the canonical fallback whenever the GPU declines.</summary>
    /// <summary>Record the reference's background, noise and star signal on
    /// the reference frame, and return this frame's weight (1 for the
    /// reference, or with weighting off). Callers hold _lock.</summary>
    private double NoteFrameStats(LiveStackFrameNorm.Stats? st, List<DetectedStar> stars, bool isReference) {
        double signal = FrameWeighting ? LiveStackFrameNorm.StarSignal(stars) : 0;
        if (isReference || _refBackground == null) {
            if (st != null) {
                _refBackground = st.Background;
                _refNoise = st.Noise;
            }
            _refSignal = signal;
            LastFrameWeight = 1;
            return 1;
        }
        double w = FrameWeighting && st != null
            ? LiveStackFrameNorm.Weight(_refNoise, st.Noise, _refSignal, signal) : 1;
        LastFrameWeight = w;
        if (st != null && (w < 0.5 || _logger.IsEnabled(LogLevel.Debug))) {
            var shift = string.Join("/", st.Background.Select((v, k) => (v - _refBackground[k]).ToString("F0")));
            if (w < 0.5)
                _logger.LogInformation(
                    "Live stack: frame {N} weighted {W:F2} (noise {Noise:F1} vs {RefNoise:F1}, background shift {Shift})",
                    _frameCount + 1, w, st.Noise, _refNoise, shift);
            else
                _logger.LogDebug("Live stack: frame {N} weight {W:F2}, background shift {Shift}",
                    _frameCount + 1, w, shift);
        }
        return w;
    }

    /// <summary>Second-order refinement of an affine match, or null to keep
    /// the affine. Callers hold _lock.</summary>
    private PolynomialWarp? RefineWarp(List<DetectedStar> stars, AffineTransform t) {
        if (!PolynomialAlignment || _referenceStars == null) return null;
        var w = PolynomialWarp.FromStars(_referenceStars, stars, t, _width, _height);
        if (w != null) {
            PolynomialFrames++;
            _logger.LogDebug("Frame registered with a 2nd-order warp: {N} stars, residual {Rms:F2} px",
                w.Pairs, w.RmsResidual);
        }
        return w;
    }

    private ushort[] Warp(ushort[] data, AffineTransform t, PolynomialWarp? warp = null) {
        // A CFA mosaic must not be resampled as one image: bilinear blending
        // mixes neighbours that are different colours, and the shift moves the
        // pattern off phase. The client is then told to debayer the result, so
        // frame #0 (identity, never warped) looked right and every frame after
        // it degraded into grey with mosaic banding — the exact field report on
        // the Q6A. Debayer, warp each plane, remosaic back onto the reference
        // phase; interpolation then stays inside one colour channel.
        //
        // Only for the mono-CFA branch. When _colorActive the caller throws
        // this result away and warps the planes itself from the original frame
        // (see the _colorActive block in AddFrameAsync), so doing it here too
        // would be three plane warps of pure waste.
        if (!_colorActive
                && _bayerPattern != BayerPatternEnum.None
                && _bayerPattern != BayerPatternEnum.Auto) {
            int pc = _width * _height;
            EnsureScratch(ref _dbR, pc);
            EnsureScratch(ref _dbG, pc);
            EnsureScratch(ref _dbB, pc);
            BayerDebayer.Bilinear(data, _width, _height, _bayerPattern, _dbR!, _dbG!, _dbB!);
            EnsureScratch(ref _warpR, pc);
            EnsureScratch(ref _warpG, pc);
            EnsureScratch(ref _warpB, pc);
            var wr = warp != null ? ImageResampler.ApplyWarp(_dbR!, _width, _height, warp, _warpR!)
                                  : ImageResampler.ApplyTransform(_dbR!, _width, _height, t, _warpR!);
            var wg = warp != null ? ImageResampler.ApplyWarp(_dbG!, _width, _height, warp, _warpG!)
                                  : ImageResampler.ApplyTransform(_dbG!, _width, _height, t, _warpG!);
            var wb = warp != null ? ImageResampler.ApplyWarp(_dbB!, _width, _height, warp, _warpB!)
                                  : ImageResampler.ApplyTransform(_dbB!, _width, _height, t, _warpB!);
            EnsureScratch(ref _warpMono, pc);
            return BayerDebayer.Remosaic(wr, wg, wb, _width, _height, _bayerPattern, _warpMono!);
        }
        if (warp != null) {
            // No GPU kernel for the quadratic; the CPU path is the same
            // bilinear sampling.
            EnsureScratch(ref _warpMono, _width * _height);
            return ImageResampler.ApplyWarp(data, _width, _height, warp, _warpMono!);
        }
        if (_gpu.TryWarpAffine(data, _width, _height, t, out var warped)) return warped;
        // MEMOPT: the CPU-warped mono frame is only accumulated, never
        // retained, so it reuses one session scratch instead of a fresh
        // ~18 MB LOH array per frame. (The GPU path keeps its own output
        // buffer — changing IGpuCompute isn't worth it for that branch.)
        EnsureScratch(ref _warpMono, _width * _height);
        return ImageResampler.ApplyTransform(data, _width, _height, t, _warpMono!);
    }

    /// <summary>A predicted alignment may move the frame centre at most this
    /// far from the last aligned frame's: a frame's tracking drift plus a
    /// dither. Further than that is a new solution, not a prediction.</summary>
    private const double MaxPredictedJumpPx = 50.0;

    // An alignment must land this many of the frame's stars on reference
    // stars, and this share of those it puts inside the reference frame.
    internal const int MinAlignInliers = 6;
    internal const double MinAlignInlierFraction = 0.25;
    private const double AlignInlierTolPx = 3.0;

    /// <summary>
    /// How many of <paramref name="stars"/> the transform puts on a reference
    /// star (within <see cref="AlignInlierTolPx"/>), and how many it puts
    /// inside the reference frame at all.
    /// </summary>
    internal static (int Inliers, int Overlap) AlignmentSupport(List<DetectedStar> refStars,
            List<DetectedStar> stars, AffineTransform t, int width, int height) {
        int inliers = 0, overlap = 0;
        double tol2 = AlignInlierTolPx * AlignInlierTolPx;
        foreach (var s in stars) {
            var (x, y) = t.Apply(s.X, s.Y);
            if (x < 0 || y < 0 || x >= width || y >= height) continue;
            overlap++;
            foreach (var r in refStars) {
                double dx = r.X - x, dy = r.Y - y;
                if (dx * dx + dy * dy <= tol2) { inliers++; break; }
            }
        }
        return (inliers, overlap);
    }

    /// <summary>Whether that support is a real alignment and not a handful of
    /// chance coincidences.</summary>
    internal static bool IsSupported(int inliers, int overlap) =>
        inliers >= MinAlignInliers && inliers >= MinAlignInlierFraction * overlap;

    /// <summary>
    /// <paramref name="t"/> when it holds over the whole field, null otherwise.
    ///
    /// <para>The matcher accepts three agreeing stars, and three coincidences
    /// are easy to find. On Abell 370 (2026-11-08) a cloud-dimmed frame went
    /// in 60 px off, every frame after it was predicted from that error, and
    /// the next one that matched did so on a chance trio 130 px from the
    /// truth: seventeen frames whose stars landed on empty sky, where
    /// rejection cut their cores and left rings. A true alignment puts a good
    /// share of the field on reference stars; a coincidence puts a few.</para>
    /// </summary>
    private AffineTransform? Supported(AffineTransform t, List<DetectedStar> stars, string how) {
        if (_referenceStars == null) return t;
        var (inliers, overlap) = AlignmentSupport(_referenceStars, stars, t, _width, _height);
        if (IsSupported(inliers, overlap)) return t;
        _logger.LogInformation(
            "Live stack: {How} alignment dx={Tx:F0} dy={Ty:F0} put only {In} of {Ov} stars on reference stars; not used",
            how, t.Tx, t.Ty, inliers, overlap);
        return null;
    }

    /// <summary>How far two alignments put the frame centre apart, in px.</summary>
    private double CentreShift(AffineTransform a, AffineTransform b) {
        double cx = _width / 2.0, cy = _height / 2.0;
        var (ax, ay) = a.Apply(cx, cy);
        var (bx, by) = b.Apply(cx, cy);
        return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    }

    private static List<DetectedStar> TransformStars(List<DetectedStar> stars, AffineTransform t) {
        var result = new List<DetectedStar>(stars.Count);
        foreach (var s in stars) {
            var (x, y) = t.Apply(s.X, s.Y);
            result.Add(new DetectedStar {
                X = x, Y = y,
                HFR = s.HFR, Peak = s.Peak, Flux = s.Flux, PixelCount = s.PixelCount,
                Eccentricity = s.Eccentricity, OrientationRad = s.OrientationRad
            });
        }
        return result;
    }

    private static List<DetectedStar> Rotate180Stars(List<DetectedStar> stars, int w, int h) {
        var result = new List<DetectedStar>(stars.Count);
        foreach (var s in stars) {
            result.Add(new DetectedStar {
                X = (w - 1) - s.X,
                Y = (h - 1) - s.Y,
                HFR = s.HFR,
                Peak = s.Peak,
                Flux = s.Flux,
                PixelCount = s.PixelCount,
                Eccentricity = s.Eccentricity,
                OrientationRad = s.OrientationRad
            });
        }
        return result;
    }

    // ===== SNR-4 helpers =========================================
    //
    // TargetSnr + ExposureSecondsHint are caller-set knobs (the LIVE
    // tab pushes them via /api/livestack/target-snr + the capture
    // endpoint hands us the last exposure). Both nullable: when null
    // the ETA computation returns null and the UI shows "—".

    /// <summary>Target SNR for the ETA widget. Frontend sets via the
    /// LIVE tab's override input (which itself defaults to the
    /// active rig's TargetSnr profile field). Null = no target →
    /// no ETA computed.</summary>
    public double? TargetSnr { get; set; }

    /// <summary>Average exposure time of recent frames, seconds.
    /// Used by ETA to convert frames-remaining into time-remaining.
    /// Capture endpoints push the last exposure here so the ETA
    /// reflects the actual sub length being shot.</summary>
    public double AverageExposureSec { get; set; } = 1.0;

    private double ComputeFrameSnr(ushort[] data) {
        // BENCH-PERF: delegate to the shared ImageStatistics path, which
        // now computes median + MAD via parallel partition-local
        // histograms (no per-frame deviations[] allocation). This used to
        // be hand-inlined here with two serial full-frame histogram
        // passes; the shared helper is identical numerically and runs
        // multi-core, which matters because it fires on every frame.
        if (data == null || data.Length == 0) return 0;
        return ImageStatistics.ComputeBackgroundSnrFromData(data);
    }

    private double ComputeCumulativeSnrFromAccumulator() {
        // Reconstruct the current running-mean stack from _stackBuffer /
        // _countBuffer, then run the same background-SNR path used per
        // frame so the two numbers are comparable.
        //
        // BENCH-PERF: the reconstruction is parallelized and the heavy
        // SNR computation now runs OUTSIDE _lock. Previously the whole
        // ~40 ms (Pi 4) reconstruct+SNR ran while holding _lock, which
        // serialized it against the next frame's accumulate. Now the lock
        // is held only for the parallel reconstruction; the three SNR
        // passes happen on the local snapshot with the lock released.
        // MEMOPT: reconstruct into session scratch (frames are strictly
        // sequential through AddFrameAsync, so the scratch is never read
        // and rewritten concurrently). Cells with no coverage are zeroed
        // explicitly — the scratch carries the previous frame's values.
        ushort[] stacked;
        lock (_lock) {
            if (_countBuffer == null) return 0;
            var n = _countBuffer.Length;
            var cb = _countBuffer;
            // The mean's denominator: the summed weights when frames are
            // weighted, the frame count otherwise.
            var wbs = _weightBuffer;
            EnsureScratch(ref _scratchSnr, n);
            stacked = _scratchSnr!;
            if (_colorActive && _stackR != null && _stackG != null && _stackB != null) {
                // Colour: the mono accumulator doesn't exist; reconstruct the
                // Rec.601 luminance of the running mean. (Before MEMOPT this
                // path read the never-written mono buffer and reported the SNR
                // of an all-zero image, so colour sessions always showed
                // cumulative SNR 0 — reconstructing luminance fixes that.)
                var r = _stackR; var g = _stackG; var b = _stackB;
                Parallel.ForEach(Partitioner.Create(0, n), range => {
                    for (int i = range.Item1; i < range.Item2; i++) {
                        float c = wbs != null ? wbs[i] : cb[i];
                        stacked[i] = c > 0
                            ? (ushort)Math.Clamp(
                                (0.299 * r[i] + 0.587 * g[i] + 0.114 * b[i]) / c, 0, 65535)
                            : (ushort)0;
                    }
                });
            } else if (_stackBuffer != null) {
                var sb = _stackBuffer;
                Parallel.ForEach(Partitioner.Create(0, n), range => {
                    for (int i = range.Item1; i < range.Item2; i++) {
                        float d = wbs != null ? wbs[i] : cb[i];
                        stacked[i] = d > 0
                            ? (ushort)Math.Clamp(sb[i] / d, 0, 65535)
                            : (ushort)0;
                    }
                });
            } else {
                return 0;
            }
        }
        return ComputeFrameSnr(stacked);
    }

    private void RecordQualitySample(int frame, double medianHfr, int starCount) {
        if (frame <= 0 || !double.IsFinite(CumulativeSnr) || CumulativeSnr < 0) return;
        var sample = new LiveStackQualitySample(
            frame, ElapsedSeconds, CumulativeSnr, LastFrameSnr,
            double.IsFinite(medianHfr) ? medianHfr : 0, starCount, LastFrameMean);
        // Deduplicate identical frame numbers (defensive — a duplicated
        // integration shouldn't append two points for the same frame).
        if (_qualityHistory.Count > 0 && _qualityHistory[_qualityHistory.Count - 1].Frame == frame) {
            _qualityHistory[_qualityHistory.Count - 1] = sample;
            return;
        }
        _qualityHistory.Add(sample);
        if (_qualityHistory.Count > QualityHistoryCap) _qualityHistory.RemoveAt(0);
    }

    private void RecomputeEta() {
        if (!TargetSnr.HasValue || _qualityHistory.Count == 0) { LastEta = null; return; }
        // Project the timeline to the (frame, snr) pairs the √N fitter consumes.
        var series = new (int frame, double snr)[_qualityHistory.Count];
        for (int i = 0; i < _qualityHistory.Count; i++) {
            series[i] = (_qualityHistory[i].Frame, _qualityHistory[i].CumulativeSnr);
        }
        LastEta = SnrEtaCalculator.Estimate(series, TargetSnr.Value, AverageExposureSec);
    }

    public ushort[] GetStackedResult() {
        lock (_lock) {
            if (_stackBuffer == null) return [];

            var result = new ushort[_stackBuffer.Length];
            var wb = _weightBuffer;
            for (int i = 0; i < _stackBuffer.Length; i++) {
                if (_countBuffer![i] > 0) {
                    float d = wb != null ? wb[i] : _countBuffer[i];
                    if (d > 0) result[i] = (ushort)Math.Clamp(_stackBuffer[i] / d, 0, 65535);
                }
            }
            return result;
        }
    }

    /// <summary>The running-mean colour stack as a plane-sequential RGB
    /// buffer (R then G then B, each W*H). Empty when not in colour mode.
    /// Used by the colour live preview broadcast and the colour save path.</summary>
    public ushort[] GetStackedResultRgb() {
        lock (_lock) {
            if (_stackR == null || _stackG == null || _stackB == null) return [];
            int n = _stackR.Length;
            var result = new ushort[n * 3];
            var wb = _weightBuffer;
            for (int i = 0; i < n; i++) {
                float c = wb != null ? wb[i] : _countBuffer![i];
                if (_countBuffer![i] > 0 && c > 0) {
                    result[i]         = (ushort)Math.Clamp(_stackR[i] / c, 0, 65535);
                    result[n + i]     = (ushort)Math.Clamp(_stackG[i] / c, 0, 65535);
                    result[2 * n + i] = (ushort)Math.Clamp(_stackB[i] / c, 0, 65535);
                }
            }
            return result;
        }
    }

    /// <summary>Materialise the current accumulated stack as an image:
    /// a 3-channel plane-sequential RGB image when colour mode is active,
    /// otherwise the mono running-mean. Stamped with the last frame's
    /// metadata + bit depth so the written master keeps the camera /
    /// target / telescope headers. Returns null when nothing has been
    /// integrated yet. The caller persists it via ImageWriterService.</summary>
    public IImageData? GetCurrentStackImage() {
        lock (_lock) {
            if (_frameCount == 0 || _width == 0 || _height == 0) return null;
            var meta = _lastMetaData ?? new ImageMetaData();
            if (_colorActive && _stackR != null) {
                var rgb = GetStackedResultRgb();
                if (rgb.Length == 0) return null;
                var props = new ImageProperties {
                    Width = _width, Height = _height, BitDepth = _lastBitDepth,
                    Channels = 3, IsBayered = false, BayerPattern = BayerPatternEnum.None
                };
                return new BaseImageData(rgb, props, meta);
            } else {
                var mono = GetStackedResult();
                if (mono.Length == 0) return null;
                var props = new ImageProperties {
                    Width = _width, Height = _height, BitDepth = _lastBitDepth
                };
                return new BaseImageData(mono, props, meta);
            }
        }
    }

    public StackStatus GetStatus() {
        return new StackStatus {
            IsRunning = _isRunning,
            FrameCount = _frameCount,
            Width = _width,
            Height = _height,
            ReferenceStarCount = _referenceStars?.Count ?? 0,
            SaveFramesToDisk = SaveFramesToDisk,
            FramesSavedToDisk = _framesSavedToDisk,
            MeridianFlipsHandled = MeridianFlipsHandled,
            MaxDurationSeconds = MaxDurationSeconds,
            StartedAt = _startedAt,
            ElapsedSeconds = ElapsedSeconds,
            DurationCapReached = DurationCapReached,
            // SNR-4 surface for the WS broadcaster. EtaSeconds /
            // EtaFrames are null when SnrEtaCalculator returned null
            // (low confidence / no target set / target already met).
            LastFrameSnr = LastFrameSnr,
            CumulativeSnr = CumulativeSnr,
            TargetSnr = TargetSnr,
            EtaFrames = LastEta?.RemainingFrames,
            EtaSeconds = LastEta?.RemainingSeconds,
            EtaConfidence = LastEta?.Confidence,
            IsStacking = _isStacking,
            RejectedFrames = RejectedFrames,
            LastRejectReason = LastRejectReason,
            LastRejectAt = LastRejectAt
        };
    }

    public class StackStatus {
        public bool IsRunning { get; set; }
        public int FrameCount { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int ReferenceStarCount { get; set; }
        /// <summary>Mirrors <see cref="LiveStackingService.SaveFramesToDisk"/>
        /// so the UI checkbox reflects the live state across
        /// browser tabs (it is also persisted to the user profile
        /// in <see cref="LiveStackEndpoints"/>).</summary>
        public bool SaveFramesToDisk { get; set; }
        /// <summary>How many raw frames landed in lights/ during the
        /// current session. Shown next to the toggle as live
        /// confirmation that the writes are actually working.</summary>
        public int FramesSavedToDisk { get; set; }
        /// <summary>How many meridian-flip orientation changes the stacker
        /// re-oriented and stacked through this session. Surfaced in the
        /// LIVE tab as a "flips handled" note.</summary>
        public int MeridianFlipsHandled { get; set; }
        /// <summary>Per-stack auto-pause cap, seconds. 0 = unlimited
        /// (default). Persisted per-rig.</summary>
        public int MaxDurationSeconds { get; set; }
        /// <summary>UTC timestamp of the first frame in the current
        /// stack, or null when no frames have been integrated yet.</summary>
        public DateTime? StartedAt { get; set; }
        /// <summary>Seconds elapsed since StartedAt. 0 when null.
        /// Snapshot at the moment GetStatus was called; the UI
        /// re-renders it on every status broadcast (~1 Hz).</summary>
        public double ElapsedSeconds { get; set; }
        /// <summary>True when MaxDurationSeconds > 0 and elapsed
        /// crossed it. UI surfaces a "Stack complete" badge and
        /// stops the spinning indicator.</summary>
        public bool DurationCapReached { get; set; }
        // SNR-4: SNR + ETA payload. nullable on ETA fields because
        // SnrEtaCalculator returns null when the fit confidence is
        // below threshold or the target isn't configured.
        public double LastFrameSnr { get; set; }
        public double CumulativeSnr { get; set; }
        public double? TargetSnr { get; set; }
        public int? EtaFrames { get; set; }
        public double? EtaSeconds { get; set; }
        public double? EtaConfidence { get; set; }
        /// <summary>True while a frame is being detected/aligned/integrated right
        /// now — the UI shows a "Stacking…" indicator.</summary>
        public bool IsStacking { get; set; }
        /// <summary>How many frames were dropped (not integrated) this session.</summary>
        public int RejectedFrames { get; set; }
        /// <summary>Reason the last frame was dropped (null until one is).</summary>
        public string? LastRejectReason { get; set; }
        /// <summary>UTC timestamp of the last dropped frame (null until one is).</summary>
        public DateTime? LastRejectAt { get; set; }
    }
}
/// <summary>One live-stack working-resolution choice, costed for the camera
/// that is actually attached. <c>Fits</c> is false when the session's per-pixel
/// working set would exceed the memory budget — the UI greys those out with the
/// numbers instead of letting the operator pick something that takes the host
/// down mid-session.</summary>
/// <param name="Bin">1 = full, 2 = half, 4 = quarter.</param>
/// <param name="EstimatedMB">Approximate working set for a session at this bin.</param>
/// <param name="Fits">Whether it stays inside the budget.</param>
/// <param name="Width">Resulting stack width in pixels.</param>
/// <param name="Height">Resulting stack height in pixels.</param>
public record StackBinningOption(int Bin, int EstimatedMB, bool Fits, int Width, int Height);

/// <summary>A stacked frame's position against the reference: the
/// translation (px) the aligner applied, and whether it was the 180-degree
/// orientation. Frame 1 is the reference itself (0, 0).</summary>
public sealed record LiveFrameAlignment(int FrameCount, double Tx, double Ty, bool Flipped, DateTime AtUtc);
