using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Identity.Domain;

namespace Aictiq.Modules.Identity.Auth;

/// <summary>
/// Ends what an earlier session may have left behind as a way back into an account: personal
/// access tokens, passkeys, the sessions themselves, and an email change still waiting to be
/// confirmed. Linked providers stay, because they are listed in Settings and keyed to an
/// account at the provider rather than to a secret Aictiq issued.
///
/// For the two moments an account is <em>claimed</em> by whoever controls its mailbox - a
/// completed password reset, and a provider sign-in that attaches itself to an existing
/// account by verified address. Whoever held the account before that may not have been the
/// same person, and a token or passkey they left behind would otherwise outlive the claim.
/// </summary>
internal static class StandingCredentials
{
    /// <summary>
    /// Run inside the caller's transaction, so that the claim and the revocation commit
    /// together: a new password next to an old, still working token is the failure this
    /// exists to prevent.
    /// </summary>
    public static async Task<RevokedCredentials> RevokeAllAsync(
        IdentityDbContext db, ITokenService sessions, string userId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Revoked, not deleted, as when their owner revokes one: the audit log points at the row.
        var tokens = await db.PersonalAccessTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);

        var passkeys = await db.UserPasskeys
            .Where(p => p.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);

        // Its link went to an address the previous holder chose. Following it later would
        // move the account - and every future reset link - to them.
        await db.UserSecurityTokens
            .Where(t => t.UserId == userId
                && t.Purpose == SecurityTokenPurpose.EmailChange
                && t.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), cancellationToken);

        await sessions.RevokeAllForUserExceptAsync(userId, null, cancellationToken);

        return new RevokedCredentials(tokens, passkeys);
    }
}

/// <summary>What was revoked that its owner will have to set up again.</summary>
internal readonly record struct RevokedCredentials(int AccessTokens, int Passkeys)
{
    public bool Any => AccessTokens > 0 || Passkeys > 0;

    /// <summary><c>2 personal access tokens and 1 passkey</c>.</summary>
    public string Describe() => string.Join(" and ", new[]
    {
        Count(AccessTokens, "personal access token"),
        Count(Passkeys, "passkey"),
    }.Where(part => part.Length > 0));

    private static string Count(int count, string noun) => count switch
    {
        0 => "",
        1 => $"1 {noun}",
        _ => $"{count} {noun}s",
    };
}
