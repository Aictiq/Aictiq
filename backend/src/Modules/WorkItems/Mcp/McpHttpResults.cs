using Aictiq.SharedKernel.Mcp;
using Microsoft.AspNetCore.Http;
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
    public static T Value<T>(IResult result, string notFound) => result switch
    {
        IValueHttpResult { Value: T value } => value,
        // Results.ValidationProblem is a ProblemHttpResult carrying the field errors.
        ProblemHttpResult { ProblemDetails: HttpValidationProblemDetails validation } =>
            throw new McpException(string.Join(" ", validation.Errors.SelectMany(x => x.Value))),
        IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound } => throw new McpAnswerException(notFound),
        ProblemHttpResult { StatusCode: StatusCodes.Status409Conflict, ProblemDetails: var problem } =>
            throw new McpAnswerException($"conflict: {problem.Detail ?? problem.Title}"),
        ProblemHttpResult { ProblemDetails: var problem } => throw new McpException(problem.Detail ?? problem.Title ?? "The request was refused."),
        _ => throw new InvalidOperationException($"Unexpected {result.GetType().Name} from a REST handler run over MCP."),
    };
}
