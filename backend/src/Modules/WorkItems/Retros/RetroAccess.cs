using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems.Retros;

/// <summary>Why a viewer may not change a retro right now; <see cref="None"/> when they may.</summary>
public enum RetroReadOnlyReason { None, Archived, OrgReadOnly, Done }

/// <summary>What the viewer may do on a retro, so a client drives its controls from the server's rules.</summary>
public sealed record RetroViewerView(bool CanParticipate, bool IsFacilitator, bool CanHandOff, RetroReadOnlyReason ReadOnlyReason);

/// <summary>A retro the caller can see, with their effective role on its project.</summary>
public sealed record VisibleRetro(Retro Retro, ProjectRole Role);

/// <summary>
/// The one place that resolves a retro and decides who may do what with it. Every write
/// refuses in the same order: not visible 404, role too low 403, archived project or
/// read-only organization 409, then the phase rules of the write itself.
/// </summary>
/// <remarks>
/// Seeing a retro is seeing its project (<see cref="IProjectAccess.GetProjectRoleAsync"/>),
/// the rule sprints follow. Taking part (starting one, writing cards, grouping, voting) needs
/// a project Member, as creating an item does. Running it (phase, timer, columns, settings,
/// actions) is the facilitator's. Handing the facilitator role on is the facilitator's or a
/// team manager's (<see cref="TeamAuthority"/>), so a retro does not stall while its
/// facilitator is away.
/// </remarks>
public sealed class RetroAccess(WorkItemsDbContext db, TenancyDbContext tenancy, IProjectAccess projects, ICurrentUser user,
    IAgentIdentities agents, IOrganizationBillingState billing, ICurrentTenant tenant)
{
    /// <summary>The retro, when it exists and the caller can see its project; null answers 404.</summary>
    public async Task<VisibleRetro?> FindAsync(Guid retroId, bool track, CancellationToken ct)
    {
        var retro = await (track ? db.Retros : db.Retros.AsNoTracking()).FirstOrDefaultAsync(x => x.Id == retroId, ct);
        if (retro is null) return null;
        return await RoleAsync(retro.ProjectId, ct) is { } role ? new VisibleRetro(retro, role) : null;
    }

    /// <summary>
    /// <see cref="FindAsync"/>, tracked, under a share lock on the retro row that lasts until the
    /// caller's transaction ends. A write that must happen in the right phase (a card, a group)
    /// checks the phase after this: a phase change updates the row, so it waits for every
    /// share lock, and no card lands in a phase that does not allow it.
    /// </summary>
    public Task<VisibleRetro?> FindLockedAsync(Guid retroId, CancellationToken ct) => FindLockedAsync(retroId, exclusive: false, ct);

    /// <inheritdoc cref="FindLockedAsync(Guid, CancellationToken)"/>
    /// <param name="exclusive">
    /// Take <c>FOR NO KEY UPDATE</c> instead, which queues writes to the same retro one behind
    /// the other. Votes need it: the vote trigger takes that lock itself, and a share lock taken
    /// first would deadlock two voters upgrading it.
    /// </param>
    public async Task<VisibleRetro?> FindLockedAsync(Guid retroId, bool exclusive, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A retro lock lasts only as long as its transaction: open one first.");
        if (exclusive)
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM work.retros WHERE id = {retroId} AND organization_id = {tenant.OrganizationId} FOR NO KEY UPDATE", ct);
        else
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM work.retros WHERE id = {retroId} AND organization_id = {tenant.OrganizationId} FOR SHARE", ct);
        return await FindAsync(retroId, track: true, ct);
    }

    /// <summary>The caller's effective role on a project; null means they cannot see it.</summary>
    public async Task<ProjectRole?> RoleAsync(Guid projectId, CancellationToken ct) =>
        user.UserId is { } userId ? await projects.GetProjectRoleAsync(userId, projectId, ct) : null;

    /// <summary>403 below project Member, then 409 for an archived project or a read-only organization.</summary>
    public async Task<IResult?> ParticipateRefusalAsync(HttpContext http, Guid projectId, ProjectRole role, CancellationToken ct)
    {
        if (!role.Satisfies(ProjectRole.Member))
            return Forbidden("Only project members can take part in a retrospective.");
        return await SprintEndpoints.WriteRefusalAsync(http, tenancy, projectId, ct);
    }

    /// <summary>
    /// Starting a retro: a person who can take part. An agent gets 403, since whoever starts a
    /// retro becomes its facilitator, and that is a meeting role (see <see cref="MayFacilitateAsync"/>).
    /// </summary>
    public async Task<IResult?> StartRefusalAsync(HttpContext http, Guid projectId, ProjectRole role, CancellationToken ct)
    {
        if (user.IsAgent || (user.UserId is { } userId && await agents.FindAsync(userId, ct) is not null))
            return Forbidden("An agent cannot start a retrospective: whoever starts one facilitates it.");
        return await ParticipateRefusalAsync(http, projectId, role, ct);
    }

    /// <summary>The facilitator's controls: 403 for anyone else, then 409 when the project is read-only.</summary>
    public async Task<IResult?> FacilitateRefusalAsync(HttpContext http, VisibleRetro visible, CancellationToken ct)
    {
        if (!visible.Role.Satisfies(ProjectRole.Member) || visible.Retro.FacilitatorId != user.UserId)
            return Forbidden("Only the retrospective's facilitator can do this.");
        return await SprintEndpoints.WriteRefusalAsync(http, tenancy, visible.Retro.ProjectId, ct);
    }

    /// <summary>Handing the facilitator role on: the facilitator or a team manager, in any phase, in a writable project.</summary>
    public async Task<IResult?> HandOffRefusalAsync(HttpContext http, VisibleRetro visible, CancellationToken ct)
    {
        if (!visible.Role.Satisfies(ProjectRole.Member) || !await MayHandOffAsync(visible.Retro, ct))
            return Forbidden("Only the facilitator or a project admin or team lead can hand the facilitator role on.");
        return await SprintEndpoints.WriteRefusalAsync(http, tenancy, visible.Retro.ProjectId, ct);
    }

    /// <summary>
    /// The phase check that follows the access checks: 409 <c>retro-done</c> once the retro is
    /// done, then 409 <c>retro-phase</c> when this write is not allowed in the current phase.
    /// </summary>
    public static IResult? PhaseRefusal(Retro retro, bool allowedNow, string detail)
    {
        if (retro.Phase == RetroPhase.Done)
            return Results.Problem(title: "The retrospective is done.", detail: "A finished retrospective keeps what it recorded.",
                type: ProblemTypes.RetroDone, statusCode: StatusCodes.Status409Conflict);
        return allowedNow ? null : Results.Problem(title: "Not in this phase.", detail: detail,
            type: ProblemTypes.RetroPhase, statusCode: StatusCodes.Status409Conflict);
    }

    /// <summary>
    /// Whether this person may become the facilitator: someone who can take part (a project
    /// Member or above) and a person, not an agent, since running a retro is a meeting role.
    /// </summary>
    public async Task<bool> MayFacilitateAsync(string userId, Guid projectId, CancellationToken ct) =>
        await projects.GetProjectRoleAsync(userId, projectId, ct) is { } role && role.Satisfies(ProjectRole.Member)
        && await agents.FindAsync(userId, ct) is null;

    /// <summary>The viewer's capabilities, as the board reports them. A null viewer (no person) may do nothing.</summary>
    public async Task<RetroViewerView> ViewerAsync(Retro retro, string? viewerId, CancellationToken ct)
    {
        var reason = await ReadOnlyReasonAsync(retro, ct);
        if (viewerId is null || await projects.GetProjectRoleAsync(viewerId, retro.ProjectId, ct) is not { } role)
            return new RetroViewerView(false, false, false, reason);
        var member = role.Satisfies(ProjectRole.Member);
        var isFacilitator = retro.FacilitatorId == viewerId;
        var writable = reason is RetroReadOnlyReason.None or RetroReadOnlyReason.Done;
        var canHandOff = member && writable && (isFacilitator || await CanManageTeamAsync(viewerId, retro, ct));
        return new RetroViewerView(member && reason == RetroReadOnlyReason.None, isFacilitator, canHandOff, reason);
    }

    private async Task<RetroReadOnlyReason> ReadOnlyReasonAsync(Retro retro, CancellationToken ct)
    {
        if (await tenancy.Projects.AsNoTracking().AnyAsync(x => x.Id == retro.ProjectId && x.ArchivedAt != null, ct)) return RetroReadOnlyReason.Archived;
        if (await billing.IsReadOnlyAsync(retro.OrganizationId, ct)) return RetroReadOnlyReason.OrgReadOnly;
        return retro.Phase == RetroPhase.Done ? RetroReadOnlyReason.Done : RetroReadOnlyReason.None;
    }

    private async Task<bool> MayHandOffAsync(Retro retro, CancellationToken ct) =>
        retro.FacilitatorId == user.UserId || await CanManageTeamAsync(user.UserId, retro, ct);

    private Task<bool> CanManageTeamAsync(string? userId, Retro retro, CancellationToken ct) =>
        TeamAuthority.CanManageAsync(tenancy, projects, agents, userId, retro.ProjectId, retro.TeamId, ct);

    private static IResult Forbidden(string detail) => Results.Problem(title: "Insufficient permissions.", detail: detail,
        type: ProblemTypes.InsufficientRole, statusCode: StatusCodes.Status403Forbidden);
}
