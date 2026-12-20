using Aictiq.SharedKernel.Domain;

namespace Aictiq.Modules.WorkItems.Domain;

/// <summary>
/// A comment on one entry of a retro's discussion: a group or an ungrouped card, exactly one
/// (<c>ck_retro_comments_target</c>). Plain text. Written and deleted only while discussing:
/// the database refuses any other phase, Done included, and a grouped card or another retro's
/// target (<c>work.check_retro_discussion()</c>).
/// </summary>
/// <remarks>
/// Not an item comment (<see cref="Comment"/>): those raise <c>CommentAdded</c>, which reaches
/// webhooks with its author. The author is always stored, so they alone can delete it, and in an
/// anonymous retro never leaves the server, like a card's. Its id is a random (v4) UUID for the
/// same reason as a card's. Not <c>IAudited</c>, for the reason <see cref="Retro"/> gives.
/// </remarks>
public sealed class RetroComment : TenantEntity
{
    public const int MaxTextLength = 1000;
    /// <summary>The most comments one person writes on one retro, a guard against runaway clients rather than a rule of the meeting.</summary>
    public const int MaxPerAuthor = 200;
    /// <summary>The most comments one retro holds, for the same reason.</summary>
    public const int MaxPerRetro = 2000;

    private RetroComment() { }

    public Guid RetroId { get; private init; }
    /// <summary>The ungrouped card it is about; null when it is about a group.</summary>
    public Guid? CardId { get; private init; }
    /// <summary>The group it is about; null when it is about a card.</summary>
    public Guid? GroupId { get; private init; }
    public string AuthorId { get; private init; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; private init; }
    public uint Version { get; private set; }

    /// <param name="cardId">An ungrouped card of the retro, or null with <paramref name="groupId"/> set.</param>
    public static RetroComment Create(Retro retro, Guid? cardId, Guid? groupId, string authorId, string text, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), OrganizationId = retro.OrganizationId, RetroId = retro.Id, CardId = cardId, GroupId = groupId,
        AuthorId = authorId, Text = text, CreatedAt = now,
    };
}

/// <summary>
/// One person's emoji on one entry of a retro's discussion: a group or an ungrouped card,
/// exactly one (<c>ck_retro_reactions_target</c>), from <see cref="CommentReaction.AllowedEmoji"/>.
/// One row per person, target and emoji (<c>ux_retro_reactions_card</c>,
/// <c>ux_retro_reactions_group</c>). Same phase and target rules as <see cref="RetroComment"/>.
/// </summary>
/// <remarks>
/// Who reacted is stored, for "reacted by me" and to take it back, and in an anonymous retro
/// leaves the server only as a count. Random (v4) id; not <c>IAudited</c>, for the reason
/// <see cref="Retro"/> gives. Written as one insert-or-nothing on its unique index, never through
/// the change tracker.
/// </remarks>
public sealed class RetroReaction : TenantEntity
{
    public Guid RetroId { get; init; }
    public Guid? CardId { get; init; }
    public Guid? GroupId { get; init; }
    public required string UserId { get; init; }
    public required string Emoji { get; init; }

    /// <summary>
    /// A reaction with a random (v4) id: the base's time-ordered one would say when someone
    /// reacted. The endpoint inserts with <c>gen_random_uuid()</c> for the same reason.
    /// </summary>
    public static RetroReaction Create(Retro retro, Guid? cardId, Guid? groupId, string userId, string emoji) => new()
    {
        Id = Guid.NewGuid(), OrganizationId = retro.OrganizationId, RetroId = retro.Id, CardId = cardId, GroupId = groupId,
        UserId = userId, Emoji = emoji,
    };
}
