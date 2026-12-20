using Aictiq.SharedKernel.Domain;
using Aictiq.Modules.WorkItems.Contracts;

namespace Aictiq.Modules.WorkItems.Domain;

/// <summary>
/// The stages a retrospective moves through, forward only. Setup comes before anyone writes:
/// the facilitator chooses the columns and whether cards are anonymous there.
/// </summary>
public enum RetroPhase : short { Setup = 0, Write = 1, Group = 2, Vote = 3, Discuss = 4, Done = 5 }

/// <summary>
/// One sprint's retrospective; a sprint has at most one (<c>ux_retros_sprint</c>), and it goes
/// with its sprint. Every setting a later phase needs is a column here from the start.
/// </summary>
/// <remarks>
/// Deliberately not <c>IAudited</c>, and its event is not an integration event: the audit log
/// records who wrote every row and the outbox feeds webhooks, and a retro's cards must not be
/// traceable to their authors through either. See <c>RetroReadModel</c> for what a viewer sees.
/// </remarks>
public sealed class Retro : TenantEntity
{
    /// <summary>The team's project when the retro was started; kept so a project purge can find it.</summary>
    public Guid ProjectId { get; init; }
    public Guid TeamId { get; init; }
    public Guid SprintId { get; init; }
    public required string FacilitatorId { get; set; }
    public RetroPhase Phase { get; set; } = RetroPhase.Setup;
    public bool IsAnonymous { get; set; }
    public short VotesPerPerson { get; set; } = 5;
    public short MaxVotesPerTarget { get; set; } = 3;
    public DateTimeOffset? TimerEndsAt { get; set; }
    public int? TimerSeconds { get; set; }
    public DateTimeOffset PhaseChangedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public required string CreatedBy { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public uint Version { get; private set; }

    public void Changed() => Raise(new RetroChanged(ProjectId, Id, TeamId, SprintId));
}
