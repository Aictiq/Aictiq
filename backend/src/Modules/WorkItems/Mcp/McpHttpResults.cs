using Aictiq.SharedKernel.Http;
using Aictiq.SharedKernel.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.HttpResults;
using ModelContextProtocol;

namespace Aictiq.Modules.WorkItems.Mcp;

/// <summary>
/// Lets an MCP tool run a REST handler instead of copying its rules: the handler's result
/// becomes the tool's value, or the answer an agent can act on. Missing and conflicting are
/// answers in words, as the other tools give them; a refused input is a tool error.
/// </summary>
internal static class McpHttpResults
{
    /// <summary>Runs a REST handler and unwraps its result; see <see cref="Value{T}"/> and <see cref="GuardAsync{T}"/>.</summary>
    public static async Task<T> RunAsync<T>(Func<Task<IResult>> handler, string notFound) =>
        Value<T>(await GuardAsync(handler), notFound);

    /// <summary>
    /// A race the handler did not check for itself (a stale version, a unique or overlap
    /// violation) escapes it as an exception; REST answers those 409 through the exception
    /// handler. Here they become the same conflict, in words; anything else stays a fault.
    /// </summary>
    public static async Task<T> GuardAsync<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (Exception exception) when (ExceptionProblems.Classify(exception) is { Status: StatusCodes.Status409Conflict } problem)
        {
            throw new McpAnswerException($"conflict: {problem.Title}");
        }
    }

    public static T Value<T>(IResult result, string notFound) => result switch
    {
        IValueHttpResult { Value: T value } => value,
        // Results.ValidationProblem is a ProblemHttpResult carrying the field errors.
        ProblemHttpResult { ProblemDetails: HttpValidationProblemDetails validation } =>
            throw new McpException(string.Join(" ", validation.Errors.SelectMany(x => x.Value))),
        IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound } => throw new McpAnswerException(notFound),
        ProblemHttpResult { StatusCode: StatusCodes.Status409Conflict, ProblemDetails: var problem } =>
            throw new McpAnswerException($"conflict: {Words(problem)}"),
        ProblemHttpResult { ProblemDetails: var problem } => throw new McpException(problem.Detail ?? problem.Title ?? "The request was refused."),
        _ => throw new InvalidOperationException($"Unexpected {result.GetType().Name} from a REST handler run over MCP."),
    };

    /// <summary>
    /// A typed refusal's title says what it is ("This organization is read-only."); a plain
    /// one only carries the reason phrase, which the detail already explains.
    /// </summary>
    private static string Words(ProblemDetails problem) =>
        string.Join(" ", new[] { problem.Title is "Conflict" ? null : problem.Title, problem.Detail }.Where(x => !string.IsNullOrWhiteSpace(x)));
}
