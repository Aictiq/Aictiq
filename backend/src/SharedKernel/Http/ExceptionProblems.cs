using Aictiq.SharedKernel.Persistence;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aictiq.SharedKernel.Http;

/// <summary>
/// What an exception that escaped a handler means to the caller: a status, a title and a
/// problem type. The REST exception handler answers with it, and MCP tools that run a REST
/// handler use it, so a race (a stale version, a unique or overlap violation) is the same
/// conflict through either door.
/// </summary>
public static class ExceptionProblems
{
    public static (int Status, string Title, string? Type) Classify(Exception exception) => exception switch
    {
        // Malformed requests (bad JSON, missing required parameters) are client
        // errors, not server faults - keep their status and don't log them as errors.
        BadHttpRequestException badRequest =>
            (badRequest.StatusCode, "Malformed request.", ProblemTypes.Validation),

        // A tenant-scoped write with no organization in scope is a programming error,
        // never something a client can cause - so it stays a 500 and gets logged, but
        // with a title that names the actual fault instead of "unexpected".
        TenantMissingException =>
            (StatusCodes.Status500InternalServerError, "Tenant context was not established.", (string?)null),

        // The database refused a write that would have left an organization with no
        // Owner. It is the database's refusal and not the endpoint's because two
        // Owners demoting each other at the same instant each pass every check the
        // application can make - neither can see the other's uncommitted work.
        DbUpdateException
        {
            InnerException: PostgresException
            {
                SqlState: PostgresErrorCodes.RaiseException,
                MessageText: DatabaseSignals.LastOwner
            }
        } =>
            (StatusCodes.Status409Conflict,
             "An organization must always have at least one owner.", ProblemTypes.LastOwner),

        // A retro's column count (2 to 6) is checked by a deferred trigger, so the refusal
        // arrives at commit: raw from the commit, or wrapped when a statement raised it.
        DbUpdateException
        {
            InnerException: PostgresException
            {
                SqlState: PostgresErrorCodes.RaiseException,
                MessageText: DatabaseSignals.RetroColumnCount
            }
        }
            or PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroColumnCount } =>
            (StatusCodes.Status409Conflict,
             "A retrospective has 2 to 6 columns.", ProblemTypes.Conflict),

        // A retro vote is checked by a trigger (work.check_retro_vote()) that serializes the
        // votes of a retro, so the limits hold however many arrive at once. Outside the Vote
        // phase is the same answer as an endpoint's phase refusal; over a limit is a conflict
        // with the voter's other votes; a target that cannot take votes is a bad request.
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroPhase } }
            or PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroPhase } =>
            (StatusCodes.Status409Conflict, "Not in this phase.", ProblemTypes.RetroPhase),
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroVoteLimit } }
            or PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroVoteLimit } =>
            (StatusCodes.Status409Conflict, "That is more votes than the retrospective allows.", ProblemTypes.RetroVoteLimit),
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroVoteTarget } }
            or PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroVoteTarget } =>
            (StatusCodes.Status422UnprocessableEntity, "Vote for an ungrouped card or a group of this retrospective.", ProblemTypes.Validation),

        // A mood score and a discussion write are checked by triggers too (work.check_retro_mood(),
        // work.check_retro_discussion()), so a phase move or the mood check being turned off
        // cannot race them. A discussion write outside Discuss raises RetroPhase, above.
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroMoodClosed } }
            or PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroMoodClosed } =>
            (StatusCodes.Status409Conflict, "The mood check is not open.", ProblemTypes.RetroMoodClosed),
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroDiscussionTarget } }
            or PostgresException { SqlState: PostgresErrorCodes.RaiseException, MessageText: DatabaseSignals.RetroDiscussionTarget } =>
            (StatusCodes.Status422UnprocessableEntity, "Discuss a group or an ungrouped card of this retrospective.", ProblemTypes.Validation),

        // Optimistic-concurrency conflicts are expected under parallel edits (xmin token).
        DbUpdateConcurrencyException =>
            (StatusCodes.Status409Conflict,
             "The record was modified by someone else - refresh and try again.", ProblemTypes.Conflict),

        // Unique-constraint violations that slipped past endpoint checks (races) are
        // conflicts, not server faults.
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } } =>
            (StatusCodes.Status409Conflict,
             "A record with the same unique value already exists.", ProblemTypes.Conflict),

        // Set-based writes (ExecuteUpdate) surface the same race without the EF wrapper.
        PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } =>
            (StatusCodes.Status409Conflict,
             "A record with the same unique value already exists.", ProblemTypes.Conflict),

        // Exclusion constraints guard ranges, e.g. a team's sprints must not overlap.
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation } }
            or PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation } =>
            (StatusCodes.Status409Conflict,
             "This overlaps an existing record, e.g. another sprint of the same team.", ProblemTypes.Conflict),

        // Referential-integrity races: the parent row was deleted between the
        // endpoint's lookup and the write, or a RESTRICT-ed lookup is still in use.
        // Both are "someone else changed the world under you" - a conflict, not a fault.
        DbUpdateException
        {
            InnerException: PostgresException
            {
                SqlState: PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation
            }
        } =>
            (StatusCodes.Status409Conflict,
             "A referenced record was changed or is still in use - refresh and try again.", ProblemTypes.Conflict),

        _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred.", (string?)null)
    };
}
