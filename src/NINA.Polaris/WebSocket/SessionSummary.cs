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
using System.Text.Json.Nodes;
using NINA.Polaris.WebSocket.Status;

namespace NINA.Polaris.WebSocket;

/// <summary>
/// What is going on in the session, in a couple of kilobytes: guiding, the
/// running capture, focus, the meridian. It picks fields from the same blocks
/// as the /ws/status frame, for a caller that asks once over HTTP and reads the
/// answer as text, like the assistant.
/// </summary>
public sealed class SessionSummary {
    // An empty list takes the whole block.
    private static readonly (string Block, string[] Fields)[] Picks = {
        ("hostActivity", new[] { "busy", "activity" }),
        ("guider", new[] { "backend", "connected", "appState", "guiding", "calibrating", "settling", "dithering",
            "rmsRA", "rmsDec", "rmsTotal", "peakRA", "peakDec", "pixelScale", "exposureMs", "ppec", "lastAlert", "lastAlertAt" }),
        ("liveCapture", new[] { "running", "exposure", "gain", "binX", "frames", "lastError" }),
        ("liveStack", new[] { "isRunning", "frameCount", "elapsedSeconds", "lastFrameHfr", "lastFrameStarCount",
            "cumulativeSnr", "targetSnr", "etaSeconds", "rejectedFrames", "lastRejectReason", "framesSavedToDisk",
            "saveFramesNoDir", "comet" }),
        ("sequence", new[] { "state", "currentItemIndex", "currentFrameInItem", "totalFrames", "totalFramesCompleted",
            "elapsedSeconds", "estimatedRemainingSeconds", "lastError", "waitingFor" }),
        ("advSeq", Array.Empty<string>()),
        ("plan", new[] { "active", "planName", "phase", "currentTarget", "currentItemCompleted", "currentItemTotal",
            "totalCompleted", "totalFrames", "endsAtUtc", "canResume", "holding", "holdReason", "skippedTargets" }),
        ("autoFocus", new[] { "state", "success", "bestPosition", "bestHfr", "finalHfr", "warning", "lastError", "completedAt" }),
        ("meridianFlip", new[] { "state", "timeToMeridianMinutes", "timeToFlipMinutes", "timeToSetMinutes",
            "flipsCompleted", "lastFlipError", "mountWarning", "safetyTripped", "safetyReason" }),
        ("cooling", Array.Empty<string>()),
        ("videoRecording", new[] { "recording", "path", "frames", "durationSec", "droppedFrames", "lastError" }),
        ("issCapture", Array.Empty<string>()),
    };

    private readonly IReadOnlyList<IStatusContributor> _contributors;

    public SessionSummary(IEnumerable<IStatusContributor> contributors) {
        var wanted = Picks.Select(p => p.Block).ToHashSet(StringComparer.Ordinal);
        _contributors = contributors.Where(c => c.Keys.Any(wanted.Contains)).ToList();
        var missing = wanted.Except(_contributors.SelectMany(c => c.Keys)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException("No contributor owns these status blocks: " + string.Join(", ", missing));
    }

    public JsonObject Build() {
        var tick = new StatusTick();
        foreach (var c in _contributors) c.Contribute(tick);
        var now = DateTimeOffset.Now;
        var summary = new JsonObject {
            ["utc"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["hostLocalTime"] = now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
        };
        foreach (var (block, fields) in Picks) {
            if (Pick(tick.Blocks[block], fields) is { } o) summary[block] = o;
        }
        return summary;
    }

    /// <summary>The fields that have a value, with numbers rounded to three
    /// decimals. Null when nothing is left.</summary>
    internal static JsonObject? Pick(object? block, string[] fields) {
        if (JsonSerializer.SerializeToNode(block, StatusStreamHandler.JsonOpts) is not JsonObject all) return null;
        var picked = new JsonObject();
        foreach (var (key, value) in all) {
            if (value == null || fields.Length > 0 && !fields.Contains(key)) continue;
            picked[key] = value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out double d)
                          && d != Math.Floor(d)
                ? JsonValue.Create(Math.Round(d, 3))
                : value.DeepClone();
        }
        return picked.Count > 0 ? picked : null;
    }
}
