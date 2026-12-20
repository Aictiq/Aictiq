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
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems.Endpoints;

/// <param name="Template">The template whose columns the retro starts with; absent means <see cref="RetroTemplates.DefaultKey"/>.</param>
public sealed record StartRetroRequest(string? Template = null);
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
public sealed record UpdateRetroSettingsRequest(bool? IsAnonymous, bool? HideCardsWhileWriting, uint Version);
public sealed record AddRetroCardRequest(Guid ColumnId, string? Text);
public sealed record EditRetroCardRequest(string? Text, uint Version);

/// <summary>
/// Sprint retrospectives. Routes follow the sprints': reads need an organization Guest and the
/// read scope, writes a Member and the write scope, and the project-level rules are
/// <see cref="RetroAccess"/>'s. Every board a route returns comes from <see cref="RetroReadModel"/>.
/// </summary>
public static class RetroEndpoints
{
    public static IEndpointRouteBuilder MapRetroEndpoints(this IEndpointRouteBuilder api)
    {
        var sprints = api.MapGroup("/orgs/{orgSlug}/sprints").WithTags("Retrospectives").RequireAuthorization();
        sprints.MapPost("/{sprintId:guid}/retro", Start).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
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
        api.MapGet("/orgs/{orgSlug}/retro-templates", () => Results.Ok(RetroTemplates.All)).WithTags("Retrospectives")
            .RequireAuthorization().RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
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
        if (RetroTemplates.Find(request?.Template) is not { } template)
            return Invalid("template", $"Choose one of: {string.Join(", ", RetroTemplates.All.Select(x => x.Key))}.");
        if (await ExistingAsync(db, sprintId, ct) is { } existing) return Results.Ok(await board.BuildAsync(existing, user.UserId, ct));
        if (sprint.State is not (SprintState.Active or SprintState.Completed))
            return Results.Problem(title: "The sprint has not started.", detail: "A retrospective starts from an active or completed sprint.",
                type: ProblemTypes.Conflict, statusCode: StatusCodes.Status409Conflict);

        var now = clock.GetUtcNow();
        var retro = new Retro
        {
            OrganizationId = tenant.OrganizationId!.Value, ProjectId = team.ProjectId, TeamId = team.Id, SprintId = sprint.Id,
            FacilitatorId = user.UserId!, CreatedBy = user.UserId!, CreatedAt = now, UpdatedAt = now, PhaseChangedAt = now
        };
        retro.Changed();
        db.Retros.Add(retro);
        // Copies, not references: a retro's columns are its own from here on.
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

    private static async Task<IResult> Get(Guid retroId, RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct) =>
        await access.FindAsync(retroId, track: false, ct) is { } visible
            ? Results.Ok(await board.BuildAsync(visible.Retro, user.UserId, ct))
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
    /// running timer; Done records when the retro was completed.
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
        if (retro.Phase == RetroPhase.Done) retro.CompletedAt = now;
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
    /// The facilitator's settings. Anonymity and hiding cards while writing are chosen in Setup
    /// only, before anyone writes, so nobody writes a card expecting one rule and gets another.
    /// Sending a setting's current value is no change, and allowed in any phase but Done.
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
        if (retro.Version != request.Version) return Stale();

        if (privacyChanges)
        {
            retro.IsAnonymous = anonymous;
            retro.HideCardsWhileWriting = hide;
            await SaveRetroAsync(db, retro, request.Version, clock, ct);
        }
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Adds the caller's card to a column, in the Write phase. The response is the board as the
    /// caller sees it, so it shows other people's cards only when the retro shows them anyway.
    /// </summary>
    private static async Task<IResult> AddCard(Guid retroId, HttpContext http, AddRetroCardRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await access.FindLockedAsync(retroId, ct) is not { } visible) return Results.NotFound();
        var retro = visible.Retro;
        if (await access.ParticipateRefusalAsync(http, retro.ProjectId, visible.Role, ct) is { } refusal) return refusal;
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
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var (own, refusal) = await OwnCardAsync(db, access, http, user, retroId, cardId, ct);
        if (own is null) return refusal!;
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
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var (own, refusal) = await OwnCardAsync(db, access, http, user, retroId, cardId, ct);
        if (own is null) return refusal!;
        var (retro, card) = own;

        db.RetroCards.Remove(card);
        await CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    private sealed record OwnCard(Retro Retro, RetroCard Card);

    /// <summary>
    /// The caller's own card, under the retro's share lock, or the refusal to changing it, in
    /// order: 404 when the retro is not visible, 403 or 409 for the caller or the project, 404
    /// when the card is not the caller's (whether someone else's exists is not their business),
    /// then 409 once grouping has started.
    /// </summary>
    private static async Task<(OwnCard? Own, IResult? Refusal)> OwnCardAsync(WorkItemsDbContext db, RetroAccess access,
        HttpContext http, ICurrentUser user, Guid retroId, Guid cardId, CancellationToken ct)
    {
        if (await access.FindLockedAsync(retroId, ct) is not { } visible) return (null, Results.NotFound());
        var retro = visible.Retro;
        if (await access.ParticipateRefusalAsync(http, retro.ProjectId, visible.Role, ct) is { } refusal) return (null, refusal);
        var card = await db.RetroCards.FirstOrDefaultAsync(x => x.Id == cardId && x.RetroId == retro.Id && x.AuthorId == user.UserId, ct);
        if (card is null) return (null, Results.NotFound());
        if (RetroAccess.PhaseRefusal(retro, retro.Phase == RetroPhase.Write, "Cards can be changed until grouping starts.") is { } late)
            return (null, late);
        return (new OwnCard(retro, card), null);
    }

    /// <summary>
    /// Commits a card write, then pushes <c>retro.changed</c>. The order matters: the save
    /// inside the transaction would dispatch the event before the commit, and a client that
    /// refetched on it could miss the very card it was told about.
    /// </summary>
    private static async Task CommitCardWriteAsync(WorkItemsDbContext db, IDbContextTransaction transaction, Retro retro, CancellationToken ct)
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
    private static async Task SaveRetroAsync(WorkItemsDbContext db, Retro retro, uint version, TimeProvider clock, CancellationToken ct)
    {
        var entry = db.Entry(retro);
        entry.Property(x => x.Version).OriginalValue = version;
        retro.UpdatedAt = clock.GetUtcNow();
        entry.Property(x => x.UpdatedAt).IsModified = true;
        retro.Changed();
        await db.SaveChangesAsync(ct);
    }

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] },
            statusCode: StatusCodes.Status422UnprocessableEntity, type: ProblemTypes.Validation);

    private static IResult Stale() =>
        Results.Problem("The retrospective was changed by someone else.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);

    private static Task<Retro?> ExistingAsync(WorkItemsDbContext db, Guid sprintId, CancellationToken ct) =>
        db.Retros.AsNoTracking().FirstOrDefaultAsync(x => x.SprintId == sprintId, ct);
}
