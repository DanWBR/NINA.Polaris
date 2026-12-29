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

using NINA.Polaris.Services;

namespace NINA.Polaris.Endpoints;

/// <summary>The INDI drivers of the active rig (RIGS, INDI Drivers tab). Labels
/// travel in the body, because some contain characters a path can't carry.</summary>
public static class RigIndiDriversEndpoints {
    /// <param name="Force">Go on although a session is running.</param>
    public sealed record DriverRequest(string? Label, string? Action = null, bool Force = false);
    public sealed record AdoptRequest(string? Profile);

    public static void MapRigIndiDriversEndpoints(this IEndpointRouteBuilder app) {
        var group = app.MapGroup("/api/indi/rig-drivers");

        // A change made with the request must not stop halfway because the
        // browser went away, so only the reads follow the request's token.
        group.MapGet("/", async (RigIndiDriversService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetStatusAsync(ct)));
        group.MapGet("/installed", async (RigIndiDriversService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetInstalledAsync(ct)));

        group.MapPost("/add", async (DriverRequest req, RigIndiDriversService svc) =>
            Answer(await svc.AddAsync(req.Label ?? "")));
        group.MapPost("/remove", async (DriverRequest req, RigIndiDriversService svc) =>
            Answer(await svc.RemoveAsync(req.Label ?? "", req.Force)));
        group.MapPost("/driver", async (DriverRequest req, RigIndiDriversService svc) =>
            req.Action is "start" or "stop" or "restart" && !string.IsNullOrWhiteSpace(req.Label)
                ? Answer(await svc.DriverActionAsync(req.Label, req.Action, req.Force))
                : Results.BadRequest(new { error = "label and action (start, stop, restart) required" }));
        group.MapPost("/adopt", async (AdoptRequest req, RigIndiDriversService svc) =>
            Answer(await svc.AdoptAsync(req.Profile ?? "")));
        group.MapPost("/start", async (RigIndiDriversService svc) => Answer(await svc.StartRigAsync()));
        group.MapPost("/stop", async (RigIndiDriversService svc) => Answer(await svc.StopAllAsync()));
    }

    // 200 either way, with ok saying which: the page shows its own message, and
    // "busy" is a question for the operator rather than a fault.
    private static IResult Answer(RigIndiResult r) =>
        Results.Ok(new { ok = r.Ok, error = r.Error, busy = r.Busy });
}
