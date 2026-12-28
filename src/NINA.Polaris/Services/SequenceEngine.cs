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

using System.Text.Json;
using System.Text.Json.Serialization;

namespace NINA.Polaris.Services;

/// <summary>
/// The "simple" sequencer engine, flat list of <see cref="SequenceItem"/>s
/// (target, filter, exposure, count) executed in order. This is what
/// the AUTORUN tab drives. The tree-based <c>AdvancedSequencer</c>
/// lives under <c>Services/Sequencer/</c> and serves the ADV tab.
///
/// The engine coordinates the full capture loop: filter swap → camera
/// expose → save to disk → live-stack push → PHD2 dither (when
/// triggered) → meridian-flip check (delegating to
/// <see cref="MeridianFlipService"/>). State is exposed through
/// public properties + polled by <c>StatusStreamHandler</c> at 1 Hz
/// so the UI can render progress without subscribing per-frame.
///
/// Pause/Resume uses a <see cref="SemaphoreSlim"/> gate; Abort cancels
/// the run-task's <see cref="CancellationTokenSource"/>. State
/// transitions are protected only by the single-task nature of the
/// run, at most one capture is in flight at any time.
/// </summary>
public class SequenceEngine {
    private readonly EquipmentManager _equip;
    private readonly ImageRelayService _relay;
    private readonly LiveStackingService _liveStack;
    private readonly PHD2Client _phd2;
    // Dithering/guider control goes through the active guider (native or PHD2),
    // not the concrete PHD2 client, so dither-every-N-frames works on both.
    private readonly ActiveGuiderProvider _guiders;
    // Optional: an unattended run reports how guiding went when it finishes.
    // Nullable so a test can build the engine without the whole graph.
    private readonly GuideRunawayGuard? _guideGuard;
    private readonly NotificationService? _notify;
    private readonly MeridianFlipService _meridianFlip;
    private readonly ImageWriterService _imageWriter;
    private readonly ProfileService _profile;
    private readonly ILogger<SequenceEngine> _logger;
    private readonly StoragePushService? _storagePush;
    private readonly AutoFocusService? _autoFocus;
    private readonly PowerService? _power;
    private readonly NINA.Polaris.Services.Logging.SessionRunLogService? _runLogs;
    private NINA.Polaris.Services.Logging.SessionRunLogService.Session? _runLog;

    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _pauseGate = new(1, 1);
    private Task? _runTask;

    /// <summary>Counter of frames captured since last dither (across all items).</summary>
    private int _framesSinceDither;

    /// <summary>AUTORUN-BLOB-STUCK (#635): how long a capture path waits for a
    /// disconnected camera to come back (driver restart + reconnect by the
    /// watchdog is tens of seconds) before it gives up on the frame and moves on,
    /// rather than freezing the whole run on one wedged frame. Generous, but
    /// finite.</summary>
    private static readonly TimeSpan CameraRecoveryBudget = TimeSpan.FromSeconds(180);

    /// <summary>Tracks the loaded filter + applied focuser offset so filter
    /// changes move the wheel and apply the offset as a delta (see FilterSwitcher).</summary>
    private readonly FilterState _filterState = new();

    public List<SequenceItem> Items { get; private set; } = [];
    public SequenceState State { get; private set; } = SequenceState.Idle;
    public int CurrentItemIndex { get; private set; } = -1;
    public int CurrentFrameInItem { get; private set; }
    public int TotalFramesCompleted { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>What the run is waiting on while it is not exposing, for the
    /// status feed. Set around a deliberate hold and cleared after it.</summary>
    public string? WaitingFor { get; private set; }
    public DateTime? StartedAt { get; private set; }

    // Frames captured, and their exposure time, since StartedAt: what the ETA
    // measures the per-frame overhead from. TotalFramesCompleted also counts a
    // resumed run's earlier frames, which this run's clock never saw.
    private int _runFrames;
    private double _runExposureSeconds;

    /// <summary>Dither configuration. Now the GLOBAL per-rig config (the single
    /// source of truth shared with LIVE, ADV and the multi-camera barrier), not a
    /// per-schedule field — reads/writes the active rig's DitherProfile. The old
    /// per-rig AutorunDither is only consulted once, for migration, via
    /// EffectiveDither.</summary>
    public DitherSettings Dither {
        get => _profile.ActiveEquipmentProfile.EffectiveDither;
        set => _profile.UpdateEquipmentProfile(_profile.ActiveEquipmentProfile.Id,
            r => r.DitherProfile = value);
    }

    /// <summary>How many dithers were issued in the current run (diagnostic).</summary>
    public int DithersIssued { get; private set; }

    /// <summary>End-of-run housekeeping (park, warm, etc). Default: nothing.</summary>
    public SequenceEndActions EndActions { get; set; } = new();

    private readonly NINA.Polaris.Services.External.GraXpertService _graXpert;
    private readonly FlatWizardService _flatWizard;
    private readonly CaptureProgressService _captureProgress;
    private readonly AuxCaptureService _aux;
    private readonly CameraReadyGate _cameraReady;
    private readonly DitherBarrier _barrier;

    public SequenceEngine(EquipmentManager equip, ImageRelayService relay,
        LiveStackingService liveStack, PHD2Client phd2, ActiveGuiderProvider guiders,
        MeridianFlipService meridianFlip,
        ImageWriterService imageWriter,
        NINA.Polaris.Services.External.GraXpertService graXpert,
        FlatWizardService flatWizard,
        ProfileService profile,
        CaptureProgressService captureProgress,
        AuxCaptureService aux,
        CameraReadyGate cameraReady,
        DitherBarrier barrier,
        ILogger<SequenceEngine> logger,
        StoragePushService? storagePush = null,
        GuideRunawayGuard? guideGuard = null,
        NotificationService? notify = null,
        AutoFocusService? autoFocus = null,
        PowerService? power = null,
        NINA.Polaris.Services.Logging.SessionRunLogService? runLogs = null) {
        _runLogs = runLogs;
        _autoFocus = autoFocus;
        _power = power;
        _guideGuard = guideGuard;
        _notify = notify;
        _equip = equip;
        _relay = relay;
        _liveStack = liveStack;
        _phd2 = phd2;
        _guiders = guiders;
        _meridianFlip = meridianFlip;
        _imageWriter = imageWriter;
        _graXpert = graXpert;
        _flatWizard = flatWizard;
        _profile = profile;
        _captureProgress = captureProgress;
        _aux = aux;
        _cameraReady = cameraReady;
        _barrier = barrier;
        _logger = logger;
        _storagePush = storagePush;

        // Restore the ACTIVE rig's schedule so it survives a host restart, and
        // reload whenever the active rig changes so each rig keeps its own
        // schedule. Progress is not restored: a restart (or a rig switch) always
        // starts from the top.
        LoadScheduleForActiveRig();
        _profile.EquipmentProfileActivated += OnRigActivated;
    }

    private void OnRigActivated(EquipmentProfile rig) {
        // Never swap the schedule out from under a running sequence.
        if (State == SequenceState.Running) return;
        LoadScheduleForActiveRig();
        _logger.LogInformation("Autorun schedule switched to rig '{Rig}': {Count} item(s)",
            rig.Name, Items.Count);
    }

    /// <summary>Load the active rig's persisted schedule into the engine, one-time
    /// migrating the old global (UserProfile) schedule into the active rig if this
    /// rig has none yet. Resets run progress.</summary>
    private void LoadScheduleForActiveRig() {
        try {
            var rig = _profile.ActiveEquipmentProfile;
            var global = _profile.Active;
            // Migration from the previous global schedule (AUTORUN-PERSIST) into
            // the active rig, once: only when this rig has nothing saved yet.
            if (rig.AutorunSequence == null && global.AutorunSequence is { Count: > 0 }) {
                Items = global.AutorunSequence;
                // Carry the legacy global dither into the new global DitherProfile
                // (the setter persists it on the rig).
                if (global.AutorunDither != null) Dither = global.AutorunDither;
                EndActions = global.AutorunEndActions ?? new();
                _profile.UpdateSettings(p => {
                    p.AutorunSequence = new();
                    p.AutorunDither = null;
                    p.AutorunEndActions = null;
                });
                SaveSchedule();   // writes into the active rig
                _logger.LogInformation("Migrated global autorun schedule into rig '{Rig}'", rig.Name);
            } else {
                Items = rig.AutorunSequence ?? [];
                // Dither is no longer per-schedule: it comes from the global
                // DitherProfile (EffectiveDither migrates the old AutorunDither).
                EndActions = rig.AutorunEndActions ?? new();
            }
            CurrentItemIndex = -1;
            CurrentFrameInItem = 0;
            TotalFramesCompleted = 0;
            LastError = null;
            State = SequenceState.Idle;
            if (Items.Count > 0)
                _logger.LogInformation("Restored autorun schedule for rig '{Rig}': {Count} item(s)",
                    rig.Name, Items.Count);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Could not load the per-rig autorun schedule");
        }
    }

    /// <summary>Turn the end events off (see <see cref="SequenceEndActions.WithoutEndEvents"/>)
    /// and save. Run when they fire, and on Reset and Clear.</summary>
    public void ClearEndEvents() {
        if (EndActions == null || !EndActions.HasEndEvents) return;
        EndActions = EndActions.WithoutEndEvents();
        SaveSchedule();
    }

    /// <summary>Persist the current schedule (items + dither + end-actions) to the
    /// ACTIVE rig so it survives a host restart and stays tied to that rig.
    /// Best-effort; a failure to save must never break editing the sequence.</summary>
    public void SaveSchedule() {
        try {
            var rigId = _profile.ActiveEquipmentProfile.Id;
            _profile.UpdateEquipmentProfile(rigId, r => {
                r.AutorunSequence = Items;
                // Dither is persisted separately as the global DitherProfile
                // (via the Dither setter / PUT /api/dither), not with the schedule.
                r.AutorunEndActions = EndActions;
            });
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Could not persist autorun schedule");
        }
    }

    /// <summary>
    /// Where the meridian flip has to look for this item: its own coordinates,
    /// or else wherever the mount points. An item with no coordinates is shot
    /// at the mount's position, typically after a manual slew; skipping the
    /// flip for it let such a run track on past the meridian with no flip at
    /// all (issue #30, reported again after the look-ahead fix).
    /// </summary>
    private (double? Ra, double? Dec) FlipTarget(SequenceItem item) {
        if (item.Ra.HasValue && item.Dec.HasValue) return (item.Ra, item.Dec);
        var scope = _equip.Telescope;
        if (scope == null || !scope.IsConnected) return (null, null);
        double ra = scope.RightAscension, dec = scope.Declination;
        if (double.IsNaN(ra) || double.IsNaN(dec)) return (null, null);
        return (ra, dec);
    }

    public void LoadSequence(List<SequenceItem> items) {
        if (State == SequenceState.Running)
            throw new InvalidOperationException("Cannot load sequence while running");

        Items = items;
        CurrentItemIndex = -1;
        CurrentFrameInItem = 0;
        TotalFramesCompleted = 0;
        LastError = null;
        State = SequenceState.Idle;
        _logger.LogInformation("Sequence loaded: {Count} items, {Frames} total frames",
            items.Count, items.Sum(i => i.Count));
        SaveSchedule();
    }

    /// <summary>Reset run progress to the start WITHOUT touching the loaded
    /// items. Used by the "restart" choice when a partially-completed run is
    /// started again; "continue" simply calls Start() which resumes from the
    /// retained CurrentItemIndex/CurrentFrameInItem.</summary>
    public void ResetProgress() {
        if (State == SequenceState.Running) return;
        CurrentItemIndex = -1;
        CurrentFrameInItem = 0;
        TotalFramesCompleted = 0;
        LastError = null;
    }

    /// <summary>True when a previous run left partial progress that can be
    /// resumed: at least one frame done but not all enabled frames, and not
    /// currently running.</summary>
    public bool HasResumableProgress {
        get {
            if (State == SequenceState.Running) return false;
            var total = Items.Where(i => i.Enabled).Sum(i => i.Count);
            return TotalFramesCompleted > 0 && TotalFramesCompleted < total;
        }
    }

    public void Start() {
        if (State == SequenceState.Running) return;

        if (Items.Count == 0) {
            LastError = "No items in sequence";
            return;
        }

        _cts = new CancellationTokenSource();
        State = SequenceState.Running;
        StartedAt = DateTime.UtcNow;
        _runFrames = 0;
        _runExposureSeconds = 0;
        LastError = null;
        _framesSinceDither = 0;
        DithersIssued = 0;
        // Reset the guiding accounting so the end-of-run report covers this
        // run rather than everything since the host booted.
        _guideGuard?.BeginSession();
        // Reset filter tracking so the first filtered item moves the wheel +
        // applies its offset from a clean baseline.
        _filterState.CurrentFilter = null;
        _filterState.AppliedOffset = 0;
        _imageWriter.ResetSessionCounter();
        _runLog = _runLogs?.Begin("autorun", RunLogName(), DescribeItems());

        if (_pauseGate.CurrentCount == 0)
            _pauseGate.Release();

        _runTask = Task.Run(() => RunAsync(_cts.Token));
        _logger.LogInformation("Sequence started (dither: {Enabled}, every {N} frames, {Px}px)",
            Dither.Enabled, Dither.EveryNFrames, Dither.Pixels);
        _logger.LogInformation("Meridian flip for this run: {State}",
            _meridianFlip.Settings.Enabled
                ? $"on, {_meridianFlip.Settings.MinutesAfterMeridian:F0} min after the meridian"
                : "off");
    }

    public void Pause() {
        if (State != SequenceState.Running) return;

        if (_pauseGate.CurrentCount > 0)
            _pauseGate.Wait(0);

        State = SequenceState.Paused;
        _logger.LogInformation("Sequence paused at item {Index}, frame {Frame}",
            CurrentItemIndex, CurrentFrameInItem);
    }

    public void Resume() {
        if (State != SequenceState.Paused) return;

        State = SequenceState.Running;
        if (_pauseGate.CurrentCount == 0)
            _pauseGate.Release();

        _logger.LogInformation("Sequence resumed");
    }

    public void Stop() {
        if (State == SequenceState.Idle) return;

        _cts?.Cancel();

        if (State == SequenceState.Paused && _pauseGate.CurrentCount == 0)
            _pauseGate.Release();

        State = SequenceState.Idle;
        _logger.LogInformation("Sequence stopped");
    }

    /// <summary>Time left: each remaining frame's own exposure plus the
    /// overhead per frame measured so far in this run (download, save, dither,
    /// settle). An average over every frame taken put a 60 s card's pace on
    /// the 180 s card after it and showed half the real time.</summary>
    internal static double EstimateRemainingSeconds(IReadOnlyList<SequenceItem> items,
            int currentItem, int frameInItem, double elapsedSeconds,
            double exposureDoneSeconds, int framesDone) {
        double overhead = framesDone > 0
            ? Math.Max(0, (elapsedSeconds - exposureDoneSeconds) / framesDone)
            : 0;
        double total = 0;
        for (int i = Math.Max(0, currentItem); i < items.Count; i++) {
            var item = items[i];
            if (!item.Enabled) continue;
            int left = i == currentItem ? Math.Max(0, item.Count - frameInItem) : item.Count;
            total += left * (Math.Max(0, item.Exposure) + overhead);
        }
        return total;
    }

    /// <summary>Dismiss the last per-frame error banner. The run keeps going
    /// regardless; this only clears the surfaced message.</summary>
    public void ClearLastError() => LastError = null;

    public SequenceStatus GetStatus() {
        // Disabled items are skipped at run time, so they don't count
        // toward the total / progress / ETA either.
        var totalFrames = Items.Where(i => i.Enabled).Sum(i => i.Count);
        var elapsed = StartedAt.HasValue ? DateTime.UtcNow - StartedAt.Value : TimeSpan.Zero;

        double estimatedRemainingSeconds = State is SequenceState.Running or SequenceState.Paused
            ? EstimateRemainingSeconds(Items, CurrentItemIndex, CurrentFrameInItem,
                elapsed.TotalSeconds, _runExposureSeconds, _runFrames)
            : 0;

        return new SequenceStatus {
            State = State.ToString().ToLowerInvariant(),
            Items = Items.Select((item, i) => new SequenceItemStatus {
                Name = item.Name,
                ImageType = item.ImageType,
                Exposure = item.Exposure,
                Count = item.Count,
                Completed = i < CurrentItemIndex ? item.Count :
                            i == CurrentItemIndex ? CurrentFrameInItem : 0,
                IsActive = i == CurrentItemIndex && State == SequenceState.Running
            }).ToList(),
            CurrentItemIndex = CurrentItemIndex,
            CurrentFrameInItem = CurrentFrameInItem,
            TotalFrames = totalFrames,
            TotalFramesCompleted = TotalFramesCompleted,
            ElapsedSeconds = elapsed.TotalSeconds,
            EstimatedRemainingSeconds = estimatedRemainingSeconds,
            LastError = LastError,
            WaitingFor = WaitingFor,
            DithersIssued = DithersIssued,
            FramesSinceDither = _framesSinceDither,
            Dither = Dither,
            EndActions = EndActions
        };
    }

    /// <summary>The run log's name: the targets of the enabled items.</summary>
    private string RunLogName() {
        var names = Items.Where(i => i.Enabled && !string.IsNullOrWhiteSpace(i.Name))
            .Select(i => i.Name.Trim()).Distinct().ToList();
        return names.Count == 0 ? "" : string.Join("_", names.Take(3)) + (names.Count > 3 ? "_etc" : "");
    }

    private IEnumerable<string> DescribeItems() {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var flip = _meridianFlip.Settings.Enabled
            ? $"on, {_meridianFlip.Settings.MinutesAfterMeridian:F0} min after" : "off";
        yield return string.Create(inv,
            $"Dither: {(Dither.Enabled ? $"every {Dither.EveryNFrames} frames, {Dither.Pixels} px" : "off")}, meridian flip: {flip}, "
            + $"power off at the end: {(EndActions.ShutdownHost ? "yes" : "no")}");
        yield return "Items:";
        foreach (var i in Items) {
            yield return string.Create(inv,
                $"  {(i.Enabled ? "-" : "x")} {(string.IsNullOrWhiteSpace(i.Name) ? "(no target)" : i.Name)}: {i.Count} x {i.Exposure:0.##} s {i.ImageType}"
                + $"{(string.IsNullOrWhiteSpace(i.Filter) ? "" : " " + i.Filter)}, gain {i.Gain}{(i.Enabled ? "" : " [disabled]")}");
        }
    }

    private async Task RunAsync(CancellationToken ct) {
        string runOutcome = "stopped";
        string? runError = null;
        // Run the auxiliary camera capture loop alongside the sequence.
        try { _aux.NotifySessionActive(true); } catch { }
        // Main imaging camera joins the synchronized-dither barrier (primary, so
        // it wins the cadence tie; blocking, so the mount waits for it).
        try { _barrier.Register("main", blocking: true, isPrimary: true); } catch { }
        try {
            // The ROI is a VIDEO-only concept in the UI, but it lives in the
            // driver (CCD_FRAME on INDI, the SDK ROI natively) and outlives the
            // tab, the browser session and a Polaris restart. Only /connect
            // asserted the full sensor, and that assertion is skipped outright
            // when the driver has not published its geometry yet, so a stale ROI
            // could crop every frame of a run. Assert it again here, where a
            // whole night of subs is about to be committed to disk.
            if (_equip.Camera is { IsConnected: true } roiCam && roiCam.Capabilities.SupportsRoi) {
                try {
                    await roiCam.SetSubframeAsync(0, 0, 0, 0, ct);
                } catch (OperationCanceledException) { throw; }
                  catch (Exception ex) {
                    _logger.LogWarning(ex, "Full-frame reset before the sequence failed; " +
                        "frames may be cropped by a ROI left in the driver");
                }
            }

            // Resume point captured ONCE up front. CurrentItemIndex is rewritten
            // on every iteration below, so the per-item start-frame check must
            // compare against this snapshot — otherwise every item looked like
            // "the resumed item" and inherited the previous item's finished
            // frame counter, skipping all its frames (the 2nd-card-skipped bug).
            int resumeItem = Math.Max(0, CurrentItemIndex);
            int resumeFrame = Math.Max(0, CurrentFrameInItem);
            for (int i = resumeItem; i < Items.Count; i++) {
                ct.ThrowIfCancellationRequested();
                CurrentItemIndex = i;
                var item = Items[i];

                // Disabled items are kept in the schedule for editing but
                // skipped here (and excluded from the frame totals below).
                if (!item.Enabled) {
                    _logger.LogInformation("Sequence item {Index}/{Total}: {Name} is disabled, skipping",
                        i + 1, Items.Count, item.Name);
                    continue;
                }

                // BIAS frames are zero-second exposures by definition. If the
                // UI somehow sent a non-zero exposure, clamp it, saves the
                // user from wasting time on an obvious mistake.
                var imageType = (item.ImageType ?? "LIGHT").Trim().ToUpperInvariant();
                if (imageType == "BIAS") item.Exposure = 0;
                bool isCalibration = imageType is "DARK" or "BIAS" or "FLAT" or "DARKFLAT";

                _logger.LogInformation("Sequence item {Index}/{Total}: {Name} ({Type} {Exposure}s x {Count})",
                    i + 1, Items.Count, item.Name, imageType, item.Exposure, item.Count);

                // Slew only for LIGHT frames with explicit coords. Calibration
                // frames either don't care where the scope is pointed (darks,
                // bias) or rely on an external flat panel (flat).
                if (!isCalibration
                    && item.Ra.HasValue && item.Dec.HasValue
                    && _equip.Telescope != null) {
                    _logger.LogInformation("Slewing to {Name} (RA={Ra:F4}, Dec={Dec:F4})",
                        item.Name, item.Ra, item.Dec);

                    try {
                        await _equip.Telescope.SlewAsync(item.Ra.Value, item.Dec.Value, ct);
                        await WaitForSlewComplete(ct);
                    } catch (OperationCanceledException) { throw; }
                    catch (Exception ex) {
                        _logger.LogWarning(ex, "Slew failed for {Name}, continuing with capture", item.Name);
                    }
                }

                // Set binning if specified
                if (item.Binning > 0 && _equip.Camera != null) {
                    try {
                        await _equip.Camera.SetBinningAsync(item.Binning, item.Binning, ct);
                    } catch (Exception ex) {
                        _logger.LogWarning(ex, "Set binning failed");
                    }
                }

                // Switch the filter wheel + apply its focuser offset (as a delta
                // from the previous filter) before this item's frames. BIAS/DARK
                // items usually carry no filter, so this no-ops for them. Best
                // effort: a filter/focuser glitch never aborts the run.
                if (!string.IsNullOrWhiteSpace(item.Filter)) {
                    await FilterSwitcher.ApplyAsync(
                        _equip.FilterWheel, _equip.Focuser,
                        _profile.ActiveEquipmentProfile?.FilterOffsets,
                        item.Filter, _filterState, _logger, ct);
                }

                // Auto-focus before the item's lights, once it is on target with
                // its filter in. Skipped when the run resumes partway into this
                // item: the focus it was taken with is still the one in place.
                bool resumingThisItem = i == resumeItem && resumeFrame > 0;
                if (imageType == "LIGHT" && EndActions.AutoFocusEachItem && !resumingThisItem) {
                    await RunItemAutoFocusAsync(item, ct);
                }

                // FLAT + AutoExposure: ask the wizard to resolve the
                // exposure for this (filter, binning) before we enter
                // the capture loop. Try the trained cache first (fast
                // path; convergence skipped entirely). On miss, run the
                // search and write the result back; subsequent sessions
                // hit the fast path. On failure we SKIP the flat item
                // rather than fall back to the user's exposure: that value
                // is a light-frame length (e.g. 60 s), so shooting flats at
                // it just produces saturated frames that corrupt the master
                // flat. Skipping with a clear error is the safer outcome.
                if (imageType == "FLAT" && item.AutoExposure && _equip.Camera != null) {
                    var filterKey = item.Filter ?? "";
                    var binKey = Math.Max(1, item.Binning);
                    // ALWAYS run the search, never trust the trained cache
                    // blindly: it seeds from the cache, so a still-valid value
                    // converges on the FIRST probe frame (a cheap validation),
                    // while a stale one (panel brightness changed, different
                    // gain, another session) is corrected instead of poisoning
                    // the whole flat set. The probes run with THIS item's gain
                    // + the rig offset — the exact conditions the capture loop
                    // uses below; probing at whatever gain the previous item
                    // left on the camera was how "auto" produced flats at a
                    // completely wrong ADU.
                    var flatOffset = _profile.ActiveEquipmentProfile?.DefaultOffset ?? 0;
                    _logger.LogInformation(
                        "Auto-flat: resolving exposure for filter '{F}' bin{B} gain{G}...",
                        filterKey, binKey, item.Gain);
                    double? found;
                    try {
                        found = await _flatWizard.AutoFindExposureAsync(
                            filterKey, binKey,
                            gain: item.Gain > 0 ? item.Gain : null,
                            offset: flatOffset > 0 ? flatOffset : null,
                            ct: ct);
                    } catch (OperationCanceledException) { throw; }
                    catch (Exception ex) {
                        _logger.LogError(ex,
                            "Auto-flat search threw for '{F}' bin{B}; skipping this flat set",
                            filterKey, binKey);
                        LastError = $"Auto-flat failed for '{filterKey}': {ex.Message}";
                        continue;
                    }
                    if (found.HasValue) {
                        item.Exposure = found.Value;
                    } else {
                        _logger.LogWarning(
                            "Auto-flat did not converge for '{F}' bin{B} (panel too bright/dim for the search range); skipping this flat set",
                            filterKey, binKey);
                        LastError = $"Auto-flat for '{filterKey}' could not reach the target ADU; flat set skipped";
                        continue;
                    }
                }

                // Capture frames. Start-frame MUST come from the resume
                // snapshot taken before the loop: CurrentItemIndex is
                // rewritten to `i` at the top of every iteration, so
                // comparing against it is always true and every item after
                // the first inherited the previous item's finished frame
                // counter — its for-loop started past Count and the whole
                // item was skipped (field report: the run "ended" right
                // after the first card).
                int startFrame = (i == resumeItem) ? resumeFrame : 0;
                for (int f = startFrame; f < item.Count; f++) {
                    ct.ThrowIfCancellationRequested();

                    // Check pause gate
                    await _pauseGate.WaitAsync(ct);
                    _pauseGate.Release();

                    // Meridian flip, meaningful only for LIGHT frames pointed
                    // at a real target. Two questions, in this order: would THIS
                    // exposure run past the flip point, and is a flip due now.
                    //
                    // The first one used to be missing, so a sub that started
                    // before the point and ended after it tracked straight
                    // through (issue #30). Holding for the remainder costs at
                    // most one exposure, once per flip.
                    var (flipRa, flipDec) = !isCalibration && _meridianFlip.Settings.Enabled
                        ? FlipTarget(item) : (null, null);
                    if (flipRa.HasValue && flipDec.HasValue) {
                        var hold = _meridianFlip.WaitBeforeExposure(flipRa.Value, flipDec.Value, item.Exposure);
                        if (hold > TimeSpan.Zero) {
                            _logger.LogInformation(
                                "Holding {Sec:F0}s before frame {Frame} of '{Name}': a {Exp:F0}s "
                                + "exposure started now would run past the meridian flip point",
                                hold.TotalSeconds, f + 1, item.Name, item.Exposure);
                            WaitingFor = "Waiting for the meridian flip point";
                            try { await Task.Delay(hold, ct); } finally { WaitingFor = null; }
                        }
                        if (_meridianFlip.ShouldFlipNow(flipRa.Value, flipDec.Value)) {
                            _logger.LogInformation("Meridian flip due for target {Name}, executing", item.Name);
                            await _meridianFlip.ExecuteFlipAsync(flipRa.Value, flipDec.Value, ct);
                        }
                    }

                    CurrentFrameInItem = f;

                    // WAIT for the camera to be ready, don't fail through it. This
                    // was a bare `if (_equip.Camera == null) abort`, which let a
                    // present-but-DISCONNECTED camera (mid driver-restart) sail
                    // straight into CaptureAsync. The capture failed in ~2 s, the
                    // catch skipped the frame, and the `for (f...)` loop advanced —
                    // so a 30 s driver recovery burned ~15 frames of a 60 s item,
                    // the item "completed" with nothing on disk, and the night
                    // fast-forwarded while reporting success. Waiting holds f in
                    // place until the watchdog hands the camera back. `cam` is
                    // re-resolved here every frame, so a reconnect that swaps the
                    // instance can't leave us on a dead one. ct cancels on user stop.
                    var cam = await _cameraReady.WaitAsync("AUTORUN", ct,
                        onWaiting: _ => LastError = "Waiting for the camera to reconnect…",
                        timeout: CameraRecoveryBudget);
                    // AUTORUN-BLOB-STUCK (#635): null means either a user stop OR the
                    // camera did not come back within the recovery budget. On a stop,
                    // throw OCE so the one cancellation handler runs. Otherwise the
                    // driver is wedged past a normal restart+reconnect — SKIP this
                    // frame and keep the run alive (the field report was the whole
                    // night frozen on one BLOB-timed-out frame), so a later recovery
                    // resumes it instead of the run hanging forever.
                    if (cam == null) {
                        ct.ThrowIfCancellationRequested();
                        LastError = $"Frame {f + 1} of {item.Name} skipped: camera did not recover";
                        _logger.LogWarning("AUTORUN: camera not back within {Sec:F0}s budget; skipping frame {Frame}",
                            CameraRecoveryBudget.TotalSeconds, f + 1);
                        continue;
                    }
                    if (LastError != null && LastError.StartsWith("Waiting for the camera")) LastError = null;

                    _logger.LogDebug("Capturing frame {Frame}/{Total} for {Name}",
                        f + 1, item.Count, item.Name);

                    // Push the item's gain + binning to the camera on every
                    // frame. Without this the driver kept whatever gain it had
                    // (often a low/8-bit default), so 60 s lights came back
                    // near-black even though item.Gain was only being stamped
                    // into the FITS header at save time.
                    // Offset is a per-rig setting, not per-item: a sensible
                    // bias pedestal keeps the background off the left wall of
                    // the histogram. Sent on every frame alongside gain so the
                    // camera isn't left on a stale or zero offset. One value for
                    // the rig, so a run uses the same pedestal as the framing
                    // snap that set it up.
                    var autorunOffset = RigCaptureDefaults.Offset(_profile);
                    // AUTORUN-TARGET-NAME: a LIGHT frame never takes a per-item
                    // name. The target does not change across a run, so every
                    // light is named after the most relevant object in the FOV —
                    // resolved once by ImageWriterService.ResolveTargetName from
                    // the mount/solve pointing, exactly as LIVE names its output.
                    // A blank name here is what lets that resolver run. item.Name
                    // stays meaningful ONLY as a calibration SET label.
                    string? effectiveTargetName = isCalibration && !string.IsNullOrWhiteSpace(item.Name)
                        ? item.Name.Trim()
                        : null;
                    var capOpts = new NINA.Image.Interfaces.CaptureOptions(
                        Gain: item.Gain > 0 ? item.Gain : (int?)null,
                        Offset: autorunOffset,
                        // DSLR only: the camera publishes an ISO list instead of
                        // a gain property, and the card offers the list.
                        Iso: item.Iso is > 0 ? item.Iso : null,
                        BinX: item.Binning > 0 ? item.Binning : (int?)null,
                        BinY: item.Binning > 0 ? item.Binning : (int?)null,
                        ImageType: imageType,
                        Filter: string.IsNullOrEmpty(item.Filter) ? null : item.Filter,
                        TargetName: effectiveTargetName);

                    // Park here if a synchronized dither round is in flight, so
                    // the mount never moves mid-sub on this (or the aux) camera.
                    await _barrier.BeforeSubAsync("main", ct);

                    bool frameOk = false;
                    try {
                        NINA.Image.Interfaces.IImageData imageData;
                        using (_captureProgress.Begin("autorun", item.Exposure))
                            imageData = await CameraCaptureGate.RunAsync(
                            () => cam.CaptureAsync(item.Exposure, capOpts, ct), ct);

                        await ProcessCapturedFrameAsync(imageData, item, imageType,
                            isCalibration, effectiveTargetName, ct);

                        CurrentFrameInItem = f + 1;
                        TotalFramesCompleted++;
                        _runFrames++;
                        _runExposureSeconds += item.Exposure;
                        frameOk = true;
                        // A good frame supersedes any earlier per-frame error so
                        // the banner clears itself once the run recovers.
                        LastError = null;
                    } catch (OperationCanceledException) { throw; }
                    catch (Exception ex) {
                        _logger.LogWarning(ex, "Frame {Frame} capture failed for {Name}, retrying once",
                            f + 1, item.Name);

                        // Single retry after brief pause. Wait for the camera to be
                        // ready first: if the throw was a mid-capture disconnect, the
                        // watchdog may still be restarting the driver, and retrying
                        // against the dead device would just fail again. This also
                        // re-resolves cam, so the retry never uses a stale instance.
                        try {
                            await Task.Delay(2000, ct);
                            // Bounded wait (#635): give the watchdog's driver
                            // restart + reconnect time to land, but never block the
                            // run forever. null + non-cancelled token = timed out ->
                            // skip and move on.
                            var retryCam = await _cameraReady.WaitAsync("AUTORUN retry", ct,
                                timeout: CameraRecoveryBudget);
                            if (retryCam == null) {
                                ct.ThrowIfCancellationRequested();
                                LastError = $"Frame {f + 1} of {item.Name} skipped: camera did not recover";
                                _logger.LogWarning("AUTORUN retry: camera not back within budget; skipping frame {Frame}", f + 1);
                            } else {
                                NINA.Image.Interfaces.IImageData imageData;
                                using (_captureProgress.Begin("autorun", item.Exposure))
                                    imageData = await CameraCaptureGate.RunAsync(
                                () => retryCam.CaptureAsync(item.Exposure, capOpts, ct), ct);

                                // Same metadata, save and relay as the first attempt.
                                // This used to relay only, so a frame that succeeded on
                                // the retry was counted as done but never written to disk.
                                // Preview routing as above: AUTORUN never feeds the
                                // LIVE-tab stacking accumulator (FrameKind.Autorun).
                                await ProcessCapturedFrameAsync(imageData, item, imageType,
                                    isCalibration, effectiveTargetName, ct);

                                CurrentFrameInItem = f + 1;
                                TotalFramesCompleted++;
                                _runFrames++;
                                _runExposureSeconds += item.Exposure;
                                frameOk = true;
                                LastError = null;
                            }
                        } catch (OperationCanceledException) { throw; }
                        catch (Exception retryEx) {
                            _logger.LogError(retryEx, "Retry also failed for frame {Frame}, skipping", f + 1);
                            LastError = $"Frame {f + 1} of {item.Name} failed: {retryEx.Message}";
                        }
                    }

                    // Dither between frames (only after a successful capture, only
                    // if this isn't the very last frame of the very last item, and
                    // only for LIGHT, dithering darks/flats would corrupt the
                    // calibration master and hammer the mount needlessly).
                    if (frameOk && !isCalibration) {
                        _framesSinceDither++;
                        bool moreFramesComing = (f + 1 < item.Count) || (i + 1 < Items.Count);
                        if (moreFramesComing) {
                            // Report the finished sub to the barrier. When >=2
                            // imaging cameras are active it owns the cadence and
                            // (if this is the slowest camera) runs the round here;
                            // otherwise MaybeDitherAsync does the single-cam dither.
                            await _barrier.AfterSubAsync("main", item.Exposure, ct);
                            await MaybeDitherAsync(ct);
                        }
                    }
                }

                _logger.LogInformation("Completed item: {Name}", item.Name);
            }

            State = SequenceState.Idle;
            _logger.LogInformation("Sequence completed: {Frames} frames in {Elapsed}",
                TotalFramesCompleted,
                StartedAt.HasValue ? (DateTime.UtcNow - StartedAt.Value).ToString(@"hh\:mm\:ss") : "??");

            runOutcome = "completed";
            // The last frame's file and preview belong to this run, before the
            // end actions can power the host off.
            await DrainPostCaptureAsync();
            // Natural completion always fires the end-actions.
            await RunEndActionsAsync(triggeredByStop: false);

            // ...and, when the operator asked for it, sends the night's output
            // to the storage target. Fire and forget inside the service.
            try { _storagePush?.OffloadSessionAsync(StartedAt ?? DateTime.UtcNow); }
            catch (Exception ex) { _logger.LogWarning(ex, "Session offload could not start"); }

        } catch (OperationCanceledException) {
            _logger.LogInformation("Sequence cancelled");
            // The frame captured just before the stop is still being written.
            await DrainPostCaptureAsync();
            // Stop is a user action, only run housekeeping if the user opted in.
            if (EndActions.RunOnStop) {
                await RunEndActionsAsync(triggeredByStop: true);
            }
        } catch (Exception ex) {
            LastError = ex.Message;
            State = SequenceState.Idle;
            runOutcome = "FAILED";
            runError = ex.Message;
            _logger.LogError(ex, "Sequence failed");
            await DrainPostCaptureAsync();
            // Failure: still try housekeeping so the rig isn't left tracking unattended.
            await RunEndActionsAsync(triggeredByStop: true);
        } finally {
            try { _aux.NotifySessionActive(false); } catch { }
            try { _barrier.Deregister("main"); } catch { }
            ReportGuidingForSession();
            CompactAfterRun();
            var log = _runLog;
            _runLog = null;
            try { _runLogs?.End(log, runOutcome, runError); }
            catch (Exception ex) { _logger.LogWarning(ex, "Run log could not be closed"); }
        }
    }

    internal async Task ProcessCapturedFrameAsync(
        NINA.Image.Interfaces.IImageData imageData, SequenceItem item, string imageType,
        bool isCalibration, string? effectiveTargetName, CancellationToken ct) {
        // Populate exposure-level metadata before saving / relaying
        imageData.MetaData.Exposure.ExposureTime = item.Exposure;
        imageData.MetaData.Exposure.ImageType = imageType;
        // The item's filter names the slot it asked for; it is
        // only in the light path when a wheel is connected. An
        // item saved with a wheel kept its filter after the wheel
        // went, and stamped it on a DSLR dark (FILTER='G').
        if (!string.IsNullOrEmpty(item.Filter) && _equip.FilterWheel is { IsConnected: true })
            imageData.MetaData.Exposure.Filter = item.Filter;
        // Leave a LIGHT frame's target name UNSET so SaveImage's
        // FOV resolver fills it; a per-item name here would win over
        // the resolver and re-introduce the per-item naming.
        if (effectiveTargetName != null)
            imageData.MetaData.Target.Name = effectiveTargetName;
        if (item.Ra.HasValue) imageData.MetaData.Target.RightAscension = item.Ra.Value;
        if (item.Dec.HasValue) imageData.MetaData.Target.Declination = item.Dec.Value;

        // Name the file and take the capture-time metadata now (no-op if no
        // output dir); the bytes are written behind the capture, below.
        // imageType controls the calibration/light subfolder split in BuildSubDir.
        var pendingSave = _imageWriter.PrepareSave(imageData, targetName: effectiveTargetName,
            imageType: imageType, gain: item.Gain);
        bool autoGraXpert = EndActions.AutoGraXpert && !isCalibration && _graXpert.IsAvailable;

        // AUTORUN frames are saved to disk and shown in the
        // preview, but are NOT fed into the LIVE-tab stacking
        // accumulator. Live stacking is its own EAA loop driven
        // by the LIVE tab; routing scheduled-capture frames into
        // it would corrupt the stack and fire the live-stack
        // triggers, and calibration frames (BIAS/DARK/FLAT) must
        // never be stacked at all. Relay as Autorun so the frame
        // lands on the AUTORUN preview only, never the LIVE canvas.
        //
        // A relay failure does not fail the frame: it is already on disk,
        // and throwing here would send the caller into its retry, which
        // captures and saves the same frame a second time.
        //
        // The write and the relay run behind the capture, not in front of the
        // next exposure: on a Raspberry Pi 4 a 64 MB DSLR RAW takes 1 to 3 s
        // to reach the SD card, and the relay is where the RAW is decoded for
        // the first time (7.8 s for a 33 MP ARW), pushed full-size to every
        // browser. Together they cost each sub over 10 s of camera idle time.
        // Only when the previous frame is still being handled does the run
        // wait, so frames stay in order, each file is on disk before the one
        // after it, and at most one frame is held beyond the one being
        // exposed. The run and the end actions wait for the last one, so a
        // power-off end action never races the final write.
        if (!_postCapture.IsCompleted) await _postCapture;
        var frame = imageData;
        _postCapture = Task.Run(async () => {
            var savedPath = pendingSave?.Commit();
            if (autoGraXpert && !string.IsNullOrEmpty(savedPath)) StartAutoGraXpert(savedPath);
            try {
                await _relay.RelayImageAsync(frame, FrameKind.Autorun, ct);
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                _logger.LogWarning(ex, "AUTORUN preview relay failed for {Path}; the frame is saved",
                    savedPath ?? "(not saved)");
            }
        }, CancellationToken.None);
    }

    // Save and preview relay of the previous frame, running while the next
    // exposure is open. Completed when nothing is pending; drained before the
    // end actions run.
    private Task _postCapture = Task.CompletedTask;

    /// <summary>Wait for the last frame's save and relay. Never throws: both
    /// log their own failures.</summary>
    internal async Task DrainPostCaptureAsync() {
        try { await _postCapture; } catch { /* logged inside */ }
    }

    /// <summary>Auto-GraXpert BGE hook. Fire-and-forget so the next exposure
    /// doesn't wait on the ~10s BGE pass. Only LIGHT frames + only when the
    /// user opted in + only when GraXpert is actually installed. Decon and
    /// Denoise never auto-run, they hurt SNR on individual lights and are best
    /// on integrated masters; offered manually in STUDIO instead.</summary>
    private void StartAutoGraXpert(string fileToProcess) {
        _ = Task.Run(async () => {
            try {
                var opts = new NINA.Polaris.Services.External.GraXpertOptions(
                    Operation: NINA.Polaris.Services.External.GraXpertOperation.BackgroundExtraction);
                var res = await _graXpert.ProcessFrameAsync(
                    fileToProcess, opts, CancellationToken.None);
                if (!string.IsNullOrEmpty(res.Error)) {
                    _logger.LogWarning("Auto-GraXpert failed for {Path}: {Err}",
                        fileToProcess, res.Error);
                }
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Auto-GraXpert hook threw for {Path}", fileToProcess);
            }
        });
    }

    /// <summary>
    /// Give the large-object heap back at the end of a run.
    ///
    /// <para>A run is the heaviest large-object churn in the application and
    /// the only heavy path that never compacted. Live stacking, the native
    /// guider and the GraXpert hook all do this after their own heavy phase;
    /// AUTORUN did not, even though a frame from a 26 MP one-shot-colour camera
    /// is 52 MB on its own and the preview path debayers it to three planes
    /// before downsampling. Measured on an OPi 4 Pro with an ASI2600MC Pro: ten
    /// flats took the process to a 2.4 GB peak on a 3.8 GB board, and it came
    /// back down to about 540 MB only minutes later, when the collector got
    /// round to it by itself.</para>
    ///
    /// <para>Nothing was leaking; the high water mark was the problem, because
    /// that is what decides whether the next run meets an out-of-memory kill.
    /// A run ending is a user-paced moment, so one blocking full collection
    /// here costs nothing anyone can perceive. NEVER per frame.</para>
    /// </summary>
    private void CompactAfterRun() {
        try {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        } catch (Exception ex) {
            // Housekeeping is never the thing that breaks the end of a run.
            _logger.LogDebug(ex, "Post-run heap compaction raised");
        }
    }

    /// <summary>Say how guiding went, once, at the end of a run. Silent on a
    /// clean night: a report that always fires is one nobody reads.</summary>
    private void ReportGuidingForSession() {
        try {
            var summary = _guideGuard?.SummariseSession();
            if (string.IsNullOrEmpty(summary)) return;
            _logger.LogWarning("Guiding report for this run: {Summary}", summary);
            _notify?.Push("warn", "Guiding report: " + summary, 15000);
        } catch (Exception ex) {
            // Reporting must not be the thing that breaks the end of a run.
            _logger.LogDebug(ex, "Guiding session report failed");
        }
    }

    /// <summary>Auto-focus for one item. A failed or impossible run is logged
    /// and the item is captured anyway: the focus from before is better than
    /// losing the item.</summary>
    private async Task RunItemAutoFocusAsync(SequenceItem item, CancellationToken ct) {
        if (_autoFocus == null) return;
        if (_equip.Focuser is not { IsConnected: true }) {
            _logger.LogWarning("Auto-focus before '{Name}' skipped: the focuser is not connected", item.Name);
            return;
        }
        _logger.LogInformation("Auto-focus before '{Name}'", item.Name);
        WaitingFor = "Auto-focusing before the next item";
        try {
            _autoFocus.Start(new AutoFocusRequest { FocuserSource = "main" });
            while (_autoFocus.State == AutoFocusState.Running) {
                await Task.Delay(500, ct);
            }
            if (!string.IsNullOrEmpty(_autoFocus.LastError)) {
                _logger.LogWarning("Auto-focus before '{Name}' failed: {Err}; capturing at the previous focus",
                    item.Name, _autoFocus.LastError);
                _notify?.Push("warn", $"Auto-focus before '{item.Name}' failed: {_autoFocus.LastError}. "
                    + "The item is captured at the previous focus.", 12000);
            }
        } catch (OperationCanceledException) {
            // A stop during the sweep stops the sweep too.
            try { _autoFocus.Abort(); } catch { }
            throw;
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Auto-focus before '{Name}' could not run; capturing at the previous focus", item.Name);
        } finally {
            WaitingFor = null;
        }
    }

    /// <summary>
    /// Run the configured post-sequence actions. All failures are caught + logged;
    /// one broken action does not prevent the next from being tried. Uses a fresh
    /// cancellation token so a sequence-stop cannot cancel the cleanup itself.
    /// </summary>
    private async Task RunEndActionsAsync(bool triggeredByStop) {
        var ea = EndActions;
        if (ea == null) return;
        // The end events belong to the run that just ended: turned off and
        // saved before they run, so the next run starts without them and a
        // power-off below cannot leave them set. `ea` keeps this run's copy.
        ClearEndEvents();
        if (!ea.ParkMount && !ea.HomeMount && !ea.StopTracking && !ea.WarmCamera && !ea.DisconnectGuider
            && !ea.ShutdownHost) return;

        _logger.LogInformation("Running end-of-sequence actions (triggeredByStop={Stop})", triggeredByStop);
        using var ct = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        // Park supersedes stop-tracking, parking implies tracking off, and most
        // mounts refuse the explicit tracking-off command after they're parked.
        if (ea.ParkMount && _equip.Telescope != null) {
            try {
                _logger.LogInformation("End-action: parking mount");
                await _equip.Telescope.ParkAsync(ct.Token);
            } catch (Exception ex) {
                _logger.LogWarning(ex, "End-action park failed");
            }
        } else if (_equip.Telescope is { } mount) {
            // Home first, then tracking off: the home slew is a slew, and the
            // mount goes on tracking from home unless told otherwise.
            if (ea.HomeMount) {
                try {
                    if (!mount.Capabilities.SupportsFindHome) {
                        _logger.LogWarning("End-action home skipped: this mount does not report a home command");
                    } else if (mount.IsParked) {
                        _logger.LogWarning("End-action home skipped: the mount is parked");
                    } else {
                        _logger.LogInformation("End-action: sending the mount home");
                        await mount.FindHomeAsync(ct.Token);
                        await NINA.Polaris.Services.Sequencer.Instructions.MountWaits.UntilAsync(() => mount.IsSlewing, TimeSpan.FromSeconds(3), ct.Token);
                        if (!await NINA.Polaris.Services.Sequencer.Instructions.MountWaits.UntilAsync(() => !mount.IsSlewing, TimeSpan.FromSeconds(180), ct.Token))
                            _logger.LogWarning("End-action home: the mount was still slewing after 180 s");
                    }
                } catch (Exception ex) {
                    _logger.LogWarning(ex, "End-action home failed");
                }
            }
            if (ea.StopTracking) {
                try {
                    _logger.LogInformation("End-action: stopping tracking");
                    await mount.SetTrackingAsync(false, ct.Token);
                } catch (Exception ex) {
                    _logger.LogWarning(ex, "End-action stop-tracking failed");
                }
            }
        }

        if (ea.WarmCamera && _equip.Camera != null) {
            try {
                _logger.LogInformation("End-action: warming camera (cooler off)");
                await _equip.Camera.SetCoolerAsync(false, ct.Token);
            } catch (Exception ex) {
                _logger.LogWarning(ex, "End-action warm-camera failed");
            }
        }

        var endGuider = _guiders.Active;
        if (ea.DisconnectGuider && endGuider.IsConnected) {
            try {
                _logger.LogInformation("End-action: stopping guiding ({Backend})", endGuider.Backend);
                await endGuider.StopAsync();
            } catch (Exception ex) {
                _logger.LogWarning(ex, "End-action stop-guider failed");
            }
        }

        // Last, and only for a run that completed: a Stop or a failure keeps the
        // host up so the session can be looked at and resumed.
        if (ea.ShutdownHost) {
            if (triggeredByStop) {
                _logger.LogWarning("End-action power off skipped: the run was stopped or failed");
            } else if (_power == null) {
                _logger.LogWarning("End-action power off skipped: the power service is not available");
            } else {
                var r = _power.ScheduleShutdown();
                if (r.Ok) {
                    _logger.LogWarning("End-action: powering the host off");
                    _notify?.Push("ok", "Autorun complete. Powering the host off.", 12000);
                } else {
                    _logger.LogWarning("End-action power off refused: {Msg}", r.Message);
                    _notify?.Push("warn", $"Autorun complete, but the host was not powered off ({r.Message}).", 12000);
                }
            }
        }
    }

    private async Task WaitForSlewComplete(CancellationToken ct) {
        if (_equip.Telescope == null) return;

        for (int i = 0; i < 300; i++) {
            ct.ThrowIfCancellationRequested();
            if (!_equip.Telescope.IsSlewing) return;
            await Task.Delay(1000, ct);
        }
        _logger.LogWarning("Slew did not complete within 5 minutes");
    }

    /// <summary>
    /// Issue a dither command via PHD2 if all preconditions are met and we've
    /// hit the configured frame cadence. Waits for SettleDone before returning.
    /// Silently skips when conditions aren't met, never aborts the sequence.
    /// </summary>
    private async Task MaybeDitherAsync(CancellationToken ct) {
        if (!Dither.Enabled) return;
        if (Dither.EveryNFrames <= 0) return;
        // Multi-camera: the barrier owns the cadence (driven by the slowest cam)
        // and dithers for everyone in AfterSubAsync. Hand it our config and let
        // it run the round; the per-loop dither below is single-camera only.
        _barrier.ConfigureCadence(Dither.EveryNFrames, new DitherParams(
            Dither.Pixels, Dither.RaOnly, Dither.SettlePixels, Dither.SettleTime, Dither.SettleTimeout));
        if (_barrier.OwnsDither) return;
        if (_framesSinceDither < Dither.EveryNFrames) return;

        // Route through the active guider (native or external PHD2) so the
        // dither-every-N-frames cadence works on whichever backend is selected.
        var g = _guiders.Active;

        if (_barrier.Mount is { } mount && mount.StandsInFor(g)) {
            if (await mount.DitherAsync(Dither.Pixels, Dither.RaOnly, Dither.SettleTime, ct)) DithersIssued++;
            _framesSinceDither = 0;
            return;
        }

        if (!g.IsConnected) {
            _logger.LogDebug("Dither skipped: guider ({Backend}) not connected", g.Backend);
            _framesSinceDither = 0;
            return;
        }

        if (!g.IsGuiding) {
            _logger.LogDebug("Dither skipped: guider not guiding (state={State})", g.AppState);
            _framesSinceDither = 0;
            return;
        }

        _logger.LogInformation("Dithering {Px}px (after {N} frames, raOnly={RaOnly}, backend={Backend})",
            Dither.Pixels, _framesSinceDither, Dither.RaOnly, g.Backend);

        // Hook up SettleDone before we issue the dither to avoid race
        var settled = new TaskCompletionSource<SettleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSettled(SettleResult r) => settled.TrySetResult(r);
        g.Settled += OnSettled;

        try {
            await g.DitherAsync(
                pixels: Dither.Pixels,
                raOnly: Dither.RaOnly,
                settlePixels: Dither.SettlePixels,
                settleTime: Dither.SettleTime,
                settleTimeout: Dither.SettleTimeout,
                ct: ct);

            DithersIssued++;

            // Wait for SettleDone with a hard ceiling = configured timeout + 5s grace
            var maxWait = TimeSpan.FromSeconds(Dither.SettleTimeout + 5);
            using var settleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            settleCts.CancelAfter(maxWait);

            try {
                var result = await settled.Task.WaitAsync(settleCts.Token);
                if (result.Status == 0) {
                    _logger.LogInformation("Dither settled OK ({Total} frames, {Dropped} dropped)",
                        result.TotalFrames, result.DroppedFrames);
                } else {
                    _logger.LogWarning("Dither settle returned status {Status}: {Error}",
                        result.Status, result.Error);
                }
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                _logger.LogWarning("Dither settle timed out after {Sec}s, continuing sequence anyway",
                    Dither.SettleTimeout);
            }
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Dither command failed, continuing sequence without dither");
        } finally {
            g.Settled -= OnSettled;
            _framesSinceDither = 0;
        }
    }
}
