using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Identity.Endpoints;

namespace Aictiq.IntegrationTests.Guards;

/// <summary>
/// The named policies on top of the global limit (the global one, and an endpoint opting out of
/// it, are covered by the billing webhook test).
/// </summary>
public sealed class RequestRateLimitTests(PostgresFixture postgres, GarageFixture garage)
{
    [Fact]
    public async Task the_auth_policy_throttles_sign_in_attempts_and_nothing_else()
    {
        await using var context = await ApiTestContext.CreateAsync(postgres, garage, "rate_limits",
            configure: settings => settings["RateLimiting:AuthPermitLimitPerMinute"] = "3",
            signInAdmin: false);
        using var client = context.Anonymous();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            var response = await client.PostAsJsonAsync("/api/v1/auth/login",
                new LoginRequest(ApiTestContext.AdminEmail, "not the password"), TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], statuses);
        // Only the policy's budget is spent: an endpoint outside it still answers.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", TestContext.Current.CancellationToken)).StatusCode);
    }
}
