using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems.Endpoints;

/// <param name="Template">The built-in template whose columns the retro starts with; absent means <see cref="BuiltInRetroTemplates.DefaultKey"/>.</param>
/// <param name="TemplateId">
/// Instead, a saved template of the sprint's team or of its project as a whole, whose columns
/// and vote limits the retro starts with (<see cref="RetroTemplateEndpoints"/>).
/// </param>
public sealed record StartRetroRequest(string? Template = null, Guid? TemplateId = null);
public sealed record HandOffRetroRequest(string? UserId, uint Version);
/// <param name="Id">An existing column of this retro, kept (and renamed); absent for a new one.</param>
public sealed record RetroColumnInput(Guid? Id, string? Name);
/// <summary>The retro's whole column list, in order: listed columns stay, unlisted ones go, new ones are added.</summary>
public sealed record ReplaceRetroColumnsRequest(IReadOnlyList<RetroColumnInput>? Columns, uint Version);
public sealed record MoveRetroPhaseRequest(RetroPhase Phase, uint Version);
/// <param name="Seconds">How long the countdown runs, <see cref="Retro.MinTimerSeconds"/> to <see cref="Retro.MaxTimerSeconds"/>; null stops it.</param>
public sealed record SetRetroTimerRequest(int? Seconds, uint Version);
/// <summary>The retro's settings; an absent field is left as it is.</summary>
/// <param name="IsAnonymous">Whether cards are shown without their author, to everyone. Setup phase only.</param>
/// <param name="HideCardsWhileWriting">Whether each person sees only their own cards while writing. Setup phase only.</param>
/// <param name="VotesPerPerson">How many votes each person has, 1 to 20. Before voting starts only.</param>
/// <param name="MaxVotesPerTarget">The most votes one person puts on one card or group, 1 to <c>VotesPerPerson</c>. Before voting starts only.</param>
/// <param name="MoodCheck">Whether the retro opens with a mood check (<see cref="RetroMoodEndpoints"/>). Setup phase only; turning it off clears the scores.</param>
public sealed record UpdateRetroSettingsRequest(bool? IsAnonymous, bool? HideCardsWhileWriting, int? VotesPerPerson, int? MaxVotesPerTarget,
    uint Version, bool? MoodCheck = null);
public sealed record AddRetroCardRequest(Guid ColumnId, string? Text);
public sealed record EditRetroCardRequest(string? Text, uint Version);
/// <summary>
/// A drop of one card on another. The expected groups are what the caller saw, and the drop is
/// a compare-and-swap on them: a card's own version is no use here, since an anonymous retro
/// does not show other people's.
/// </summary>
/// <param name="TargetCardId">The card it was dropped on, in the same column.</param>
/// <param name="ExpectedGroupId">The dragged card's group as the caller saw it; null for none.</param>
/// <param name="ExpectedTargetGroupId">The target card's group as the caller saw it; null for none.</param>
public sealed record GroupRetroCardRequest(Guid TargetCardId, Guid? ExpectedGroupId, Guid? ExpectedTargetGroupId);
/// <param name="ExpectedGroupId">The group the caller saw the card in.</param>
public sealed record UngroupRetroCardRequest(Guid? ExpectedGroupId);
/// <param name="Title">Up to <see cref="RetroGroup.MaxTitleLength"/> characters once trimmed; blank clears it.</param>
public sealed record RenameRetroGroupRequest(string? Title, uint Version);
/// <summary>The caller's votes on one target: an ungrouped card or a group, exactly one of them.</summary>
/// <param name="Count">How many of the caller's votes the target holds from now on; 0 takes them all back.</param>
public sealed record SetRetroVoteRequest(Guid? CardId, Guid? GroupId, int Count);
/// <summary>An action made from one card or one group (exactly one), as a new item of the retro's team.</summary>
/// <param name="Title">The item's title, 1 to 500 characters.</param>
/// <param name="Type">A story (the default) or a task; a task needs <paramref name="ParentKey"/>.</param>
/// <param name="ParentKey">The item it goes under, in the same project: a story or bug for a task, an epic or feature for a story.</param>
/// <param name="AssigneeId">Who owns it: someone who can see the project, or nobody.</param>
/// <param name="Sprint"><c>next</c> puts it in the team's earliest planned sprint; absent leaves it in the backlog.</param>
public sealed record CreateRetroActionRequest(Guid? CardId, Guid? GroupId, string? Title, WorkItemType Type = WorkItemType.Story, string? ParentKey = null,
    string? AssigneeId = null, DateOnly? DueDate = null, string? Sprint = null);

/// <summary>
/// Sprint retrospectives. Routes follow the sprints': reads need an organization Guest and the
/// read scope, writes a Member and the write scope, and the project-level rules are
/// <see cref="RetroAccess"/>'s. Every board a route returns comes from <see cref="RetroReadModel"/>.
/// </summary>
/// <remarks>
/// The helpers other retro endpoint classes share (saving and committing a retro write, the
/// usual refusals) and the handlers the MCP tools run are <c>internal</c>, so a feature adds
/// its own endpoint class beside this one rather than growing it.
/// </remarks>
public static class RetroEndpoints
{
    public static IEndpointRouteBuilder MapRetroEndpoints(this IEndpointRouteBuilder api)
    {
        var sprints = api.MapGroup("/orgs/{orgSlug}/sprints").WithTags("Retrospectives").RequireAuthorization();
        sprints.MapPost("/{sprintId:guid}/retro", Start).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        sprints.MapGet("/{sprintId:guid}/retro", GetForSprint).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        var teams = api.MapGroup("/orgs/{orgSlug}/teams").WithTags("Retrospectives").RequireAuthorization();
        teams.MapGet("/{teamId:guid}/retros", List).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        var retros = api.MapGroup("/orgs/{orgSlug}/retros").WithTags("Retrospectives").RequireAuthorization();
        retros.MapGet("/{retroId:guid}", Get).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        retros.MapPost("/{retroId:guid}/facilitator", HandOff).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPut("/{retroId:guid}/columns", ReplaceColumns).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPost("/{retroId:guid}/phase", MovePhase).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPut("/{retroId:guid}/timer", SetTimer).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPatch("/{retroId:guid}", UpdateSettings).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPost("/{retroId:guid}/cards", AddCard).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPatch("/{retroId:guid}/cards/{cardId:guid}", EditCard).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapDelete("/{retroId:guid}/cards/{cardId:guid}", DeleteCard).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPost("/{retroId:guid}/cards/{cardId:guid}/group", GroupCard).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPost("/{retroId:guid}/cards/{cardId:guid}/ungroup", UngroupCard).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPatch("/{retroId:guid}/groups/{groupId:guid}", RenameGroup).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPut("/{retroId:guid}/votes", SetVote).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapGet("/{retroId:guid}/actions", ListActions).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        retros.MapPost("/{retroId:guid}/actions", AddAction).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapDelete("/{retroId:guid}/actions/{actionId:guid}", RemoveAction).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        api.MapGet("/orgs/{orgSlug}/retro-templates", () => Results.Ok(BuiltInRetroTemplates.All)).WithTags("Retrospectives")
            .RequireAuthorization().RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        api.MapRetroExportEndpoints();
        api.MapRetroMoodEndpoints();
        api.MapRetroDiscussionEndpoints();
        api.MapRetroSummaryEndpoints();
        return api;
    }

    /// <summary>
    /// Starts the sprint's retro with the caller, a person, as facilitator: 201 with the new board, or 200
    /// with the existing one when the sprint already has a retro, however close together two
    /// starts arrive. Only an active or completed sprint has something to look back on.
    /// </summary>
    private static async Task<IResult> Start(Guid sprintId, HttpContext http, StartRetroRequest? request, WorkItemsDbContext db,
        TenancyDbContext tenancy, RetroAccess access, RetroReadModel board, ICurrentUser user, ICurrentTenant tenant, TimeProvider clock, CancellationToken ct)
    {
        var sprint = await db.Sprints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprintId, ct);
        if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null || await access.RoleAsync(team.ProjectId, ct) is not { } role) return Results.NotFound();
        if (await access.StartRefusalAsync(http, team.ProjectId, role, ct) is { } refusal) return refusal;
        // Starting again always opens the sprint's retro, whatever template is named: the one it
        // started from may have been deleted since.
        if (await ExistingAsync(db, sprintId, ct) is { } existing) return Results.Ok(await board.BuildAsync(existing, user.UserId, ct));
        var (template, invalid) = await RetroTemplateEndpoints.ForStartAsync(db, request, team.ProjectId, team.Id, ct);
        if (invalid is not null) return invalid;
        if (sprint.State is not (SprintState.Active or SprintState.Completed))
            return Results.Problem(title: "The sprint has not started.", detail: "A retrospective starts from an active or completed sprint.",
                type: ProblemTypes.Conflict, statusCode: StatusCodes.Status409Conflict);

        var now = clock.GetUtcNow();
        var retro = new Retro
        {
            OrganizationId = tenant.OrganizationId!.Value, ProjectId = team.ProjectId, TeamId = team.Id, SprintId = sprint.Id,
            FacilitatorId = user.UserId!, CreatedBy = user.UserId!, CreatedAt = now, UpdatedAt = now, PhaseChangedAt = now,
            VotesPerPerson = template!.VotesPerPerson, MaxVotesPerTarget = template.MaxVotesPerTarget,
        };
        retro.Changed();
        db.Retros.Add(retro);
        // Copies, not references: a retro's columns and limits are its own from here on.
        db.RetroColumns.AddRange(template.Columns.Select((name, position) =>
            new RetroColumn { OrganizationId = retro.OrganizationId, RetroId = retro.Id, Name = name, Position = position }));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_retros_sprint" })
        {
            // Someone else's start committed first: theirs is the sprint's retro.
            db.ChangeTracker.Clear();
            return Results.Ok(await board.BuildAsync((await ExistingAsync(db, sprintId, ct))!, user.UserId, ct));
        }
        return Results.Created($"/api/v1/orgs/{http.Request.RouteValues["orgSlug"]}/retros/{retro.Id}", await board.BuildAsync(retro, user.UserId, ct));
    }

    private static async Task<IResult> List(Guid teamId, TenancyDbContext tenancy, RetroAccess access, RetroReadModel board, CancellationToken ct)
    {
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == teamId, ct);
        if (team is null || await access.RoleAsync(team.ProjectId, ct) is null) return Results.NotFound();
        return Results.Ok(await board.ListAsync(teamId, ct));
    }

    internal static async Task<IResult> Get(Guid retroId, RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct) =>
        await access.FindAsync(retroId, track: false, ct) is { } visible
            ? Results.Ok(await board.BuildAsync(visible.Retro, user.UserId, ct))
            : Results.NotFound();

    /// <summary>The sprint's retro, as <see cref="Get"/> shows it; 404 when the sprint has none or the caller cannot see it.</summary>
    internal static async Task<IResult> GetForSprint(Guid sprintId, WorkItemsDbContext db, RetroAccess access, RetroReadModel board,
        ICurrentUser user, CancellationToken ct) =>
        await ExistingAsync(db, sprintId, ct) is { } retro
            ? await Get(retro.Id, access, board, user, ct)
            : Results.NotFound();

    /// <summary>
    /// Makes someone else the facilitator. In any phase, Done included, so a retro's actions
    /// can still be followed up by whoever takes it over.
    /// </summary>
    private static async Task<IResult> HandOff(Guid retroId, HttpContext http, HandOffRetroRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.HandOffRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        var target = request.UserId?.Trim();
        if (string.IsNullOrEmpty(target) || !await access.MayFacilitateAsync(target, retro.ProjectId, ct))
            return Invalid("userId", "The new facilitator must be a person who is a member of the project.");
        if (retro.Version != request.Version) return Stale();
        if (retro.FacilitatorId != target)
        {
            db.Entry(retro).Property(x => x.Version).OriginalValue = request.Version;
            retro.FacilitatorId = target; retro.UpdatedAt = clock.GetUtcNow();
            retro.Changed();
            await db.SaveChangesAsync(ct);
        }
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Replaces the retro's columns with the list given, in its order, before anyone writes:
    /// the facilitator renames, adds, removes and reorders them in one compare-and-swap on the
    /// retro's version.
    /// </summary>
    private static async Task<IResult> ReplaceColumns(Guid retroId, HttpContext http, ReplaceRetroColumnsRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.FacilitateRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        if (RetroAccess.PhaseRefusal(retro, retro.Phase == RetroPhase.Setup, "Columns can only change before writing starts.") is { } late) return late;

        var input = request.Columns ?? [];
        if (input.Count is < RetroColumn.MinPerRetro or > RetroColumn.MaxPerRetro)
            return Invalid("columns", $"A retrospective has {RetroColumn.MinPerRetro} to {RetroColumn.MaxPerRetro} columns.");
        var names = input.Select(x => x?.Name?.Trim() ?? "").ToList();
        if (names.Any(x => x.Length is 0 or > RetroColumn.MaxNameLength))
            return Invalid("columns", $"Every column needs a name of 1 to {RetroColumn.MaxNameLength} characters.");
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            return Invalid("columns", "Two columns cannot have the same name.");
        var existing = await db.RetroColumns.Where(x => x.RetroId == retro.Id).ToDictionaryAsync(x => x.Id, ct);
        var kept = input.Where(x => x?.Id is not null).Select(x => x!.Id!.Value).ToList();
        if (kept.Distinct().Count() != kept.Count || kept.Any(id => !existing.ContainsKey(id)))
            return Invalid("columns", "A column id must be one of this retrospective's columns, listed once.");
        if (retro.Version != request.Version) return Stale();

        db.RetroColumns.RemoveRange(existing.Values.Where(x => !kept.Contains(x.Id)));
        for (var position = 0; position < input.Count; position++)
        {
            if (input[position]?.Id is { } id) { existing[id].Name = names[position]; existing[id].Position = position; }
            else db.RetroColumns.Add(new RetroColumn { OrganizationId = retro.OrganizationId, RetroId = retro.Id, Name = names[position], Position = position });
        }
        await SaveRetroAsync(db, retro, request.Version, clock, ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Moves the retro on: forward only, skipping allowed, and Done is final. A move ends any
    /// running timer; Done records when the retro was completed and asks for its summary (the
    /// wiki page and the chat message) in the same commit.
    /// </summary>
    private static async Task<IResult> MovePhase(Guid retroId, HttpContext http, MoveRetroPhaseRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.FacilitateRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        if (!Enum.IsDefined(request.Phase)) return Invalid("phase", "Unknown phase.");
        if (RetroAccess.PhaseRefusal(retro, RetroPhases.CanMove(retro.Phase, request.Phase),
            "A retrospective only moves forward to a later phase.") is { } wrong) return wrong;
        if (retro.Version != request.Version) return Stale();

        var now = clock.GetUtcNow();
        retro.Phase = request.Phase;
        retro.PhaseChangedAt = now;
        retro.TimerEndsAt = null; retro.TimerSeconds = null;
        if (retro.Phase == RetroPhase.Done)
        {
            retro.CompletedAt = now;
            retro.SummaryRequested(user.UserId!, postToChat: true);
        }
        await SaveRetroAsync(db, retro, request.Version, clock, ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Starts, restarts or stops the facilitator's countdown, in any phase but Done. The end
    /// is a server time, so every client counts down to the same moment; reaching it changes
    /// nothing, the facilitator still moves the phase on.
    /// </summary>
    private static async Task<IResult> SetTimer(Guid retroId, HttpContext http, SetRetroTimerRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.FacilitateRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        if (RetroAccess.PhaseRefusal(retro, allowedNow: true, "") is { } done) return done;
        if (request.Seconds is < Retro.MinTimerSeconds or > Retro.MaxTimerSeconds)
            return Invalid("seconds", $"A timer runs {Retro.MinTimerSeconds} to {Retro.MaxTimerSeconds} seconds.");
        if (retro.Version != request.Version) return Stale();
        // Stopping a timer that is not running changes nothing.
        if (request.Seconds is null && retro.TimerSeconds is null) return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));

        retro.TimerSeconds = request.Seconds;
        retro.TimerEndsAt = request.Seconds is { } seconds ? clock.GetUtcNow().AddSeconds(seconds) : null;
        await SaveRetroAsync(db, retro, request.Version, clock, ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// The facilitator's settings. Anonymity, hiding cards while writing and the mood check are
    /// chosen in Setup only, before anyone writes, so nobody writes a card expecting one rule and gets another.
    /// The vote limits can change until voting starts, so no vote is ever cast under other
    /// limits than the rest. Sending a setting's current value is no change, and allowed in any
    /// phase but Done.
    /// </summary>
    private static async Task<IResult> UpdateSettings(Guid retroId, HttpContext http, UpdateRetroSettingsRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.FacilitateRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        var anonymous = request.IsAnonymous ?? retro.IsAnonymous;
        var hide = request.HideCardsWhileWriting ?? retro.HideCardsWhileWriting;
        var privacyChanges = anonymous != retro.IsAnonymous || hide != retro.HideCardsWhileWriting;
        if (RetroAccess.PhaseRefusal(retro, !privacyChanges || retro.Phase == RetroPhase.Setup,
            "Anonymity and hiding cards while writing can only change before writing starts.") is { } late) return late;
        var moodCheck = request.MoodCheck ?? retro.MoodCheck;
        var moodChanges = moodCheck != retro.MoodCheck;
        if (RetroAccess.PhaseRefusal(retro, !moodChanges || retro.Phase == RetroPhase.Setup,
            "The mood check can only be turned on or off before writing starts.") is { } moodLate) return moodLate;
        var perPerson = request.VotesPerPerson ?? retro.VotesPerPerson;
        var perTarget = request.MaxVotesPerTarget ?? retro.MaxVotesPerTarget;
        var limitsChange = perPerson != retro.VotesPerPerson || perTarget != retro.MaxVotesPerTarget;
        if (RetroAccess.PhaseRefusal(retro, !limitsChange || retro.Phase < RetroPhase.Vote,
            "The vote limits can only change before voting starts.") is { } voting) return voting;
        if (perPerson is < Retro.MinVotesPerPerson or > Retro.MaxVotesPerPerson)
            return Invalid("votesPerPerson", $"Each person has {Retro.MinVotesPerPerson} to {Retro.MaxVotesPerPerson} votes.");
        if (perTarget < 1 || perTarget > perPerson)
            return Invalid("maxVotesPerTarget", "The most votes on one card or group is 1 to the votes each person has.");
        if (retro.Version != request.Version) return Stale();

        if (privacyChanges || limitsChange || moodChanges)
        {
            retro.IsAnonymous = anonymous;
            retro.HideCardsWhileWriting = hide;
            retro.VotesPerPerson = (short)perPerson;
            retro.MaxVotesPerTarget = (short)perTarget;
            retro.MoodCheck = moodCheck;
            if (moodChanges && !moodCheck) await RetroMoodEndpoints.SaveTurningOffAsync(db, retro, request.Version, clock, ct);
            else await SaveRetroAsync(db, retro, request.Version, clock, ct);
        }
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Adds the caller's card to a column, in the Write phase. The response is the board as the
    /// caller sees it, so it shows other people's cards only when the retro shows them anyway.
    /// </summary>
    internal static async Task<IResult> AddCard(Guid retroId, HttpContext http, AddRetroCardRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await access.LockAsync(retroId, exclusive: false, ct) is not { } retro) return Results.NotFound();
        if (RetroAccess.PhaseRefusal(retro, retro.Phase == RetroPhase.Write, "Cards are written in the Write phase.") is { } late) return late;
        if (CardText(request.Text) is not { } text) return InvalidText();
        if (!await db.RetroColumns.AnyAsync(x => x.Id == request.ColumnId && x.RetroId == retro.Id, ct))
            return Invalid("columnId", "The column must be one of this retrospective's columns.");
        // Counted under the share lock, which other card writes share: two adds racing for the
        // last place can both pass, so a limit can be overshot by a few. That is acceptable for
        // a guard against runaway boards, and not worth serializing every card write for.
        var cards = db.RetroCards.Where(x => x.RetroId == retro.Id);
        if (await cards.CountAsync(x => x.AuthorId == user.UserId, ct) >= RetroCard.MaxPerAuthor)
            return Invalid("text", $"You have written {RetroCard.MaxPerAuthor} cards on this retrospective, the most one person can.");
        if (await cards.CountAsync(ct) >= RetroCard.MaxPerRetro)
            return Invalid("text", $"This retrospective has {RetroCard.MaxPerRetro} cards, the most it can hold.");

        db.RetroCards.Add(RetroCard.Create(retro, request.ColumnId, user.UserId!, text, clock.GetUtcNow()));
        await CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Created((string?)null, await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>Rewrites one of the caller's own cards, until grouping starts. Anyone else's card is a 404.</summary>
    private static async Task<IResult> EditCard(Guid retroId, Guid cardId, HttpContext http, EditRetroCardRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var (own, missing) = await OwnCardAsync(db, access, user, retroId, cardId, ct);
        if (own is null) return missing!;
        var (retro, card) = own;
        if (CardText(request.Text) is not { } text) return InvalidText();
        if (card.Version != request.Version) return StaleCard();

        if (card.Text != text)
        {
            db.Entry(card).Property(x => x.Version).OriginalValue = request.Version;
            card.Text = text;
            card.UpdatedAt = clock.GetUtcNow();
            await CommitCardWriteAsync(db, transaction, retro, ct);
        }
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>Deletes one of the caller's own cards, until grouping starts. Anyone else's card is a 404.</summary>
    private static async Task<IResult> DeleteCard(Guid retroId, Guid cardId, HttpContext http, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var (own, missing) = await OwnCardAsync(db, access, user, retroId, cardId, ct);
        if (own is null) return missing!;
        var (retro, card) = own;

        db.RetroCards.Remove(card);
        await CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    private sealed record OwnCard(Retro Retro, RetroCard Card);

    /// <summary>
    /// The caller's own card, under the retro's share lock, or the refusal to changing it, once
    /// <see cref="RetroAccess.ParticipationRefusalAsync"/> has let the caller take part: 404
    /// when the retro is gone or the card is not the caller's (whether someone else's exists is
    /// not their business), then 409 once grouping has started.
    /// </summary>
    private static async Task<(OwnCard? Own, IResult? Refusal)> OwnCardAsync(WorkItemsDbContext db, RetroAccess access,
        ICurrentUser user, Guid retroId, Guid cardId, CancellationToken ct)
    {
        if (await access.LockAsync(retroId, exclusive: false, ct) is not { } retro) return (null, Results.NotFound());
        var card = await db.RetroCards.FirstOrDefaultAsync(x => x.Id == cardId && x.RetroId == retro.Id && x.AuthorId == user.UserId, ct);
        if (card is null) return (null, Results.NotFound());
        if (RetroAccess.PhaseRefusal(retro, retro.Phase == RetroPhase.Write, "Cards can be changed until grouping starts.") is { } late)
            return (null, late);
        return (new OwnCard(retro, card), null);
    }

    /// <summary>
    /// Drops a card onto another card of its column, while grouping: the dragged card joins the
    /// target's group, or the two make a new one. A group the dragged card leaves with a single
    /// card in it dissolves. Dropping a card on one of its own group changes nothing. When
    /// either card's group is no longer the one the caller saw, the drop is a 409: the caller
    /// refetches and decides again.
    /// </summary>
    private static async Task<IResult> GroupCard(Guid retroId, Guid cardId, HttpContext http, GroupRetroCardRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var (retro, wrong) = await GroupingRetroAsync(access, retroId, ct);
        if (retro is null) return wrong!;
        if (await ColumnOfAsync(db, retro, cardId, ct) is not { } columnId) return Results.NotFound();
        if (request.TargetCardId == cardId) return Invalid("targetCardId", "A card cannot be grouped with itself.");
        if (await ColumnOfAsync(db, retro, request.TargetCardId, ct) != columnId)
            return Invalid("targetCardId", "A card is grouped with another card of the same column.");

        var cards = await LockColumnAsync(db, retro, columnId, ct);
        var (dragged, target) = (cards[cardId], cards[request.TargetCardId]);
        if (target.GroupId is not null && target.GroupId == dragged.GroupId) return await UnchangedAsync(transaction, board, retro, user, ct);
        if (dragged.GroupId != request.ExpectedGroupId || target.GroupId != request.ExpectedTargetGroupId) return RegroupedMeanwhile();

        var groupId = target.GroupId ?? await NewGroupAsync(db, retro, columnId, ct);
        Guid[] joining = target.GroupId is null ? [dragged.Id, target.Id] : [dragged.Id];
        await db.RetroCards.Where(x => joining.Contains(x.Id)).ExecuteUpdateAsync(x => x.SetProperty(card => card.GroupId, groupId), ct);
        await DissolveLeftGroupAsync(db, cards.Values, dragged, ct);
        await CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Takes a card out of its group, while grouping. Out of a group of two, the other card is
    /// left alone, so the group dissolves. A card in no group is left as it is; a card now in
    /// another group than the one the caller saw is a 409.
    /// </summary>
    private static async Task<IResult> UngroupCard(Guid retroId, Guid cardId, HttpContext http, UngroupRetroCardRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var (retro, wrong) = await GroupingRetroAsync(access, retroId, ct);
        if (retro is null) return wrong!;
        if (await ColumnOfAsync(db, retro, cardId, ct) is not { } columnId) return Results.NotFound();

        var cards = await LockColumnAsync(db, retro, columnId, ct);
        var card = cards[cardId];
        if (card.GroupId is null) return await UnchangedAsync(transaction, board, retro, user, ct);
        if (card.GroupId != request.ExpectedGroupId) return RegroupedMeanwhile();

        await db.RetroCards.Where(x => x.Id == cardId).ExecuteUpdateAsync(x => x.SetProperty(row => row.GroupId, (Guid?)null), ct);
        await DissolveLeftGroupAsync(db, cards.Values, card, ct);
        await CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Renames a group, while grouping: anyone taking part can, as a compare-and-swap on the
    /// group's version. Who renamed it is not kept.
    /// </summary>
    private static async Task<IResult> RenameGroup(Guid retroId, Guid groupId, HttpContext http, RenameRetroGroupRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var (retro, wrong) = await GroupingRetroAsync(access, retroId, ct);
        if (retro is null) return wrong!;
        var group = await db.RetroGroups.FirstOrDefaultAsync(x => x.Id == groupId && x.RetroId == retro.Id, ct);
        if (group is null) return Results.NotFound();
        var title = request.Title?.Trim() ?? "";
        if (title.Length > RetroGroup.MaxTitleLength)
            return Invalid("title", $"A group's title has at most {RetroGroup.MaxTitleLength} characters.");
        if (group.Version != request.Version)
            return Results.Problem("The group was changed in the meantime.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);

        if (group.Title == title) return await UnchangedAsync(transaction, board, retro, user, ct);
        // A rename and a dissolve racing: whichever comes second finds the row changed or gone, a 409.
        db.Entry(group).Property(x => x.Version).OriginalValue = request.Version;
        group.Title = title;
        await CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Sets how many of the caller's votes one ungrouped card or one group holds, while voting;
    /// 0 takes them back. Sending the count it already holds changes nothing. A card in a group
    /// is a 422: its group is what gets the votes.
    /// </summary>
    /// <remarks>
    /// The limits are the database's (<c>work.check_retro_vote()</c>): over the per-target limit,
    /// or over the votes the caller has left, is a 409 <c>retro-vote-limit</c>, however many votes
    /// arrive at once. The retro row is locked <c>FOR NO KEY UPDATE</c> first, the lock the trigger
    /// takes, so the votes of one retro queue up instead of deadlocking on an upgrade from a share
    /// lock, and the phase cannot move on until this vote is committed. Who may vote is checked
    /// before that, outside the transaction, so a vote holding the lock needs no second pooled
    /// connection and the votes queued behind it cannot starve it of one. No version: like a
    /// reaction, the request says the result it wants, not a change to something seen. A vote
    /// pushes no <c>retro.changed</c>.
    /// </remarks>
    private static async Task<IResult> SetVote(Guid retroId, HttpContext http, SetRetroVoteRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await access.LockAsync(retroId, exclusive: true, ct) is not { } retro) return Results.NotFound();
        if (RetroAccess.PhaseRefusal(retro, retro.Phase == RetroPhase.Vote, "Votes are cast in the Vote phase.") is { } wrong) return wrong;
        if ((request.CardId is null) == (request.GroupId is null)) return Invalid("cardId", "Vote for exactly one card or one group.");
        if (request.Count is < 0 or > Retro.MaxVotesPerPerson) return Invalid("count", $"A vote count is 0 to {Retro.MaxVotesPerPerson}.");
        if (request.CardId is { } cardId)
        {
            var card = await db.RetroCards.AsNoTracking().Where(x => x.Id == cardId && x.RetroId == retro.Id)
                .Select(x => new { x.GroupId }).FirstOrDefaultAsync(ct);
            if (card is null) return Invalid("cardId", "The card must be one of this retrospective's cards.");
            if (card.GroupId is not null) return Invalid("cardId", "This card is in a group: vote for the group.");
        }
        else if (!await db.RetroGroups.AnyAsync(x => x.Id == request.GroupId && x.RetroId == retro.Id, ct))
            return Invalid("groupId", "The group must be one of this retrospective's groups.");

        var userId = user.UserId!;
        var votes = db.RetroVotes.Where(x => x.RetroId == retro.Id && x.VoterId == userId
            && (request.CardId != null ? x.CardId == request.CardId : x.GroupId == request.GroupId));
        if ((await votes.Select(x => (int?)x.Count).FirstOrDefaultAsync(ct) ?? 0) == request.Count)
            return await UnchangedAsync(transaction, board, retro, user, ct);

        if (request.Count == 0) await votes.ExecuteDeleteAsync(ct);
        else if (request.CardId is { } card)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO work.retro_votes (id, organization_id, retro_id, voter_id, card_id, count)
                VALUES ({Guid.CreateVersion7()}, {retro.OrganizationId}, {retro.Id}, {userId}, {card}, {(short)request.Count})
                ON CONFLICT (organization_id, retro_id, voter_id, card_id) WHERE card_id IS NOT NULL
                DO UPDATE SET count = EXCLUDED.count
                """, ct);
        else
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO work.retro_votes (id, organization_id, retro_id, voter_id, group_id, count)
                VALUES ({Guid.CreateVersion7()}, {retro.OrganizationId}, {retro.Id}, {userId}, {request.GroupId}, {(short)request.Count})
                ON CONFLICT (organization_id, retro_id, voter_id, group_id) WHERE group_id IS NOT NULL
                DO UPDATE SET count = EXCLUDED.count
                """, ct);
        // No retro.changed: while voting nobody else's board changes (totals are hidden and
        // what is left is each person's own), and a push would only tell everyone when someone
        // voted. The caller's board is this response; moving on to Discuss pushes the totals.
        await transaction.CommitAsync(ct);
        return Results.Ok(await board.BuildAsync(retro, userId, ct));
    }

    /// <summary>The label every action's item wears, so a filter (<c>label:retro-action</c>) finds them all.</summary>
    internal const string ActionLabel = "retro-action";

    /// <summary>
    /// The retro's actions and, in every phase, the open actions of the team's previous retro, so a
    /// new retro starts from what the last one left unfinished. Anyone who can see the retro may read them.
    /// </summary>
    internal static async Task<IResult> ListActions(Guid retroId, RetroAccess access, RetroReadModel board, CancellationToken ct) =>
        await access.FindAsync(retroId, track: false, ct) is { } visible
            ? Results.Ok(await board.ActionsAsync(visible.Retro, ct))
            : Results.NotFound();

    /// <summary>
    /// Turns a card or a group into an action, while discussing or once the retro is done: a new
    /// item of the retro's team (a story in its backlog by default, or in its next planned sprint),
    /// labelled <see cref="ActionLabel"/>, and the link back to what it came from, all in one
    /// commit. The facilitator creates it, so the item, its history, its watchers and its
    /// notifications name them; its description holds the card's text and a link to the retro,
    /// never who wrote the card.
    /// </summary>
    private static async Task<IResult> AddAction(Guid retroId, HttpContext http, CreateRetroActionRequest request, WorkItemsDbContext db,
        TenancyDbContext tenancy, IProjectAccess projects, RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.FacilitateRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        if (ActionPhaseRefusal(retro) is { } early) return early;
        if ((request.CardId is null) == (request.GroupId is null)) return Invalid("cardId", "Make an action from exactly one card or one group.");
        if (await board.ActionSourceAsync(retro, request.CardId, request.GroupId, ct) is not { } source)
            return request.CardId is null
                ? Invalid("groupId", "The group must be one of this retrospective's groups.")
                : Invalid("cardId", "The card must be one of this retrospective's cards.");
        var type = request.Type;
        if (type is not (WorkItemType.Story or WorkItemType.Task)) return Invalid("type", "An action is a story or a task.");

        Guid? parentId = null;
        if (!string.IsNullOrWhiteSpace(request.ParentKey))
        {
            var (projectKey, number) = WorkItemEndpoints.ParseKey(request.ParentKey.Trim());
            parentId = await db.Items.AsNoTracking().Where(x => x.ProjectId == retro.ProjectId && x.ProjectKey == projectKey && x.Number == number)
                .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
            if (parentId is null) return Invalid("parentKey", "The parent must be an item of this project.");
        }
        else if (type == WorkItemType.Task) return Invalid("parentKey", "A task needs a parent story or bug; without one, make it a story.");

        Guid? sprintId = null;
        if (!string.IsNullOrWhiteSpace(request.Sprint))
        {
            if (!request.Sprint.Trim().Equals("next", StringComparison.OrdinalIgnoreCase))
                return Invalid("sprint", "sprint is \"next\", or absent for the backlog.");
            // A task goes where its parent goes: one in an open sprint takes the task with it.
            if (type == WorkItemType.Task) return Invalid("sprint", "A task follows its parent's sprint: plan the parent instead.");
            var (next, error) = await SprintEndpoints.ResolveSprintAsync(db, retro.TeamId, "next", ct);
            if (error is not null) return Invalid("sprint", "The team has no planned sprint; plan one first.");
            sprintId = next;
        }

        var projectKeyOfRetro = await tenancy.Projects.AsNoTracking().Where(x => x.Id == retro.ProjectId).Select(x => x.Key).SingleAsync(ct);
        var sprintName = await db.Sprints.AsNoTracking().Where(x => x.Id == retro.SprintId).Select(x => x.Name).SingleAsync(ct);
        var link = $"/o/{http.Request.RouteValues["orgSlug"]}/p/{projectKeyOfRetro}/teams/{retro.TeamId}/retros/{retro.Id}";
        var create = new CreateWorkItemRequest(type, request.Title, ActionDescription(source, fromGroup: request.GroupId is not null, sprintName, link), null, null,
            string.IsNullOrWhiteSpace(request.AssigneeId) ? null : request.AssigneeId.Trim(), retro.TeamId, parentId,
            null, null, null, null, request.DueDate, null);
        var errors = await WorkItemCreation.ValidateAsync(db, tenancy, projects, retro.ProjectId, create, ct);
        // This request names the parent by key, so its refusal does too.
        if (errors.Remove("parentId", out var parentErrors)) errors["parentKey"] = parentErrors;
        if (errors.Count > 0)
            return Results.ValidationProblem(errors, statusCode: StatusCodes.Status422UnprocessableEntity, type: ProblemTypes.Validation);
        if (await WorkItemCreation.InitialStateAsync(db, retro.OrganizationId, retro.ProjectId, null, ct) is not { } state)
            return Results.Problem("The project workflow is still being initialized.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);

        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (sprintId is { } chosen && !await StillPlannedAsync(db, retro, chosen, ct))
            return Results.Problem(title: "The next sprint changed.",
                detail: "The team's next planned sprint was started or deleted in the meantime. Try again.",
                type: ProblemTypes.Conflict, statusCode: StatusCodes.Status409Conflict);
        var labelId = await ActionLabelIdAsync(db, retro, ct);
        var item = await WorkItemCreation.AddAsync(db, retro.OrganizationId, retro.ProjectId, projectKeyOfRetro,
            create with { LabelIds = [labelId] }, state, user.UserId!, now, ct);
        if (sprintId is { } planned)
        {
            // Logged as the sprint's scope like any other planning, so its report counts the action.
            item.SprintId = planned;
            await SprintEndpoints.LogScopeAsync(db, item, null, planned, now, ct);
        }
        var action = new RetroAction
        {
            OrganizationId = retro.OrganizationId, RetroId = retro.Id, ItemId = item.Id, CardId = request.CardId, GroupId = request.GroupId,
            CreatedAt = now, CreatedBy = user.UserId!,
        };
        db.RetroActions.Add(action);
        // A done retro's summary lists its actions: rewrite the page, without a second chat message.
        if (retro.Phase == RetroPhase.Done) retro.SummaryRequested(user.UserId!, postToChat: false);
        await CommitCardWriteAsync(db, transaction, retro, ct);
        var view = await board.ActionAsync(retro, action.Id, ct);
        return Results.Created($"/api/v1/orgs/{http.Request.RouteValues["orgSlug"]}/retros/{retro.Id}/actions/{action.Id}", view);
    }

    /// <summary>
    /// Unlinks an action from the retro, while discussing or once done. The item stays as it is.
    /// A done retro's summary is rewritten without it.
    /// </summary>
    private static async Task<IResult> RemoveAction(Guid retroId, Guid actionId, HttpContext http, WorkItemsDbContext db,
        RetroAccess access, ICurrentUser user, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.FacilitateRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        if (ActionPhaseRefusal(retro) is { } early) return early;
        var action = await db.RetroActions.FirstOrDefaultAsync(x => x.Id == actionId && x.RetroId == retro.Id, ct);
        if (action is null) return Results.NotFound();
        db.RetroActions.Remove(action);
        // One save and no transaction of its own: the push goes out once the unlink is committed,
        // and the summary request commits with it.
        if (retro.Phase == RetroPhase.Done) retro.SummaryRequested(user.UserId!, postToChat: false);
        retro.Changed();
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>Actions are recorded from Discuss on, Done included: following up is what a finished retro is for.</summary>
    private static IResult? ActionPhaseRefusal(Retro retro) => retro.Phase >= RetroPhase.Discuss ? null
        : Results.Problem(title: "Not in this phase.", detail: "Actions are recorded while discussing, and after the retrospective is done.",
            type: ProblemTypes.RetroPhase, statusCode: StatusCodes.Status409Conflict);

    /// <summary>
    /// Whether the sprint chosen as the team's next one still is a planned sprint of the team,
    /// under a share lock that keeps it so until the action commits: starting or deleting it
    /// waits, so the item never lands in a sprint that is gone or already running.
    /// </summary>
    private static async Task<bool> StillPlannedAsync(WorkItemsDbContext db, Retro retro, Guid sprintId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM work.sprints WHERE id = {sprintId} AND organization_id = {retro.OrganizationId} FOR SHARE", ct);
        return await db.Sprints.AsNoTracking().AnyAsync(x => x.Id == sprintId && x.TeamId == retro.TeamId && x.State == SprintState.Planned, ct);
    }

    /// <summary>
    /// The project's <see cref="ActionLabel"/> label, created the first time. Two first actions
    /// at once are safe: the insert waits on the other's row in the unique name index, then does
    /// nothing, and the select that follows reads the committed label.
    /// </summary>
    private static async Task<Guid> ActionLabelIdAsync(WorkItemsDbContext db, Retro retro, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO work.labels (id, organization_id, project_id, name)
            VALUES ({Guid.CreateVersion7()}, {retro.OrganizationId}, {retro.ProjectId}, {ActionLabel})
            ON CONFLICT (organization_id, project_id, lower(name)) DO NOTHING
            """, ct);
        return await db.Labels.AsNoTracking().Where(x => x.ProjectId == retro.ProjectId && x.Name.ToLower() == ActionLabel)
            .Select(x => x.Id).SingleAsync(ct);
    }

    /// <summary>
    /// An action's description: where it came from and the text it was made from. No author, in
    /// any retro: the item outlives the retro's own privacy rules, and its readers are not the
    /// retro's.
    /// </summary>
    /// <param name="fromGroup">Whether the action was made from a group (its title heads the cards) rather than a card.</param>
    private static string ActionDescription(RetroActionSource source, bool fromGroup, string sprintName, string link)
    {
        var text = new System.Text.StringBuilder();
        text.Append("Action from the [retrospective of ").Append(EscapeLinkText(sprintName)).Append("](").Append(link).Append(").\n\n");
        if (!fromGroup)
            foreach (var line in source.Texts[0].Split('\n')) text.Append("> ").Append(line.TrimEnd('\r')).Append('\n');
        else
        {
            text.Append("> **").Append(string.IsNullOrWhiteSpace(source.GroupTitle) ? "Untitled group" : source.GroupTitle.Trim()).Append("**\n>\n");
            foreach (var card in source.Texts) text.Append("> - ").Append(string.Join(' ', card.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))).Append('\n');
        }
        return text.ToString().TrimEnd();
    }

    private static string EscapeLinkText(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);

    /// <summary>
    /// The retro under its share lock, when its cards may be grouped now, or the refusal, once
    /// <see cref="RetroAccess.ParticipationRefusalAsync"/> has let the caller take part: 404 when
    /// the retro is gone, then 409 outside the Group phase. The share lock keeps the phase from
    /// moving on until the write commits, so groups never change once voting has started.
    /// </summary>
    private static async Task<(Retro? Retro, IResult? Refusal)> GroupingRetroAsync(RetroAccess access, Guid retroId, CancellationToken ct)
    {
        if (await access.LockAsync(retroId, exclusive: false, ct) is not { } retro) return (null, Results.NotFound());
        if (RetroAccess.PhaseRefusal(retro, retro.Phase == RetroPhase.Group, "Cards are grouped in the Group phase.") is { } wrong)
            return (null, wrong);
        return (retro, null);
    }

    /// <summary>The column of one of this retro's cards; null when the retro has no such card.</summary>
    private static Task<Guid?> ColumnOfAsync(WorkItemsDbContext db, Retro retro, Guid cardId, CancellationToken ct) =>
        db.RetroCards.AsNoTracking().Where(x => x.Id == cardId && x.RetroId == retro.Id).Select(x => (Guid?)x.ColumnId).FirstOrDefaultAsync(ct);

    private sealed record ColumnCard(Guid Id, Guid? GroupId);

    /// <summary>
    /// A grouping write or a vote that changes nothing: its locks (the retro's, a column's cards)
    /// are released before the board is built, so other writes do not wait on a read.
    /// </summary>
    private static async Task<IResult> UnchangedAsync(IDbContextTransaction transaction, RetroReadModel board, Retro retro, ICurrentUser user,
        CancellationToken ct)
    {
        await transaction.RollbackAsync(ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    private static IResult RegroupedMeanwhile() =>
        Results.Problem("The cards were regrouped in the meantime.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);

    /// <summary>
    /// Locks every card of the column, in id order, then reads them as they now stand. A
    /// grouping write can change any card of its column (the dragged card, the target, and the
    /// last card of a group it dissolves), so locking all of them in one fixed order queues
    /// two writes to the same column one behind the other without a deadlock, and the second
    /// reads what the first committed before comparing it with what its caller saw. Of two
    /// cards dropped on a third at the same moment, the first makes the group and the second
    /// is a 409 (the target is grouped now), so no card is lost or grouped twice; its caller
    /// refetches and drops again to make a group of three. Writes to other columns do not wait. While grouping no card is
    /// added, moved or deleted, so the set locked is the whole column.
    /// </summary>
    /// <remarks>
    /// <c>FOR NO KEY UPDATE</c>, the lock the <c>UPDATE</c>s that follow take anyway: it queues
    /// these writes just as well as <c>FOR UPDATE</c>, without also blocking the foreign-key
    /// checks of rows that reference a card.
    /// </remarks>
    private static async Task<Dictionary<Guid, ColumnCard>> LockColumnAsync(WorkItemsDbContext db, Retro retro, Guid columnId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM work.retro_cards
            WHERE organization_id = {retro.OrganizationId} AND retro_id = {retro.Id} AND column_id = {columnId}
            ORDER BY id FOR NO KEY UPDATE
            """, ct);
        return await db.RetroCards.AsNoTracking().Where(x => x.RetroId == retro.Id && x.ColumnId == columnId)
            .Select(x => new ColumnCard(x.Id, x.GroupId)).ToDictionaryAsync(x => x.Id, ct);
    }

    private static async Task<Guid> NewGroupAsync(WorkItemsDbContext db, Retro retro, Guid columnId, CancellationToken ct)
    {
        var group = new RetroGroup { OrganizationId = retro.OrganizationId, RetroId = retro.Id, ColumnId = columnId };
        db.RetroGroups.Add(group);
        await db.SaveChangesAsync(ct);
        return group.Id;
    }

    /// <summary>
    /// Dissolves the group a card just left when fewer than two cards remain in it. Deleting
    /// the group frees the card left behind (<c>ON DELETE SET NULL (group_id)</c>); every card
    /// of the column is already locked, so that waits for nobody.
    /// </summary>
    /// <param name="before">The column's cards as they were before the card left.</param>
    private static async Task DissolveLeftGroupAsync(WorkItemsDbContext db, IEnumerable<ColumnCard> before, ColumnCard leaving, CancellationToken ct)
    {
        if (leaving.GroupId is not { } left || before.Count(x => x.GroupId == left && x.Id != leaving.Id) >= 2) return;
        await db.RetroGroups.Where(x => x.Id == left).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Commits a card, group or action write, then pushes <c>retro.changed</c>. The order matters: the save
    /// inside the transaction would dispatch the event before the commit, and a client that
    /// refetched on it could miss the very card it was told about.
    /// </summary>
    internal static async Task CommitCardWriteAsync(WorkItemsDbContext db, IDbContextTransaction transaction, Retro retro, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        retro.Changed();
        // Nothing is left to write: this save only dispatches the event, now that the change is visible.
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The card's text trimmed, or null when it is blank or longer than the limit.</summary>
    private static string? CardText(string? text) =>
        text?.Trim() is { Length: > 0 and <= RetroCard.MaxTextLength } trimmed ? trimmed : null;

    private static IResult InvalidText() => Invalid("text", $"A card needs 1 to {RetroCard.MaxTextLength} characters of text.");

    private static IResult StaleCard() =>
        Results.Problem("The card was changed in the meantime.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);

    /// <summary>
    /// Saves a change to the retro as a compare-and-swap on the version the caller read, so of
    /// two facilitator writes based on the same board the second is a 409, never an overwrite.
    /// The retro row is always updated, even when only its columns changed.
    /// </summary>
    internal static async Task SaveRetroAsync(WorkItemsDbContext db, Retro retro, uint version, TimeProvider clock, CancellationToken ct)
    {
        var entry = db.Entry(retro);
        entry.Property(x => x.Version).OriginalValue = version;
        retro.UpdatedAt = clock.GetUtcNow();
        entry.Property(x => x.UpdatedAt).IsModified = true;
        retro.Changed();
        await db.SaveChangesAsync(ct);
    }

    internal static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] },
            statusCode: StatusCodes.Status422UnprocessableEntity, type: ProblemTypes.Validation);

    internal static IResult Stale() =>
        Results.Problem("The retrospective was changed by someone else.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);

    private static Task<Retro?> ExistingAsync(WorkItemsDbContext db, Guid sprintId, CancellationToken ct) =>
        db.Retros.AsNoTracking().FirstOrDefaultAsync(x => x.SprintId == sprintId, ct);
}
