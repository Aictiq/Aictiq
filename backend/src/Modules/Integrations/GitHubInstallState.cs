using System.Security.Cryptography;
using System.Text;

namespace Aictiq.Modules.Integrations;

/// <summary>
/// Short-lived, signed state passed through GitHub's redirects. It names the organization
/// and the user who started, and on the authorization leg the installation being linked.
/// It does not authenticate the caller and says nothing about who owns the installation:
/// the callback checks both.
/// </summary>
public static class GitHubInstallState
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>What a valid state vouches for. No installation means GitHub has yet to name one.</summary>
    public sealed record Claims(Guid OrganizationId, string UserId, long? InstallationId);

    public static string Create(Claims claims, string secret, TimeProvider clock)
    {
        var expires = clock.GetUtcNow().Add(Lifetime).ToUnixTimeSeconds();
        // The user id goes last, so nothing it contains can shift another field.
        var payload = $"{claims.OrganizationId:N}.{expires}.{claims.InstallationId ?? 0}.{claims.UserId}";
        var encoded = Base64Url(Encoding.UTF8.GetBytes(payload));
        return $"{encoded}.{Sign(encoded, secret)}";
    }

    /// <summary>The claims of a state this instance signed that has not expired, otherwise null.</summary>
    public static Claims? Read(string? state, string secret, TimeProvider clock)
    {
        var parts = state?.Split('.', 2);
        if (parts is not [var payload, var signature] || payload.Length == 0 || signature.Length != 43)
        {
            return null;
        }

        byte[] supplied;
        byte[] expected;
        try
        {
            supplied = Base64UrlDecode(signature);
            expected = Base64UrlDecode(Sign(payload, secret));
        }
        catch (FormatException)
        {
            return null;
        }

        if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected))
        {
            return null;
        }

        string decoded;
        try { decoded = Encoding.UTF8.GetString(Base64UrlDecode(payload)); }
        catch (FormatException) { return null; }
        return decoded.Split('.', 4) is [var organization, var expiry, var installation, { Length: > 0 } userId]
            && Guid.TryParseExact(organization, "N", out var organizationId)
            && long.TryParse(expiry, out var expires)
            && long.TryParse(installation, out var installationId)
            && clock.GetUtcNow().ToUnixTimeSeconds() <= expires
                ? new Claims(organizationId, userId, installationId > 0 ? installationId : null)
                : null;
    }

    private static string Sign(string value, string secret) =>
        Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(value)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }
}
