using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Models;
using Touchline.Api.Services;
using Touchline.Api.Users;

namespace Touchline.Api.Controllers;

/// <summary>
/// Base for the fantasy and admin routes: requires a Supabase token, and the user always comes
/// from the token, never the request body.
/// </summary>
[ApiController]
[Authorize]
[TypeFilter(typeof(FantasyExceptionFilter))]
public abstract class FantasyControllerBase(CurrentUser currentUser, UserService users) : ControllerBase
{
    /// <summary>
    /// The signed-in manager (email optional). A deleted account gets 403 account_deleted; a suspended
    /// one can read but every write gets 403 account_suspended.
    /// </summary>
    protected async Task<AppUser> MeAsync(CancellationToken ct) => await MeAsync(readOnly: false, ct);

    /// <param name="readOnly">True for POST routes that never write (wizard validation): suspended managers may use them.</param>
    protected async Task<AppUser> MeAsync(bool readOnly, CancellationToken ct)
    {
        if (currentUser.AuthUserId is not { } authUserId) throw new ForbiddenException("Token has no valid 'sub' claim.");
        var me = await users.GetOrCreateAsync(authUserId, currentUser.Email, ct);
        HttpContext.Items[AdminAuditFilter.UserIdKey] = me.Id;
        if (!readOnly && !HttpMethods.IsGet(Request.Method) && !HttpMethods.IsHead(Request.Method))
        {
            await HttpContext.RequestServices.GetRequiredService<AccountService>().RequireCanWriteAsync(me.Id, ct);
        }
        return me;
    }

    /// <summary>Puts the squad version into the ETag, so the app can send it back in If-Match.</summary>
    protected void UseSquadVersion(int version) => HttpContext.Items[ETagAttribute.SquadVersionKey] = version;
}

[Route("api/v1/fantasy/team")]
public sealed class FantasyTeamController(CurrentUser currentUser, UserService users, FantasyTeamService teams, SafeWriteService safe, WizardService wizard)
    : FantasyControllerBase(currentUser, users)
{
    /// <summary>Quote transfers for the target gameweek: costs, bank, free transfers, hit, violations and the versions to confirm with. Saves nothing.</summary>
    [EnableRateLimiting(RateLimitPolicies.FantasyWrites)]
    [HttpPost("transfers/preview")]
    public async Task<IActionResult> PreviewTransfers(TransferPreviewRequest request, CancellationToken ct) =>
        Ok(await safe.PreviewAsync(await MeAsync(ct), request, ct));

    /// <summary>
    /// Confirm a quote. Needs the quote's gameweekId, squadVersion, priceRevision and quotedAtUtc, and an
    /// Idempotency-Key header: retrying with the same key and body returns the original receipt.
    /// </summary>
    [EnableRateLimiting(RateLimitPolicies.FantasyWrites)]
    [HttpPost("transfers/confirm")]
    public async Task<IActionResult> ConfirmTransfers(
        TransferConfirmRequest request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken ct) =>
        Ok(await safe.ConfirmAsync(await MeAsync(ct), request, idempotencyKey, ct));

    /// <summary>Free transfers granted and used, and hits charged, per gameweek.</summary>
    [HttpGet("transfers/ledger"), ETag]
    public async Task<IActionResult> TransferLedger(CancellationToken ct) => Ok(await safe.LedgerAsync(await MeAsync(ct), ct));

    /// <summary>A legal squad suggestion within the budget, or why none is possible. Saves nothing.</summary>
    [EnableRateLimiting(RateLimitPolicies.FantasyWrites)]
    [HttpPost("autopick/preview")]
    public async Task<IActionResult> AutopickPreview(AutopickRequest request, CancellationToken ct) =>
        Ok(await safe.AutopickAsync(await MeAsync(ct), request, ct));

    /// <summary>
    /// Wizard step check for a squad in progress (onboarding): budget left, positions filled vs needed, club counts,
    /// formation, bench and captaincy, with every broken rule named. Works before a team exists. Never saves.
    /// </summary>
    [HttpPost("squad/validate"), EnableRateLimiting(RateLimitPolicies.WizardChecks)]
    public async Task<IActionResult> ValidateSquad(SquadCheckRequest request, CancellationToken ct) =>
        Ok(await wizard.CheckSquadAsync(await MeAsync(readOnly: true, ct), request, ct));

    /// <summary>Wizard step check for a lineup or substitution on the saved squad. Never saves.</summary>
    [HttpPost("lineup/validate"), EnableRateLimiting(RateLimitPolicies.WizardChecks)]
    public async Task<IActionResult> ValidateLineup(LineupCheckRequest request, CancellationToken ct) =>
        Ok(await wizard.CheckLineupAsync(await MeAsync(readOnly: true, ct), request, ct));

    /// <summary>Wizard step check for a transfer set in progress (Out and In may differ in length): bank, positions, clubs, cost and hit. Never saves.</summary>
    [HttpPost("transfers/validate"), EnableRateLimiting(RateLimitPolicies.WizardChecks)]
    public async Task<IActionResult> ValidateTransfers(TransferCheckRequest request, CancellationToken ct) =>
        Ok(await wizard.CheckTransfersAsync(await MeAsync(readOnly: true, ct), request, ct));

    /// <summary>Chip entitlements this season and what can be done with each now.</summary>
    [HttpGet("chips"), ETag]
    public async Task<IActionResult> GetChips(CancellationToken ct) => Ok(await teams.ChipsAsync(await MeAsync(ct), ct));

    /// <summary>Cancel Bench Boost or Triple Captain before its gameweek's deadline.</summary>
    [EnableRateLimiting(RateLimitPolicies.FantasyWrites)]
    [HttpDelete("chips/{chip}")]
    public async Task<IActionResult> CancelChip(string chip, [FromQuery] int? gameweekId, CancellationToken ct) =>
        Ok(await teams.CancelChipAsync(await MeAsync(ct), chip, gameweekId, ct));

    /// <summary>My team for the current season (404 if none).</summary>
    [HttpGet, ETag]
    public async Task<IActionResult> Get(CancellationToken ct) => Ok(await teams.GetTeamAsync(await MeAsync(ct), ct));

    /// <summary>Rename my team (3–30 characters). Keeps the team id, picks, leagues and ranks; the old name goes to history.</summary>
    [HttpPatch, EnableRateLimiting(RateLimitPolicies.Account)]
    public async Task<IActionResult> Rename(RenameTeamRequest request, CancellationToken ct) =>
        Ok(await teams.RenameTeamAsync(await MeAsync(ct), request, ct));

    /// <summary>Create my team. Only a name is needed.</summary>
    [HttpPost, EnableRateLimiting(RateLimitPolicies.Account)]
    public async Task<IActionResult> Create(CreateTeamRequest request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await teams.CreateTeamAsync(await MeAsync(ct), request, ct));

    /// <summary>Everything the app needs to show the team offline. The ETag carries the squad version for If-Match.</summary>
    [HttpGet("snapshot"), ETag]
    public async Task<IActionResult> Snapshot(CancellationToken ct)
    {
        var snapshot = await teams.SnapshotAsync(await MeAsync(ct), ct);
        if (snapshot.Squad is { Version: > 0 } squad) UseSquadVersion(squad.Version);
        return Ok(snapshot);
    }

    /// <summary>Picks, formation, captaincy and bench for a gameweek (default: the next one).</summary>
    [HttpGet("squad"), ETag]
    public async Task<IActionResult> GetSquad([FromQuery] int? gameweek, CancellationToken ct)
    {
        var squad = await teams.GetSquadAsync(await MeAsync(ct), gameweek, ct);
        if (squad.Version > 0) UseSquadVersion(squad.Version);
        return Ok(squad);
    }

    /// <summary>First full squad pick: 15 players, formation, captain, vice-captain and bench order.</summary>
    [EnableRateLimiting(RateLimitPolicies.FantasyWrites)]
    [HttpPut("squad")]
    public async Task<IActionResult> SaveSquad(SquadRequest request, CancellationToken ct) =>
        Ok(await teams.SaveSquadAsync(await MeAsync(ct), request, ct));

    /// <summary>Change formation, starters, bench or captaincy for the next gameweek. Accepts If-Match.</summary>
    [EnableRateLimiting(RateLimitPolicies.FantasyWrites)]
    [HttpPut("lineup")]
    public async Task<IActionResult> SaveLineup(
        SquadRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken ct) =>
        Ok(await teams.SaveLineupAsync(await MeAsync(ct), request, ifMatch, ct));

    /// <summary>Transfers for the next gameweek. Returns the points cost and free transfers left. Accepts If-Match.</summary>
    [EnableRateLimiting(RateLimitPolicies.FantasyWrites)]
    [HttpPost("transfers")]
    public async Task<IActionResult> Transfers(
        TransfersRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken ct) =>
        Ok(await teams.MakeTransfersAsync(await MeAsync(ct), request, ifMatch, ct));

    /// <summary>Play bench_boost, triple_captain or wildcard for the next gameweek.</summary>
    [EnableRateLimiting(RateLimitPolicies.FantasyWrites)]
    [HttpPost("chips")]
    public async Task<IActionResult> Chips(ChipRequest request, CancellationToken ct) =>
        Ok(await teams.ActivateChipAsync(await MeAsync(ct), request, ct));

    /// <summary>
    /// Why my points are what they are: each player's points per fixture, multipliers with reasons, bench,
    /// hits, the revision used and what changed since the previous revision.
    /// </summary>
    [HttpGet("points/explain"), ETag]
    public async Task<IActionResult> Explain([FromQuery] int? gameweek, CancellationToken ct) =>
        Ok(await teams.ExplainAsync(await MeAsync(ct), gameweek, ct));

    /// <summary>My season so far: points, overall total and overall rank after each finalised gameweek.</summary>
    [HttpGet("history"), ETag]
    public async Task<IActionResult> History(CancellationToken ct) => Ok(await teams.HistoryAsync(await MeAsync(ct), ct));

    /// <summary>Points with a breakdown per player. Provisional (not saved) while the gameweek isn't finalised.</summary>
    [HttpGet("points"), ETag]
    public async Task<IActionResult> Points([FromQuery] int? gameweek, CancellationToken ct) =>
        Ok(await teams.GetPointsAsync(await MeAsync(ct), gameweek, ct));
}

[Route("api/v1/fantasy/leagues")]
public sealed class FantasyLeaguesController(
    CurrentUser currentUser, UserService users, FantasyContextService contexts, LeagueService leagues)
    : FantasyControllerBase(currentUser, users)
{
    /// <summary>My private leagues plus Overall, with my rank in each.</summary>
    [HttpGet, ETag]
    public async Task<IActionResult> Mine(CancellationToken ct) =>
        Ok(await leagues.MyLeaguesAsync(await ContextAsync(ct), ct));

    /// <summary>Create a private league. My team joins automatically; only I see the join code.</summary>
    [HttpPost, EnableRateLimiting(RateLimitPolicies.Account)]
    public async Task<IActionResult> Create(CreateLeagueRequest request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await leagues.CreateAsync(await ContextAsync(ct), request, ct));

    /// <summary>Join with an exact join code.</summary>
    [EnableRateLimiting(RateLimitPolicies.Account)]
    [HttpPost("join")]
    public async Task<IActionResult> Join(JoinLeagueRequest request, CancellationToken ct) =>
        Ok(await leagues.JoinAsync(await ContextAsync(ct), request, ct));

    /// <summary>Hand the league to another member (owner only). This is how an owner departs.</summary>
    [HttpPost("{id:int}/owner")]
    public async Task<IActionResult> TransferOwnership(int id, TransferOwnershipRequest request, CancellationToken ct) =>
        Ok(await leagues.TransferOwnershipAsync(await ContextAsync(ct), id, request.FantasyTeamId, ct));

    /// <summary>Archive the league (owner only). History is kept; nothing is deleted.</summary>
    [HttpPost("{id:int}/archive")]
    public async Task<IActionResult> Archive(int id, CancellationToken ct)
    {
        await leagues.ArchiveAsync(await ContextAsync(ct), id, ct);
        return NoContent();
    }

    /// <summary>My rank in the league after each finalised gameweek.</summary>
    [HttpGet("{id}/history"), ETag, EnableRateLimiting(RateLimitPolicies.Standings)]
    public async Task<IActionResult> RankHistory(string id, CancellationToken ct) =>
        Ok(await leagues.RankHistoryAsync(await ContextAsync(ct), id, ct));

    /// <summary>Leave a league (the owner can't).</summary>
    [HttpPost("{id:int}/leave")]
    public async Task<IActionResult> Leave(int id, CancellationToken ct)
    {
        await leagues.LeaveAsync(await ContextAsync(ct), id, ct);
        return NoContent();
    }

    /// <summary>
    /// Standings: season totals, or one gameweek with ?gameweek=N. "overall" works as the id. Paged
    /// (?page, ?pageSize, max 200); "me" is my row wherever it falls; "revision" names the scores used.
    /// </summary>
    [HttpGet("{id}/standings"), ETag, EnableRateLimiting(RateLimitPolicies.Standings)]
    public async Task<IActionResult> Standings(string id, [FromQuery] int? gameweek, CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = LeagueService.DefaultPageSize) =>
        Ok(await leagues.StandingsAsync(await ContextAsync(ct), id, gameweek, ct, page, pageSize));

    private async Task<FantasyContext> ContextAsync(CancellationToken ct) =>
        await contexts.LoadAsync(await MeAsync(ct), trackTeam: false, ct);
}

/// <summary>Admin routes. Require app.users.is_admin (docs/migrations/003). Every call is audited (migration 012).</summary>
[Route("api/v1/admin")]
[ServiceFilter(typeof(AdminAuditFilter))]
public sealed class AdminController(
    CurrentUser currentUser,
    UserService users,
    AdminService admin,
    GameweekService gameweeks,
    PointsService points,
    PricingService pricing,
    ValuationService valuation,
    AvailabilityService availability,
    FootballService football,
    TimeProvider time)
    : FantasyControllerBase(currentUser, users)
{
    [HttpPost("gameweeks")]
    public async Task<IActionResult> CreateGameweek(CreateGameweekRequest request, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        return StatusCode(StatusCodes.Status201Created, await gameweeks.CreateAsync(request, time.GetUtcNow(), me.Id, ct));
    }

    /// <summary>After the deadline: freeze every team's entry and reconcile accepted receipts with the locked entries.</summary>
    [HttpPost("gameweeks/{id:int}/lock")]
    public async Task<IActionResult> LockGameweek(int id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await HttpContext.RequestServices.GetRequiredService<SafeWriteService>().LockReportAsync(id, time.GetUtcNow(), ct));
    }

    /// <summary>Change a future gameweek's deadline. A passed deadline never changes.</summary>
    [HttpPut("gameweeks/{id:int}/deadline")]
    public async Task<IActionResult> UpdateDeadline(int id, UpdateDeadlineRequest request, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await gameweeks.UpdateDeadlineAsync(id, request, time.GetUtcNow(), ct));
    }

    /// <summary>Move a fixture to another gameweek (or unassign it). Recorded with reason and admin. Needs migration 007.</summary>
    [HttpPut("fixtures/{id:int}/gameweek")]
    public async Task<IActionResult> AssignFixture(int id, AssignFixtureRequest request, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        return Ok(await gameweeks.AssignFixtureAsync(id, request, me.Id, time.GetUtcNow(), ct));
    }

    /// <summary>A fixture's gameweek assignment history, newest first.</summary>
    [HttpGet("fixtures/{id:int}/gameweek-history")]
    public async Task<IActionResult> FixtureGameweekHistory(int id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(new { fixtureId = id, history = await gameweeks.HistoryAsync(id, ct) });
    }

    /// <summary>
    /// Finalise: publishes the final revision once every fixture is complete (worker evidence) or resolved
    /// by an admin. Never on fixture states alone. Before migration 011, needs the worker's evidence.
    /// </summary>
    [HttpPost("gameweeks/{id:int}/score")]
    public async Task<IActionResult> Score(int id, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        RequireScoringNotPaused();
        var settlement = Settlement();
        return Ok(await settlement.ReadyAsync(ct)
            ? await settlement.FinaliseAsync(id, me.Id, time.GetUtcNow(), ct)
            : await points.FinaliseAsync(id, time.GetUtcNow(), ct));
    }

    /// <summary>The gameweek's state, per-fixture completeness and blockers. Read only.</summary>
    [HttpGet("gameweeks/{id:int}/settlement")]
    public async Task<IActionResult> Settlement(int id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await Settlement().EvaluateAsync(id, time.GetUtcNow(), ct));
    }

    /// <summary>Re-evaluate and record the state transition (reason, input revision, actor).</summary>
    [HttpPost("gameweeks/{id:int}/settlement")]
    public async Task<IActionResult> RecordSettlement(int id, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        RequireScoringNotPaused();
        return Ok(await Settlement().RecordStateAsync(id, me.Id, time.GetUtcNow(), ct));
    }

    /// <summary>Record an outcome for a finished fixture without worker evidence: verified_zero, manual_resolution or unattributed_resolved.</summary>
    [HttpPost("fixtures/{id:int}/resolution")]
    public async Task<IActionResult> ResolveFixture(int id, ResolveFixtureRequest request, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        return Ok(await Settlement().ResolveFixtureAsync(id, request, me.Id, time.GetUtcNow(), ct));
    }

    /// <summary>Preview a correction to a final gameweek: changed players, teams and overall ranks. Publishes nothing.</summary>
    [HttpPost("gameweeks/{id:int}/corrections/preview")]
    public async Task<IActionResult> PreviewCorrection(int id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await Settlement().PreviewCorrectionAsync(id, time.GetUtcNow(), ct));
    }

    /// <summary>Publish an amendment revision (source, reason, previous revision) with a correction message.</summary>
    [HttpPost("gameweeks/{id:int}/corrections")]
    public async Task<IActionResult> PublishCorrection(int id, CorrectionRequest request, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        RequireScoringNotPaused();
        return Ok(await Settlement().PublishCorrectionAsync(id, request, me.Id, time.GetUtcNow(), ct));
    }

    /// <summary>Every score revision of a gameweek, oldest first.</summary>
    [HttpGet("gameweeks/{id:int}/revisions")]
    public async Task<IActionResult> Revisions(int id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(new { gameweekId = id, revisions = await Settlement().HistoryAsync(id, ct) });
    }

    /// <summary>Operations:ScoringPaused stops finalising, corrections and recorded transitions during an incident.</summary>
    private void RequireScoringNotPaused()
    {
        if (HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptionsSnapshot<OperationsOptions>>().Value.ScoringPaused)
        {
            throw new CodedException(StatusCodes.Status503ServiceUnavailable, "scoring_paused", "Scoring paused",
                "Scoring is paused by operations (Operations:ScoringPaused). Reads and live points continue.");
        }
    }

    private SettlementService Settlement() => HttpContext.RequestServices.GetRequiredService<SettlementService>();

    /// <summary>
    /// Diagnostics for the matchday operator: live fixtures whose poller has stalled (alert when any), the
    /// newest football commit, and the provider quota the worker last saw. Details stay admin-only.
    /// </summary>
    [HttpGet("diagnostics")]
    public async Task<IActionResult> Diagnostics(CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        var health = HttpContext.RequestServices.GetRequiredService<HealthService>();
        var stalled = await health.StalledLiveFixturesAsync(ct);
        var freshness = await health.FreshnessAsync(ct);
        return Ok(new
        {
            alerts = stalled.Alert ? new[] { $"{stalled.Count} live fixture(s) not observed by the worker for 3+ minutes (stalled poller)." } : [],
            stalledLiveFixtures = stalled,
            freshness,
            providerQuota = await health.ProviderQuotaAsync(ct),
            checkedAtUtc = time.GetUtcNow(),
        });
    }

    /// <summary>Staging only: (re)create the two reference managers and reset their private league (archive + recreate).</summary>
    [HttpPost("staging-kit/reset")]
    public async Task<IActionResult> ResetStagingKit(CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await HttpContext.RequestServices.GetRequiredService<StagingKitService>().ResetAsync(ct));
    }

    [HttpPost("transfer-windows")]
    public async Task<IActionResult> CreateTransferWindow(CreateTransferWindowRequest request, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return StatusCode(StatusCodes.Status201Created, await pricing.CreateWindowAsync(request, ct));
    }

    [HttpGet("transfer-windows")]
    public async Task<IActionResult> ListTransferWindows([FromQuery] int? seasonId, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await pricing.ListWindowsAsync(seasonId, ct));
    }

    /// <summary>Dry run of a pre-season price run for the season, plus a backtest where results exist. Saves nothing.</summary>
    [HttpPost("prices/preview")]
    public async Task<IActionResult> PreviewPrices([FromQuery] int seasonId, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await pricing.PreviewAsync(seasonId, ct));
    }

    /// <summary>The once-per-window price run. Refuses a second run for the same window unless force=true.</summary>
    [HttpPost("prices/recalculate")]
    public async Task<IActionResult> RecalculatePrices([FromQuery] int windowId, [FromQuery] bool force, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await pricing.RecalculateAsync(windowId, force, ct));
    }

    [HttpGet("prices/minimum-floor-preview")]
    public async Task<IActionResult> PreviewMinimumPriceFloor([FromQuery] int seasonId, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await pricing.PreviewMinimumPriceAsync(seasonId, ct));
    }

    [HttpPost("prices/minimum-floor")]
    public async Task<IActionResult> ApplyMinimumPriceFloor(PriceFloorRequest request, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await pricing.ApplyMinimumPriceAsync(request, ct));
    }

    /// <summary>Dry run of the R100m PVI valuation engine and 5,000-squad affordability simulation. Saves nothing.</summary>
    [HttpPost("prices/valuation/preview")]
    public async Task<IActionResult> PreviewValuation([FromQuery] int? seasonId, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        var sid = seasonId ?? (await football.GetCurrentPslSeasonAsync(ct))?.Id
            ?? throw new NotFoundException("No current PSL season is flagged is_current in football.seasons.");
        return Ok(await valuation.PreviewAsync(sid, ct));
    }

    /// <summary>Publish and lock static initial prices for the season from the R100m PVI valuation engine.</summary>
    [HttpPost("prices/valuation/publish")]
    public async Task<IActionResult> PublishValuation([FromQuery] int? seasonId, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        var sid = seasonId ?? (await football.GetCurrentPslSeasonAsync(ct))?.Id
            ?? throw new NotFoundException("No current PSL season is flagged is_current in football.seasons.");
        return Ok(await valuation.PublishAndLockAsync(sid, ct));
    }

    [HttpPut("players/{id:int}/price-override")]
    public async Task<IActionResult> PriceOverride(int id, PriceOverrideRequest request, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        return Ok(await pricing.AddOverrideAsync(id, request, me.Id, ct));
    }

    /// <summary>Mark a player pickable (e.g. a new signing with no matchday squad yet) or not, for a season. Needs migration 006.</summary>
    [HttpPut("players/{id:int}/available")]
    public async Task<IActionResult> SetAvailable(int id, AvailabilityOverrideRequest request, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        var seasonId = request.SeasonId ?? (await football.GetCurrentPslSeasonAsync(ct))?.Id
            ?? throw new NotFoundException("No current PSL season is flagged is_current in football.seasons.");
        return Ok(await availability.SetOverrideAsync(id, seasonId, request.Available, request.Reason ?? "", me.Id, ct));
    }

    /// <summary>Suspend or reinstate an account (read-only, hidden from Overall). Needs migration 009.</summary>
    [HttpPut("users/{id:int}/suspension")]
    public async Task<IActionResult> Suspend(int id, SuspendRequest request, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await HttpContext.RequestServices.GetRequiredService<AccountService>().SetSuspendedAsync(id, request, ct));
    }

    private async Task<AppUser> RequireAdminAsync(CancellationToken ct)
    {
        var me = await MeAsync(ct);
        await admin.RequireAdminAsync(me.Id, ct);
        return me;
    }
}
