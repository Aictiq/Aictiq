using Aictiq.SharedKernel.Domain;

namespace Aictiq.Modules.WorkItems.Domain;

/// <summary>
/// A set of columns and vote limits a team or a whole project keeps for its retros, beside the
/// built-in ones (<see cref="BuiltInRetroTemplates"/>). A retro started from it copies them, so
/// changing or deleting a template never reaches a retro.
/// </summary>
/// <remarks>
/// <para>The database holds every rule a retro's own columns and limits follow: 2 to 6 columns
/// (<c>ck_retro_templates_columns</c>), each 1 to 60 characters once trimmed and no two alike
/// ignoring case (<c>work.retro_column_names_ok(text[])</c>), and the vote limits of
/// <c>ck_retros_votes_per_person</c> and <c>ck_retros_max_votes_per_target</c>. A name is unique
/// within its scope ignoring case (<c>ux_retro_templates_scope_name</c>, team and project scope
/// apart: a team template may share a project template's name).</para>
/// <para>It holds no card and names nobody but its creator, so unlike the other retro rows
/// nothing in it needs hiding. Not <c>IAudited</c> all the same, like every retro row.</para>
/// </remarks>
public sealed class RetroTemplate : TenantEntity
{
    public const int MaxNameLength = 80;
    /// <summary>The vote limits of a template that names none, and of every built-in one: a new retro's own defaults.</summary>
    public const short DefaultVotesPerPerson = 5;
    public const short DefaultMaxVotesPerTarget = 3;

    public Guid ProjectId { get; init; }
    /// <summary>The team it belongs to; null for one every team of the project may use.</summary>
    public Guid? TeamId { get; init; }
    public required string Name { get; set; }
    /// <summary>The column names, in order: <see cref="RetroColumn.MinPerRetro"/> to <see cref="RetroColumn.MaxPerRetro"/> of them.</summary>
    public string[] Columns { get; set; } = [];
    public short VotesPerPerson { get; set; } = DefaultVotesPerPerson;
    public short MaxVotesPerTarget { get; set; } = DefaultMaxVotesPerTarget;
    public required string CreatedBy { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public uint Version { get; private set; }
}
