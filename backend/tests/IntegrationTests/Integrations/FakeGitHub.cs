using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aictiq.Modules.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace Aictiq.IntegrationTests.Integrations;

/// <summary>
/// The far side of the GitHub App: installations, the repositories in them, and the people
/// who can reach those. It answers the App's JWT for every installation, as GitHub does,
/// which is why that answer proves nothing about the person asking.
/// </summary>
public sealed class FakeGitHub : HttpMessageHandler
{
    private readonly string _privateKey = RSA.Create(2048).ExportRSAPrivateKeyPem();

    /// <summary>Installation id to its repositories.</summary>
    public Dictionary<long, long[]> Installations { get; } = [];
    public HashSet<long> Suspended { get; } = [];

    /// <summary>Authorization code to what its GitHub user can do: installation, repository, admin.</summary>
    public Dictionary<string, (long Installation, long Repository, bool Admin)[]> Users { get; } = [];
    public Dictionary<string, string> Granted { get; } = new()
    {
        ["metadata"] = "read", ["contents"] = "write", ["pull_requests"] = "write", ["administration"] = "write",
    };

    /// <summary>The body of every installation token request.</summary>
    public List<JsonElement> TokenRequests { get; } = [];
    public List<string> Paths { get; } = [];

    public void Configure(IDictionary<string, string?> settings)
    {
        settings["GitHub:AppId"] = "1234";
        settings["GitHub:AppSlug"] = "aictiq-test";
        settings["GitHub:PrivateKey"] = _privateKey;
        settings["GitHub:WebhookSecret"] = "webhook-secret";
        settings["GitHub:ClientId"] = "Iv1.client";
        settings["GitHub:ClientSecret"] = "client-secret";
    }

    public void Install(IServiceCollection services) =>
        services.AddHttpClient(IntegrationsModule.GitHubHttpClientName).ConfigurePrimaryHttpMessageHandler(() => this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var token = request.Headers.Authorization?.Parameter ?? "";
        lock (Paths) Paths.Add(path);

        if (request.RequestUri.Host == "github.com")
        {
            var code = System.Web.HttpUtility.ParseQueryString(body)["code"]!;
            return Json(Users.ContainsKey(code)
                ? new { access_token = $"user:{code}" }
                : new { error = "bad_verification_code" });
        }

        var segments = path.Trim('/').Split('/');
        if (segments is ["app", "installations", var id, ..] && long.TryParse(id, out var installation))
        {
            if (!Installations.TryGetValue(installation, out var repositories)) return new(HttpStatusCode.NotFound);
            if (segments.Length == 3)
                return Json(new { id = installation, account = new { login = "acme", type = "Organization" }, permissions = Granted });
            var requested = JsonDocument.Parse(body).RootElement.Clone();
            lock (TokenRequests) TokenRequests.Add(requested);
            if (Suspended.Contains(installation)) return new(HttpStatusCode.Forbidden);
            if (requested.TryGetProperty("repository_ids", out var ids)
                && ids.EnumerateArray().Any(x => !repositories.Contains(x.GetInt64())))
                return new(HttpStatusCode.UnprocessableEntity);
            return Json(new { token = $"installation:{installation}" });
        }
        if (path == "/installation/repositories")
            return Page(request, "repositories", Installations[long.Parse(token.Split(':')[1])].Select(x => Repository(x, null)));

        var reach = Users[token.Split(':')[1]];
        if (path == "/user/installations")
            return Page(request, "installations", reach.Select(x => x.Installation).Distinct().Select(x => (object)new
            {
                id = x, account = new { login = "acme", type = "Organization" },
                suspended_at = Suspended.Contains(x) ? "2026-01-01T00:00:00Z" : null,
            }));
        if (segments is ["user", "installations", var mine, "repositories"])
            return Page(request, "repositories", reach.Where(x => x.Installation == long.Parse(mine)).Select(x => Repository(x.Repository, x.Admin)));
        return new(HttpStatusCode.NotFound);
    }

    private static object Repository(long id, bool? admin) =>
        new { id, full_name = $"acme/repo-{id}", permissions = new { admin, pull = true } };

    private static HttpResponseMessage Page(HttpRequestMessage request, string name, IEnumerable<object> items)
    {
        var page = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"]!);
        return Json(new Dictionary<string, object> { [name] = items.Skip((page - 1) * 100).Take(100) });
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };
}
