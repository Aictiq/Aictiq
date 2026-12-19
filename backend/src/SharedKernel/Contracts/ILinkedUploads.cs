using Microsoft.AspNetCore.Http;

namespace Aictiq.SharedKernel.Contracts;

/// <summary>What a body's upload links may become: the caller's pending uploads to commit after the save, or why the save must not happen.</summary>
/// <param name="ToCommit">The caller's pending uploads in the project that the body links to.</param>
/// <param name="Problem">A link the caller added that no save can keep: another person's upload, another project's, or none at all.</param>
/// <param name="OverPlan">The allowance that has no room for <paramref name="ToCommit"/>.</param>
public sealed record LinkedUploads(IReadOnlyList<Guid> ToCommit, string? Problem = null, PlanLimitDecision? OverPlan = null)
{
    public static readonly LinkedUploads None = new([]);

    public bool Refused => Problem is not null || OverPlan is not null;

    /// <summary>The REST answer to a refused body, keyed on the request's Markdown field.</summary>
    public IResult? Refusal(string field) => this switch
    {
        { Problem: { } problem } => Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [problem] },
            statusCode: StatusCodes.Status422UnprocessableEntity),
        { OverPlan: { } plan } => Results.Problem(plan.Reason, title: "Plan limit reached.", type: ProblemTypes.PlanLimit,
            statusCode: StatusCodes.Status402PaymentRequired,
            extensions: new Dictionary<string, object?> { ["limit"] = plan.Limit, ["upgradeUrl"] = plan.UpgradeUrl }),
        _ => null,
    };

    /// <summary>The same refusal in words, for an MCP tool.</summary>
    public string? RefusalMessage => Problem ?? (OverPlan is { } plan ? plan.Reason ?? "The organization's storage allowance is used up." : null);
}

/// <summary>The owner a body's uploads are committed to: exactly one of the three.</summary>
public sealed record LinkedUploadOwner(Guid? ItemId = null, Guid? CommentId = null, Guid? PageId = null);

/// <summary>
/// Keeps the files a saved body shows. An upload is pending until something commits it, and
/// the sweeper deletes it an hour later; a person's editor commits what it pasted, but an
/// agent that pastes the Markdown <c>aictiq attachment upload</c> printed often does not, and
/// its images broke an hour after posting. So every comment, item description and wiki page
/// save commits the caller's pending uploads its body links to, under the rules an explicit
/// commit has: the same project, the caller's own upload, room in the allowance. Implemented
/// by WorkItems, which owns attachments; asked by Wiki too.
/// </summary>
public interface ILinkedUploads
{
    /// <summary>
    /// Before the save: which linked uploads to commit, or why the body must be refused. Only
    /// links that <paramref name="previousMarkdown"/> did not have can refuse it, so an old
    /// broken link never blocks an unrelated edit.
    /// </summary>
    Task<LinkedUploads> CheckAsync(Guid projectId, string userId, string markdown, string? previousMarkdown,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// After the save: commits <paramref name="uploads"/> to <paramref name="owner"/>. Returns
    /// a sentence for each one that could not be committed after all (an allowance used up by
    /// a concurrent upload in between), for the response to carry; never silent.
    /// </summary>
    Task<IReadOnlyList<string>> CommitAsync(LinkedUploads uploads, string userId, LinkedUploadOwner owner,
        CancellationToken cancellationToken = default);
}

/// <summary>No WorkItems module means no attachments, so a body links to nothing to keep.</summary>
public sealed class NullLinkedUploads : ILinkedUploads
{
    public Task<LinkedUploads> CheckAsync(Guid projectId, string userId, string markdown, string? previousMarkdown,
        CancellationToken cancellationToken = default) => Task.FromResult(LinkedUploads.None);

    public Task<IReadOnlyList<string>> CommitAsync(LinkedUploads uploads, string userId, LinkedUploadOwner owner,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
}
