using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Aictiq.Api.Infrastructure;

/// <summary>
/// The API's request limits: a global one for every request, plus named policies an endpoint
/// opts into with <c>RequireRateLimiting</c> (and out of with <c>DisableRateLimiting</c>).
/// <para>
/// This stands in for ASP.NET's <c>UseRateLimiter</c>, whose middleware never disposes its
/// limiters. Each one runs a timer for the rest of the process, and that timer keeps the whole
/// app reachable. One app per process makes that harmless in production, but the integration
/// suite starts an app per test, and none of them was ever collected: about 14 MB each, which
/// over a full run filled the CI runner's memory. These limiters belong to a singleton, so the
/// host disposes them along with everything else.
/// </para>
/// </summary>
public sealed class RequestRateLimits(
    PartitionedRateLimiter<HttpContext> global,
    IReadOnlyDictionary<string, PartitionedRateLimiter<HttpContext>> policies) : IDisposable
{
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var metadata = context.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<DisableRateLimitingAttribute>() is not null)
        {
            await next(context);
            return;
        }

        using var globalLease = global.AttemptAcquire(context);
        if (!globalLease.IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        using var policyLease = metadata?.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName is { } name
            ? (policies.GetValueOrDefault(name)
                ?? throw new InvalidOperationException($"No rate limiting policy is named '{name}'.")).AttemptAcquire(context)
            : null;
        if (policyLease is { IsAcquired: false })
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        await next(context);
    }

    public void Dispose()
    {
        global.Dispose();
        foreach (var policy in policies.Values)
        {
            policy.Dispose();
        }
    }
}
