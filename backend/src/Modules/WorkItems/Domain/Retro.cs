using Aictiq.SharedKernel.Contracts;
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
/// Deliberately not <c>IAudited</c>, and <see cref="RetroChanged"/> is not an integration event:
/// the audit log records who wrote every row and the outbox feeds webhooks, and a retro's cards
/// must not be traceable to their authors through either. See <c>RetroReadModel</c> for what a
/// viewer sees. The one integration event a retro raises is <see cref="RetroSummaryRequested"/>,
/// once it is done, and it carries ids only: the facilitator's, never a card's or its author's.
/// </remarks>
public sealed class Retro : TenantEntity
{
    /// <summary>The shortest and longest countdown, as <c>ck_retros_timer</c> allows.</summary>
    public const int MinTimerSeconds = 30;
    public const int MaxTimerSeconds = 3600;
    /// <summary>The range of <see cref="VotesPerPerson"/>, as <c>ck_retros_votes_per_person</c> allows.</summary>
    public const int MinVotesPerPerson = 1;
    public const int MaxVotesPerPerson = 20;

    /// <summary>The team's project when the retro was started; kept so a project purge can find it.</summary>
    public Guid ProjectId { get; init; }
    public Guid TeamId { get; init; }
    public Guid SprintId { get; init; }
    public required string FacilitatorId { get; set; }
    public RetroPhase Phase { get; set; } = RetroPhase.Setup;
    public bool IsAnonymous { get; set; }
    /// <summary>While writing, each person sees only their own cards (and a count of everyone's); on by default.</summary>
    public bool HideCardsWhileWriting { get; set; } = true;
    /// <summary>
    /// Whether the retro opens with a mood check: each person scores the sprint 1 to 5 in Setup
    /// or Write (<see cref="RetroMood"/>). Off by default.
    /// </summary>
    public bool MoodCheck { get; set; }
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

    /// <summary>
    /// Asks for the done retro's summary to be published: its wiki page written (or rewritten),
    /// and with <paramref name="postToChat"/> a message to the shared chat channels. Saved with
    /// the change that asks for it, in the same transaction.
    /// </summary>
    /// <param name="actorId">The facilitator: the wiki revision names them, as it would anyone who edits a page.</param>
    public void SummaryRequested(string actorId, bool postToChat) =>
        Raise(new RetroSummaryRequested(OrganizationId, ProjectId, Id, TeamId, SprintId, actorId, postToChat));
}

/// <summary>
/// The phase rule every move follows: forward only, skipping allowed, and nothing after Done.
/// Both phases are defined ones; the endpoint refuses an unknown phase before asking.
/// </summary>
public static class RetroPhases
{
    public static bool CanMove(RetroPhase from, RetroPhase to) => from != RetroPhase.Done && to > from;
}

/// <summary>
/// One column of a retro's board. A retro's columns are its own copies, made from a template
/// when it starts, so a later change to a template never reaches a retro. The database keeps
/// every retro at 2 to 6 of them (<c>work.ensure_retro_column_count()</c>).
/// </summary>
public sealed class RetroColumn : TenantEntity
{
    public const int MaxNameLength = 60;
    public const int MinPerRetro = 2;
    public const int MaxPerRetro = 6;

    public Guid RetroId { get; init; }
    public required string Name { get; set; }
    public int Position { get; set; }
}

/// <summary>
/// One person's card on a retro board. The author is always stored, so they alone can edit it
/// while writing, and never leaves the server for an anonymous retro: what anyone sees of a
/// card is <c>RetroReadModel</c>'s decision.
/// </summary>
/// <remarks>
/// Its id is a random (v4) UUID, unlike every other row: a v7 id carries its creation time,
/// which would help match an anonymous card to whoever was typing at that moment. Not
/// <c>IAudited</c>, for the reason <see cref="Retro"/> gives.
/// </remarks>
public sealed class RetroCard : TenantEntity
{
    public const int MaxTextLength = 500;
    /// <summary>The most cards one person writes on one retro.</summary>
    public const int MaxPerAuthor = 50;
    /// <summary>The most cards one retro holds.</summary>
    public const int MaxPerRetro = 500;

    private RetroCard() { }

    public Guid RetroId { get; private init; }
    public Guid ColumnId { get; set; }
    /// <summary>
    /// The group the card was put in while grouping; null when it stands alone. Always a group
    /// of the card's own column: the database's key is on (group_id, column_id).
    /// </summary>
    public Guid? GroupId { get; private set; }
    public string AuthorId { get; private init; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; private init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public uint Version { get; private set; }

    public static RetroCard Create(Retro retro, Guid columnId, string authorId, string text, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), OrganizationId = retro.OrganizationId, RetroId = retro.Id, ColumnId = columnId,
        AuthorId = authorId, Text = text, CreatedAt = now, UpdatedAt = now,
    };
}

/// <summary>
/// Cards of one column put together while grouping, under a title anyone taking part can edit.
/// Neither who grouped the cards nor who titled them is kept. A group holds two or more cards:
/// taking one out of a group of two dissolves it.
/// </summary>
/// <remarks>
/// Its cards point to it through (group_id, column_id), and deleting it frees them
/// (<c>ON DELETE SET NULL (group_id)</c>), so the database keeps every group within one column
/// and never deletes a card with its group. Not <c>IAudited</c>, for the reason
/// <see cref="Retro"/> gives.
/// </remarks>
public sealed class RetroGroup : TenantEntity
{
    public const int MaxTitleLength = 120;

    public Guid RetroId { get; init; }
    public Guid ColumnId { get; init; }
    public string Title { get; set; } = "";
    public uint Version { get; private set; }
}

/// <summary>
/// One person's dots on one ungrouped card or one group, while voting. Exactly one target is
/// set. The database keeps every vote within the retro's limits (<c>work.check_retro_vote()</c>):
/// only in the Vote phase, at most <see cref="Retro.MaxVotesPerTarget"/> on one target and
/// <see cref="Retro.VotesPerPerson"/> in all.
/// </summary>
/// <remarks>
/// Who voted for what never leaves the server: <c>RetroReadModel</c> returns the viewer's own
/// counts and, from Discuss on, totals. Written by the vote endpoint as one upsert, never through
/// the change tracker. Not <c>IAudited</c>, for the reason <see cref="Retro"/> gives.
/// </remarks>
public sealed class RetroVote : TenantEntity
{
    public Guid RetroId { get; init; }
    public required string VoterId { get; init; }
    public Guid? CardId { get; init; }
    public Guid? GroupId { get; init; }
    public short Count { get; set; }
}

/// <summary>
/// A retro's action: a work item the facilitator made from a card or a group while discussing,
/// linked back to what it came from. The item is a real one, in the team's backlog, and lives
/// on its own: deleting it deletes this link (<c>ON DELETE CASCADE</c>), removing the link
/// leaves the item.
/// </summary>
/// <remarks>
/// Who wrote the card is not copied anywhere: the item names the facilitator as its creator,
/// and its description holds the card's text and a link back to the retro. Not <c>IAudited</c>,
/// for the reason <see cref="Retro"/> gives.
/// </remarks>
public sealed class RetroAction : TenantEntity
{
    public Guid RetroId { get; init; }
    public Guid ItemId { get; init; }
    /// <summary>The card it was made from; null when made from a group.</summary>
    public Guid? CardId { get; init; }
    /// <summary>The group it was made from; null when made from a card.</summary>
    public Guid? GroupId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public required string CreatedBy { get; init; }
}

/// <summary>
/// A built-in set of columns a retro can start from. A team's or a project's own templates are
/// rows (<see cref="RetroTemplate"/>).
/// </summary>
public sealed record BuiltInRetroTemplate(string Key, string Name, IReadOnlyList<string> Columns);

/// <summary>The built-in templates. They live in code: a retro copies the columns when it starts.</summary>
public static class BuiltInRetroTemplates
{
    public const string DefaultKey = "went-well";

    public static IReadOnlyList<BuiltInRetroTemplate> All { get; } =
    [
        new(DefaultKey, "Went well / To improve / Actions", ["Went well", "To improve", "Actions"]),
        new("start-stop-continue", "Start / Stop / Continue", ["Start", "Stop", "Continue"]),
        new("mad-sad-glad", "Mad / Sad / Glad", ["Mad", "Sad", "Glad"]),
        new("four-ls", "4Ls", ["Liked", "Learned", "Lacked", "Longed for"]),
    ];

    /// <summary>The template with this key; a missing key means the default, an unknown one null.</summary>
    public static BuiltInRetroTemplate? Find(string? key) =>
        string.IsNullOrWhiteSpace(key) ? All[0] : All.FirstOrDefault(x => x.Key == key.Trim());
}
