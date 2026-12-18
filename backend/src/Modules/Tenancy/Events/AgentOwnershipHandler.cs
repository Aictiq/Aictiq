using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Aictiq.Modules.Tenancy.Contracts;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.Tenancy.Events;

/// <summary>
/// Hands an agent to somebody else when the person answerable for it leaves, or can no
/// longer answer for it.
///
/// An agent with no owner is the thing to avoid: it keeps acting, its token keeps working,
/// and nobody is accountable for either. So when a membership is removed, every agent that
/// person owned <em>in that organization</em> is reassigned to one of its Owners. The new
/// owner may be surprised to inherit it - which is the point, because the alternative is
/// that nobody is.
///
/// A demotion is the quieter version of the same problem. An owner moved below Member, or
/// below the agent's own role, would otherwise still be the person who may mint its tokens,
/// and may already hold one that lets them act with more than they now have. Those agents
/// go to an Owner too, and every token issued until then is revoked with the handover.
/// </summary>
/// <remarks>
/// Runs in Workers off the outbox, so it must tolerate replay. It does: the reassignment
/// names the previous owner in its WHERE clause, so a second delivery after the change has
/// landed matches nothing and changes nothing. It is deliberately not a check-then-write
/// - the check is the write. A demotion is judged against the role the person holds
/// <em>now</em>, not the one in the event, so replaying it after they have been promoted
/// back takes nothing away.
///
/// The pairing is why this handler lives in Tenancy rather than Identity: only Tenancy
/// knows which organization a user belonged to and who its Owners are, and only Identity
/// knows who owns an agent. Neither could do it alone, and the contract is the seam.
/// </remarks>
public sealed class AgentOwnershipHandler(
    TenancyDbContext db,
    AmbientCurrentTenant tenant,
    IAgentIdentities agents,
    ILogger<AgentOwnershipHandler> logger) : IDomainEventHandler<OrganizationMembershipChanged>
{
    public async Task HandleAsync(
        OrganizationMembershipChanged domainEvent, CancellationToken cancellationToken)
    {
        // A promotion never takes anything away, so there is nothing to look up.
        if (domainEvent.Role is { } newRole && newRole.Satisfies(domainEvent.PreviousRole))
        {
            return;
        }

        // Background work gets no tenant from a request, and without one the query filter
        // matches nothing - which would make this handler a silent no-op forever.
        using var scope = tenant.Use(domainEvent.OrganizationId);

        var members = await db.Members
            .AsNoTracking()
            .Select(m => new { m.UserId, m.Role })
            .ToDictionaryAsync(m => m.UserId, m => m.Role, cancellationToken);

        var here = await agents.GetAsync(members.Keys, cancellationToken);
        var owned = here.Values
            .Where(a => string.Equals(a.OwnerUserId, domainEvent.UserId, StringComparison.Ordinal))
            .Select(a => a.Id)
            .ToList();

        var departed = domainEvent.Role is null;
        if (!departed)
        {
            // Their role now, which may have changed again since; the event's only if they
            // have left in the meantime, when the removal will hand the rest over.
            var standing = members.TryGetValue(domainEvent.UserId, out var current)
                ? current
                : domainEvent.Role!.Value;
            owned = [.. owned.Where(id => !MembershipRules.MayOwnAgent(standing, members[id]))];
        }

        if (owned.Count == 0)
        {
            return;
        }

        // An Owner, because Owner is the role that cannot be left vacant - the last-owner
        // trigger guarantees there is one to hand these to - and the one no agent outranks.
        var newOwner = await db.Members
            .AsNoTracking()
            .Where(m => m.Role == OrgRole.Owner && m.UserId != domainEvent.UserId)
            .OrderBy(m => m.JoinedAt)
            .Select(m => m.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        if (newOwner is null)
        {
            // The organization itself is going away - a cascade, not a departure. Leaving
            // the agents pointing at the old owner is right: there is nobody to hand them to.
            logger.LogWarning(
                "No owner left in organization {OrganizationId} to inherit {Count} agent(s)",
                domainEvent.OrganizationId, owned.Count);
            return;
        }

        var reassigned = departed
            ? await agents.ReassignOwnerAsync(owned, domainEvent.UserId, newOwner, cancellationToken)
            : await agents.HandOverAsync(owned, domainEvent.UserId, newOwner, cancellationToken);

        if (reassigned > 0)
        {
            logger.LogInformation(
                "Reassigned {Count} agent(s) in organization {OrganizationId} from the {Reason} {PreviousOwner} to {NewOwner}",
                reassigned, domainEvent.OrganizationId, departed ? "departed" : "demoted",
                domainEvent.UserId, newOwner);
        }
    }
}
