using Aictiq.Modules.Tenancy.Domain;
using Aictiq.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Aictiq.Modules.Tenancy.Access;

internal sealed class TeamDirectory(TenancyDbContext db) : ITeamDirectory
{
    public async Task<TeamSprintNotices?> GetSprintNoticesAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        var team = await db.Teams.AsNoTracking().FirstOrDefaultAsync(t => t.Id == teamId, cancellationToken);
        if (team is null) return null;
        var members = await db.TeamMembers.AsNoTracking().Where(m => m.TeamId == teamId)
            .OrderBy(m => m.AddedAt).Select(m => m.UserId).ToListAsync(cancellationToken);
        return new TeamSprintNotices(team.Id, team.ProjectId, team.Name, team.EstimationUnit == EstimationUnit.Points,
            team.SprintStartNotice, team.SprintEndingReminder, team.SprintCompletionSummary, members);
    }
}
