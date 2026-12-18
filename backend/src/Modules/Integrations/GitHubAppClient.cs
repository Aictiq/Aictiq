using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;

namespace Aictiq.Modules.Integrations;

public sealed record GitHubAccount(string Login, string Type);
public sealed record GitHubRepository(long Id, string FullName, long InstallationId);
public sealed record GitHubBranch(string Url, bool Created);

/// <summary>
/// Minimal GitHub App REST client. Installation tokens are deliberately cached below
/// their one-hour GitHub lifetime, so a cache hit can never hand callers an expired token.
/// </summary>
public sealed class GitHubAppClient(
    IHttpClientFactory clients,
    HybridCache cache,
    IOptions<GitHubOptions> options,
    TimeProvider clock)
{
    private static readonly HybridCacheEntryOptions CacheForFiftyMinutes = new()
    {
        Expiration = TimeSpan.FromMinutes(50),
        LocalCacheExpiration = TimeSpan.FromMinutes(50),
    };

    /// <summary>
    /// Trades the code GitHub put on a redirect for that person's token. Null when GitHub
    /// refuses it: expired, already used, or not issued to this App.
    /// </summary>
    public async Task<string?> ExchangeUserCodeAsync(string code, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token");
        // Without this exact type GitHub answers form-encoded.
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = options.Value.ClientId!,
            ["client_secret"] = options.Value.ClientSecret!,
            ["code"] = code,
        });
        using var document = await SendAsync(request, cancellationToken);
        // A refused code is a 200 with an error instead of a token.
        return document.RootElement.TryGetProperty("access_token", out var token) ? token.GetString() : null;
    }

    /// <summary>
    /// The installation's account, if the GitHub user behind the token administers every
    /// repository it reaches; otherwise null.
    ///
    /// The App's own JWT can read any installation, so it proves nothing about the person
    /// asking. Nor is being listed by /user/installations enough: GitHub lists an
    /// installation to anyone who can read a single repository in it, while linking hands
    /// over all of them.
    /// </summary>
    public async Task<GitHubAccount?> FindAdministeredInstallationAsync(
        string userToken, long installationId, CancellationToken cancellationToken)
    {
        GitHubAccount? account = null;
        await foreach (var installation in PagesAsync("user/installations", "installations", userToken, cancellationToken))
        {
            if (installation.GetProperty("id").GetInt64() != installationId) continue;
            // A suspended installation has no repositories to check against.
            if (installation.TryGetProperty("suspended_at", out var suspended) && suspended.ValueKind == JsonValueKind.String) return null;
            var node = installation.GetProperty("account");
            account = new GitHubAccount(node.GetProperty("login").GetString()!, node.GetProperty("type").GetString()!);
            break;
        }
        if (account is null) return null;

        var administered = new HashSet<long>();
        await foreach (var repository in PagesAsync($"user/installations/{installationId}/repositories", "repositories", userToken, cancellationToken))
        {
            if (repository.TryGetProperty("permissions", out var permissions)
                && permissions.TryGetProperty("admin", out var admin) && admin.ValueKind == JsonValueKind.True)
            {
                administered.Add(repository.GetProperty("id").GetInt64());
            }
        }

        // Read fresh: a cached list could miss a repository added a minute ago. An empty
        // installation proves nothing about anyone, so it is refused too.
        var reachable = await ListRepositoriesUncachedAsync(installationId, cancellationToken);
        return reachable.Count > 0 && reachable.All(x => administered.Contains(x.Id)) ? account : null;
    }

    public async Task<IReadOnlyList<GitHubRepository>> ListRepositoriesAsync(long installationId, CancellationToken cancellationToken) =>
        await cache.GetOrCreateAsync(
            $"github:installation:{installationId}:repositories",
            (client: this, installationId),
            static async (state, ct) => await state.client.ListRepositoriesUncachedAsync(state.installationId, ct),
            CacheForFiftyMinutes,
            cancellationToken: cancellationToken);

    private async Task<IReadOnlyList<GitHubRepository>> ListRepositoriesUncachedAsync(long installationId, CancellationToken cancellationToken)
    {
        var token = await InstallationTokenAsync(installationId, null, TokenScope.Read, cancellationToken);
        var result = new List<GitHubRepository>();
        await foreach (var repository in PagesAsync("installation/repositories", "repositories", token, cancellationToken))
        {
            result.Add(new GitHubRepository(repository.GetProperty("id").GetInt64(),
                repository.GetProperty("full_name").GetString()!, installationId));
        }
        return result;
    }

    /// <summary>
    /// The token a runner clones and pushes with: one repository, and only what a run needs
    /// there. GitHub answers 422 when the installation no longer reaches the repository.
    /// </summary>
    public Task<string> GetRepositoryTokenAsync(long installationId, long repoId, CancellationToken cancellationToken) =>
        InstallationTokenAsync(installationId, repoId, TokenScope.Run, cancellationToken);

    private async Task<string> InstallationTokenAsync(long installationId, long? repoId, TokenScope scope, CancellationToken cancellationToken) =>
        await cache.GetOrCreateAsync(
            // The repository and the scope belong in the key: a token must never be handed to
            // a caller that asked for less.
            $"github:installation:{installationId}:token:{scope.Name}:{repoId?.ToString(CultureInfo.InvariantCulture) ?? "all"}",
            (client: this, installationId, repoId, scope),
            static async (state, ct) => await state.client.CreateInstallationTokenAsync(state.installationId, state.repoId, state.scope, ct),
            CacheForFiftyMinutes,
            cancellationToken: cancellationToken);

    private async Task<string> CreateInstallationTokenAsync(long installationId, long? repoId, TokenScope scope, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object>
        {
            ["permissions"] = await GrantedAsync(installationId, scope, cancellationToken),
        };
        if (repoId is { } id) body["repository_ids"] = new[] { id };
        using var request = Authorized(HttpMethod.Post, $"app/installations/{installationId}/access_tokens", CreateAppJwt());
        request.Content = JsonContent.Create(body);
        using var document = await SendAsync(request, cancellationToken);
        return document.RootElement.GetProperty("token").GetString()
            ?? throw new InvalidOperationException("GitHub did not return an installation token.");
    }

    /// <summary>
    /// The scope, limited to what the installation was granted: GitHub refuses the whole
    /// token when one permission is missing. Metadata is always granted and always asked
    /// for, because an empty set would mean every permission the App has.
    /// </summary>
    private async Task<Dictionary<string, string>> GrantedAsync(long installationId, TokenScope scope, CancellationToken cancellationToken)
    {
        var permissions = new Dictionary<string, string> { ["metadata"] = "read" };
        if (scope.Writes.Count == 0) return permissions;
        using var request = Authorized(HttpMethod.Get, $"app/installations/{installationId}", CreateAppJwt());
        using var document = await SendAsync(request, cancellationToken);
        var granted = document.RootElement.GetProperty("permissions");
        foreach (var name in scope.Writes)
        {
            if (granted.TryGetProperty(name, out var level)) permissions[name] = level.GetString() == "read" ? "read" : "write";
        }
        return permissions;
    }

    /// <summary>What one kind of caller needs from a token, besides reading metadata.</summary>
    private sealed record TokenScope(string Name, IReadOnlyList<string> Writes)
    {
        public static readonly TokenScope Read = new("read", []);
        public static readonly TokenScope Branch = new("branch", ["contents"]);
        public static readonly TokenScope Run = new("run", ["contents", "pull_requests"]);
    }

    /// <summary>Every element of a paged GitHub list.</summary>
    private async IAsyncEnumerable<JsonElement> PagesAsync(
        string path, string property, string token, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var page = 1; ; page++)
        {
            using var request = Authorized(HttpMethod.Get, $"{path}?per_page=100&page={page}", token);
            using var document = await SendAsync(request, cancellationToken);
            var items = document.RootElement.GetProperty(property);
            foreach (var item in items.EnumerateArray()) yield return item;
            if (items.GetArrayLength() < 100) yield break;
        }
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await clients.CreateClient(IntegrationsModule.GitHubHttpClientName).SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
    }

    /// <summary>Creates a branch from the repository default branch.  GitHub returning the
    /// existing-reference conflict is intentionally a successful retry: the local link is
    /// still written by the caller, closing the crash window after a remote create.</summary>
    public async Task<GitHubBranch> CreateDefaultBranchAsync(long installationId, long repoId, string fullName, string branchName,
        CancellationToken cancellationToken)
    {
        var token = await InstallationTokenAsync(installationId, repoId, TokenScope.Branch, cancellationToken);
        var http = clients.CreateClient(IntegrationsModule.GitHubHttpClientName);
        using var repositoryRequest = Authorized(HttpMethod.Get, $"repos/{fullName}", token);
        using var repositoryResponse = await http.SendAsync(repositoryRequest, cancellationToken);
        repositoryResponse.EnsureSuccessStatusCode();
        using var repository = JsonDocument.Parse(await repositoryResponse.Content.ReadAsStreamAsync(cancellationToken));
        var defaultBranch = repository.RootElement.GetProperty("default_branch").GetString()!;
        var htmlUrl = repository.RootElement.GetProperty("html_url").GetString()!;
        using var referenceRequest = Authorized(HttpMethod.Get, $"repos/{fullName}/git/ref/heads/{Uri.EscapeDataString(defaultBranch)}", token);
        using var referenceResponse = await http.SendAsync(referenceRequest, cancellationToken);
        referenceResponse.EnsureSuccessStatusCode();
        using var reference = JsonDocument.Parse(await referenceResponse.Content.ReadAsStreamAsync(cancellationToken));
        var sha = reference.RootElement.GetProperty("object").GetProperty("sha").GetString()!;
        using var createRequest = Authorized(HttpMethod.Post, $"repos/{fullName}/git/refs", token);
        createRequest.Content = JsonContent.Create(new { @ref = $"refs/heads/{branchName}", sha });
        using var createResponse = await http.SendAsync(createRequest, cancellationToken);
        var created = createResponse.IsSuccessStatusCode;
        if (!created && createResponse.StatusCode != System.Net.HttpStatusCode.UnprocessableEntity) createResponse.EnsureSuccessStatusCode();
        return new GitHubBranch($"{htmlUrl}/tree/{Uri.EscapeDataString(branchName)}", created);
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string path, string token)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private string CreateAppJwt()
    {
        var configured = options.Value;
        if (!configured.IsConfigured || !long.TryParse(configured.AppId, out _))
            throw new InvalidOperationException("GitHub App is not configured.");

        var now = clock.GetUtcNow();
        var header = Base64Url("{\"alg\":\"RS256\",\"typ\":\"JWT\"}");
        var payload = Base64Url(JsonSerializer.Serialize(new
        {
            iat = now.AddMinutes(-1).ToUnixTimeSeconds(),
            exp = now.AddMinutes(9).ToUnixTimeSeconds(),
            iss = configured.AppId,
        }));
        var unsigned = $"{header}.{payload}";
        using var rsa = RSA.Create();
        rsa.ImportFromPem(configured.PrivateKey!);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{unsigned}.{Base64Url(signature)}";
    }

    private static string Base64Url(string value) => Base64Url(Encoding.UTF8.GetBytes(value));
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
