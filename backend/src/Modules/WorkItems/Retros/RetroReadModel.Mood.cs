using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.WorkItems.Domain;

namespace Aictiq.Modules.WorkItems.Retros;

/// <summary>
/// A retro's mood check as one viewer sees it. No score is in it, not even the viewer's own:
/// <paramref name="MyVoteCast"/> says only whether they have scored.
/// </summary>
/// <param name="Enabled">Whether the retro has a mood check.</param>
/// <param name="Open">Whether scores are taken now: the check is on and the retro is in Setup or Write.</param>
/// <param name="Voters">How many people have scored so far; 0 when the check is off.</param>
/// <param name="MinVoters">How many people must score for the results to show.</param>
/// <param name="Average">The team's average, once the check has closed with at least <paramref name="MinVoters"/> scores; null before.</param>
/// <param name="Distribution">How many people gave each score, 1 to 5 in that order, under the same rule as <paramref name="Average"/>.</param>
public sealed record RetroMoodView(bool Enabled, bool Open, int Voters, bool MyVoteCast, int MinVoters, double? Average,
    IReadOnlyList<int>? Distribution);

/// <summary>
/// The public result of a retro's mood check: how many scored, their average and how many gave
/// each score (1 to 5, in that order). Never a person's score.
/// </summary>
public sealed record RetroMoodResults(int Voters, double Average, IReadOnlyList<int> Distribution);

// The mood check. A score is one person's, and no response carries it, their own included: the
// viewer learns only whether they have scored. Scores leave the database only summed, and only
// once the check has closed (from Group on, when the database takes no more) and at least
// MinMoodVoters people scored, so nobody can tell a score from a total or watch the average move
// as a colleague scores.
public sealed partial class RetroReadModel
{
    /// <summary>The fewest scores whose result is shown: fewer would say too much about each one.</summary>
    public const int MinMoodVoters = 3;

    /// <param name="viewerId">Whose view this is; null for no person, who has scored nothing.</param>
    public async Task<RetroMoodView> MoodAsync(Retro retro, string? viewerId, CancellationToken ct)
    {
        if (!retro.MoodCheck) return new RetroMoodView(false, false, 0, false, MinMoodVoters, null, null);
        var scores = db.RetroMoods.AsNoTracking().Where(x => x.RetroId == retro.Id);
        var results = await MoodResultsAsync(retro, ct);
        // Counted in the database; the viewer's own row is only checked for, never read.
        var voters = results?.Voters ?? await scores.CountAsync(ct);
        var mine = viewerId is not null && await scores.AnyAsync(x => x.VoterId == viewerId, ct);
        return new RetroMoodView(true, MoodOpen(retro), voters, mine, MinMoodVoters, results?.Average, results?.Distribution);
    }

    /// <summary>
    /// The mood check's public result, for no viewer in particular (a summary of the retro uses
    /// it too): null while the check is off or still open, and when fewer than
    /// <see cref="MinMoodVoters"/> people scored. Aggregated in the database in one query, so no
    /// row naming a voter is read.
    /// </summary>
    public async Task<RetroMoodResults?> MoodResultsAsync(Retro retro, CancellationToken ct)
    {
        if (!retro.MoodCheck || MoodOpen(retro)) return null;
        var totals = await db.RetroMoods.AsNoTracking().Where(x => x.RetroId == retro.Id).GroupBy(_ => 1).Select(g => new
        {
            Voters = g.Count(),
            Average = g.Average(x => (double)x.Score),
            One = g.Count(x => x.Score == 1),
            Two = g.Count(x => x.Score == 2),
            Three = g.Count(x => x.Score == 3),
            Four = g.Count(x => x.Score == 4),
            Five = g.Count(x => x.Score == 5),
        }).SingleOrDefaultAsync(ct);
        if (totals is null || totals.Voters < MinMoodVoters) return null;
        return new RetroMoodResults(totals.Voters, Math.Round(totals.Average, 2, MidpointRounding.AwayFromZero),
            [totals.One, totals.Two, totals.Three, totals.Four, totals.Five]);
    }

    /// <summary>Whether the retro takes scores now, as <c>work.check_retro_mood()</c> decides it.</summary>
    internal static bool MoodOpen(Retro retro) => retro.MoodCheck && retro.Phase <= RetroPhase.Write;
}
