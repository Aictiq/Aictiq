using Npgsql;

namespace Aictiq.SharedKernel.Persistence;

/// <summary>
/// Waiting on a LISTEN connection that cannot tell it is dead. A half-open TCP connection (a
/// NAT or a failover that dropped it without a reset) delivers nothing and raises nothing, so a
/// bare WaitAsync blocks forever and the listener goes deaf while it looks healthy. Waiting in
/// slices and probing the quiet ones turns that into an exception, and the caller reconnects
/// and LISTENs again.
/// </summary>
public static class ListenConnection
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(30);
    private const int ProbeTimeoutSeconds = 10;

    /// <summary>Delivers notifications until cancelled; throws when the connection stops answering.</summary>
    public static async Task WaitForeverAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (await connection.WaitAsync(QuietPeriod, cancellationToken)) continue;
            await using var probe = new NpgsqlCommand("SELECT 1", connection) { CommandTimeout = ProbeTimeoutSeconds };
            await probe.ExecuteScalarAsync(cancellationToken);
        }
    }
}
