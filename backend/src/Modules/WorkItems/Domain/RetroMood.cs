using Aictiq.SharedKernel.Domain;

namespace Aictiq.Modules.WorkItems.Domain;

/// <summary>
/// One person's mood score for the sprint, 1 to 5, in a retro with <see cref="Retro.MoodCheck"/>
/// on. One row per person (<c>ux_retro_moods_voter</c>), changed in place when they score again.
/// The database takes scores only while the mood check is open, in Setup or Write
/// (<c>work.check_retro_mood()</c>).
/// </summary>
/// <remarks>
/// A person's score never leaves the server, not even to them: a response says whether they have
/// scored, and only aggregates otherwise. So the row has no timestamps, and its id is a random (v4)
/// UUID, like a card's: a v7 id would say when someone scored. Written as one upsert on
/// <c>(organization_id, retro_id, voter_id)</c>, never through the change tracker. Not
/// <c>IAudited</c>, for the reason <see cref="Retro"/> gives.
/// </remarks>
public sealed class RetroMood : TenantEntity
{
    public const short MinScore = 1;
    public const short MaxScore = 5;

    public Guid RetroId { get; init; }
    public required string VoterId { get; init; }
    public short Score { get; set; }

    /// <summary>A score with a random (v4) id; never the inherited time-ordered one, which would say when someone scored.</summary>
    public static RetroMood Create(Retro retro, string voterId, short score) => new()
    {
        Id = Guid.NewGuid(), OrganizationId = retro.OrganizationId, RetroId = retro.Id, VoterId = voterId, Score = score,
    };
}
