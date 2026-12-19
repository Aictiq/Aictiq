using Microsoft.EntityFrameworkCore;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.Tenancy;

/// <summary>
/// Who runs a team: its settings and roster, its board, and its sprints from creation to
/// completion. A project Admin runs every team (an organization Owner or Admin is one
/// implicitly); a team's lead runs theirs. Nobody else, so the rule lives here and the team,
/// board and sprint endpoints, the MCP tools and the SPA's <c>canManage</c> all ask it.
///
/// A lead still has to be someone who may write in the project. An organization Guest is
/// capped at project Guest, and an explicit project Guest stays read-only even when the
/// organization role would make them a Member of an organization-visible project: being
/// named lead must not be how a read-only person starts, re-dates or closes sprints.
/// </summary>
public static class TeamAuthority
{
    /// <summary>Whether the user may manage this team. False also when they cannot see the project.</summary>
    public static async Task<bool> CanManageAsync(TenancyDbContext db, IProjectAccess access, string? userId,
        Guid projectId, Guid teamId, CancellationToken ct) =>
        (await ManageableAsync(db, access, userId, projectId, [teamId], ct)).Contains(teamId);

    /// <summary>The teams of one project, out of <paramref name="teamIds"/>, the user may manage.</summary>
    public static async Task<IReadOnlySet<Guid>> ManageableAsync(TenancyDbContext db, IProjectAccess access, string? userId,
        Guid projectId, IReadOnlyCollection<Guid> teamIds, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(userId) || teamIds.Count == 0
            || await access.GetProjectRoleAsync(userId, projectId, ct) is not { } role || !role.Satisfies(ProjectRole.Member))
            return new HashSet<Guid>();
        if (role.Satisfies(ProjectRole.Admin)) return teamIds.ToHashSet();
        var ids = teamIds.ToArray();
        var led = await db.TeamMembers.AsNoTracking()
            .Where(m => ids.Contains(m.TeamId) && m.UserId == userId && m.IsLead
                && db.Teams.Any(t => t.Id == m.TeamId && t.ProjectId == projectId)
                && !db.ProjectMembers.Any(p => p.ProjectId == projectId && p.UserId == userId && p.Role == ProjectRole.Guest))
            .Select(m => m.TeamId).ToListAsync(ct);
        return led.ToHashSet();
    }
}
