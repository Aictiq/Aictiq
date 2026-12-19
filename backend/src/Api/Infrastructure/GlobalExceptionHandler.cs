using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Http;

namespace Aictiq.Api.Infrastructure;

/// <summary>
/// Last-resort exception handler: logs the failure and returns problem+json without
/// leaking internals. Expected errors are returned as ProblemDetails by the endpoints
/// themselves; only unhandled exceptions reach this.
/// </summary>
public sealed class GlobalExceptionHandler(
    IProblemDetailsService problemDetailsService,
    ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (status, title, type) = ExceptionProblems.Classify(exception);

        if (status == StatusCodes.Status500InternalServerError)
        {
            // Request targets can contain encoded line breaks; keep each event on one line.
            var method = httpContext.Request.Method.Replace("\r", "\\r").Replace("\n", "\\n");
            var path = httpContext.Request.Path.Value?.Replace("\r", "\\r").Replace("\n", "\\n");
            logger.LogError(exception, "Unhandled exception for {Method} {Path}",
                method, path);
        }

        httpContext.Response.StatusCode = status;
        // IProblemDetailsService sets application/problem+json and runs
        // CustomizeProblemDetails (which is where traceId gets attached).
        return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails { Status = status, Title = title, Type = type }
        });
    }
}
