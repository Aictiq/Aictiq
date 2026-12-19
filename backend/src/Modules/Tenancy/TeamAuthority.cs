using Microsoft.EntityFrameworkCore;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.Tenancy;

/// <summary>
/// Who runs a team: its settings and roster, its board, and its sprints from creation to
/// completion. A project Admin runs every team (an organization Owner or Admin is one
/// implicitly); a team's lead runs theirs. Nobody else, so the rule lives here and the team,
/// board and sprint endpoints, the MCP tools, the Jira import and the SPA's <c>canManage</c>
/// all ask it.
///
/// A lead still has to be someone who may write in the project. An organization Guest is
/// capped at project Guest, and an explicit project Guest stays read-only even when the
/// organization role would make them a Member of an organization-visible project: being
/// named lead must not be how a read-only person starts, re-dates or closes sprints.
///
/// An agent acts for its owner. It is judged by what its owner may do with the team, and it
/// must itself be able to write in the project; its own lead flag grants nothing. So a lead's
/// agent runs the lead's sprints, and a Member's agent named lead does not.
/// </summary>
public static class TeamAuthority
{
    /// <summary>Whether the user may manage this team. False also when they cannot see the project.</summary>
    public static async Task<bool> CanManageAsync(TenancyDbContext db, IProjectAccess access, IAgentIdentities agents,
        string? userId, Guid projectId, Guid teamId, CancellationToken ct) =>
        (await ManageableAsync(db, access, agents, userId, projectId, [teamId], ct)).Contains(teamId);

    /// <summary>The teams of one project, out of <paramref name="teamIds"/>, the user may manage.</summary>
    public static async Task<IReadOnlySet<Guid>> ManageableAsync(TenancyDbContext db, IProjectAccess access, IAgentIdentities agents,
        string? userId, Guid projectId, IReadOnlyCollection<Guid> teamIds, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(userId) || teamIds.Count == 0) return new HashSet<Guid>();
        if (await agents.FindAsync(userId, ct) is not { } agent) return await PersonManagesAsync(db, access, userId, projectId, teamIds, ct);
        if (!agent.IsActive || !await MayWriteAsync(db, access, userId, projectId, ct)) return new HashSet<Guid>();
        return await PersonManagesAsync(db, access, agent.OwnerUserId, projectId, teamIds, ct);
    }

    /// <summary>
    /// Whether this person may be a team's lead: someone who may write in the project. The
    /// roster refuses to name anyone else lead, since the flag would give them nothing.
    /// </summary>
    public static async Task<bool> MayLeadAsync(TenancyDbContext db, IProjectAccess access, string userId, Guid projectId, CancellationToken ct) =>
        await MayWriteAsync(db, access, userId, projectId, ct);

    private static async Task<IReadOnlySet<Guid>> PersonManagesAsync(TenancyDbContext db, IProjectAccess access, string userId,
        Guid projectId, IReadOnlyCollection<Guid> teamIds, CancellationToken ct)
    {
        if (await access.GetProjectRoleAsync(userId, projectId, ct) is ProjectRole.Admin) return teamIds.ToHashSet();
        if (!await MayWriteAsync(db, access, userId, projectId, ct)) return new HashSet<Guid>();
        var ids = teamIds.ToArray();
        var led = await db.TeamMembers.AsNoTracking()
            .Where(m => ids.Contains(m.TeamId) && m.UserId == userId && m.IsLead && db.Teams.Any(t => t.Id == m.TeamId && t.ProjectId == projectId))
            .Select(m => m.TeamId).ToListAsync(ct);
        return led.ToHashSet();
    }

    /// <summary>At least a project Member, and not held to Guest by an explicit project membership.</summary>
    private static async Task<bool> MayWriteAsync(TenancyDbContext db, IProjectAccess access, string userId, Guid projectId, CancellationToken ct) =>
        await access.GetProjectRoleAsync(userId, projectId, ct) is { } role && role.Satisfies(ProjectRole.Member)
        && (role == ProjectRole.Admin
            || !await db.ProjectMembers.AsNoTracking().AnyAsync(p => p.ProjectId == projectId && p.UserId == userId && p.Role == ProjectRole.Guest, ct));
}
