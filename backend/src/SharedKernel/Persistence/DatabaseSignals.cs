namespace Aictiq.SharedKernel.Persistence;

/// <summary>
/// Messages a trigger raises with <c>RAISE EXCEPTION ... USING ERRCODE = 'P0001'</c> to
/// name an invariant the database refused to break.
///
/// <c>P0001</c> (raise_exception) is the same SQLSTATE for every such raise, so the
/// message text is what distinguishes them. Both sides - the migration that writes the
/// trigger and the handler that turns the failure into a status code - read the name
/// from here, so a rename cannot leave one of them behind.
/// </summary>
public static class DatabaseSignals
{
    /// <summary>tenancy.ensure_org_has_owner(): the last Owner would have disappeared.</summary>
    public const string LastOwner = "last_owner";

    /// <summary>work.ensure_retro_column_count(): a retro would have had fewer than 2 or more than 6 columns.</summary>
    public const string RetroColumnCount = "retro_column_count";

    /// <summary>
    /// work.check_retro_vote(): the retro is not in its Vote phase (or not this organization's).
    /// work.check_retro_discussion(): a comment or reaction written outside Discuss (or on a retro
    /// that is not this organization's), or one deleted outside Discuss while its retro still exists.
    /// </summary>
    public const string RetroPhase = "retro_phase";

    /// <summary>work.check_retro_vote(): more votes on one target, or in all, than the retro allows.</summary>
    public const string RetroVoteLimit = "retro_vote_limit";

    /// <summary>work.check_retro_vote(): the target is a grouped card, or not this retro's.</summary>
    public const string RetroVoteTarget = "retro_vote_target";

    /// <summary>
    /// work.check_retro_mood(): the retro takes no mood scores now - its mood check is off, it is
    /// past the Write phase, or it is not this organization's.
    /// </summary>
    public const string RetroMoodClosed = "retro_mood_closed";

    /// <summary>
    /// work.check_retro_discussion(): a comment or reaction on a grouped card, or on a card or
    /// group of another retro.
    /// </summary>
    public const string RetroDiscussionTarget = "retro_discussion_target";
}
