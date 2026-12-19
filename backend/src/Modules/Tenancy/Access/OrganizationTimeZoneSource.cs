using Microsoft.EntityFrameworkCore;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.Tenancy.Access;

internal sealed class OrganizationTimeZoneSource(TenancyDbContext db, ICurrentTenant tenant) : IOrganizationTimeZoneSource
{
    public async Task<IReadOnlyList<OrganizationTimeZone>> ListAsync(CancellationToken cancellationToken = default) =>
        await db.Organizations.AsNoTracking()
            .OrderBy(org => org.Id).Select(org => new OrganizationTimeZone(org.Id, org.Settings.TimeZone))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, string>> ListTeamTimeZonesAsync(Guid organizationId,
        CancellationToken cancellationToken = default)
    {
        // Teams are tenant rows: the read runs as the organization it asks about.
        using var scope = tenant is AmbientCurrentTenant ambient ? ambient.Use(organizationId) : null;
        return await db.Teams.AsNoTracking()
            .Where(team => team.OrganizationId == organizationId && team.TimeZone != null && team.TimeZone != "")
            .ToDictionaryAsync(team => team.Id, team => team.TimeZone!, cancellationToken);
    }
}
