using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.SharedKernel.Realtime;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aictiq.Modules.Identity;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Domain;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Outbox;
using Aictiq.SharedKernel.Persistence;

namespace Aictiq.IntegrationTests.Outbox;

public sealed record TestExplodingEvent(string Message) : DomainEvent, IIntegrationEvent;
public sealed class TestExplodingHandler : IDomainEventHandler<TestExplodingEvent>
{ public Task HandleAsync(TestExplodingEvent domainEvent, CancellationToken cancellationToken) => throw new InvalidOperationException("deliberate handler failure"); }

/// <summary>The outbox is shared infrastructure, so it is exercised without retaining the deleted Notes sample.</summary>
public sealed class OutboxProcessorTests(PostgresFixture postgres) : IAsyncLifetime
{
    private ServiceProvider _provider = null!;
    private NpgsqlDataSource _dataSource = null!;
    public async ValueTask InitializeAsync()
    {
        var connection = await postgres.CreateDatabaseAsync("outbox_tests"); _dataSource = NpgsqlDataSource.Create(connection);
        // IdentityDbContext builds its model from IdentityOptions, and EF caches that model for the
        // whole test process: left at the default, a schema-v1 model built here breaks every API host after it.
        var services = new ServiceCollection(); services.AddLogging(); services.AddSingleton(_dataSource); services.AddSharedKernel(); services.AddSingleton<ICurrentUser, SystemCurrentUser>(); services.AddModuleDbContext<IdentityDbContext>("identity"); services.Configure<IdentityOptions>(options => options.Stores.SchemaVersion = IdentityModule.SchemaVersion);
        // WorkItems migrations read tenancy.teams, so Tenancy migrates before it, as in the API.
        services.AddModuleDbContext<TenancyDbContext>("tenancy"); services.AddWorkItemsModule(); services.AddWorkItemsWorkers(); var configuration = new ConfigurationBuilder().Build(); services.AddSingleton<IConfiguration>(configuration); services.AddRealtimeNotifyPublisher(configuration); services.AddScoped<IDomainEventHandler<TestExplodingEvent>, TestExplodingHandler>(); services.AddOutboxProcessor(typeof(WorkItemsDbContext).Assembly, typeof(OutboxProcessorTests).Assembly);
        _provider = services.BuildServiceProvider(); await MigrationRunner.MigrateAsync(_provider, [typeof(IdentityDbContext), typeof(TenancyDbContext), typeof(WorkItemsDbContext)]);
    }
    public async ValueTask DisposeAsync() { await _provider.DisposeAsync(); await _dataSource.DisposeAsync(); }
    [Fact]
    public async Task a_failing_handler_increments_attempts_and_keeps_the_message_pending()
    {
        var ct = TestContext.Current.CancellationToken; Guid messageId;
        using (var scope = _provider.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>(); var message = OutboxMessage.From(new TestExplodingEvent("boom")); messageId = message.Id; db.Set<OutboxMessage>().Add(message); await db.SaveChangesAsync(ct); }
        await _provider.GetRequiredService<OutboxProcessor>().ProcessPendingAsync(ct);
        using var verify = _provider.CreateScope(); var failed = await verify.ServiceProvider.GetRequiredService<WorkItemsDbContext>().Set<OutboxMessage>().SingleAsync(x => x.Id == messageId, ct); Assert.Null(failed.ProcessedAt); Assert.Equal(1, failed.Attempts);
    }

    /// <summary>
    /// The retry delay lives in the row, so a second processor, or the same one woken by an
    /// unrelated commit, cannot burn a transient failure's attempts in a few seconds.
    /// </summary>
    [Fact]
    public async Task a_failed_message_is_not_claimed_again_until_its_retry_delay_has_passed()
    {
        var ct = TestContext.Current.CancellationToken;
        var messageId = await EnqueueExplodingAsync(ct);
        var first = _provider.GetRequiredService<OutboxProcessor>();
        await first.ProcessPendingAsync(ct);

        var (attempts, delay) = await RetryStateAsync(messageId, ct);
        Assert.Equal(1, attempts);
        Assert.InRange(delay.TotalSeconds, 0.5, OutboxProcessor.FirstRetryDelay.TotalSeconds + 0.5);

        var second = ActivatorUtilities.CreateInstance<OutboxProcessor>(_provider);
        await second.ProcessPendingAsync(ct);
        await first.ProcessPendingAsync(ct);
        Assert.Equal(1, (await RetryStateAsync(messageId, ct)).Attempts);

        await MakeDueAsync(messageId, ct);
        await second.ProcessPendingAsync(ct);
        (attempts, delay) = await RetryStateAsync(messageId, ct);
        Assert.Equal(2, attempts);
        Assert.InRange(delay.TotalSeconds, OutboxProcessor.FirstRetryDelay.TotalSeconds * 2 - 0.5, OutboxProcessor.FirstRetryDelay.TotalSeconds * 2 + 0.5);
    }

    [Fact]
    public async Task the_retry_delay_is_capped_and_the_last_attempt_still_dead_letters()
    {
        var ct = TestContext.Current.CancellationToken;
        var messageId = await EnqueueExplodingAsync(ct);
        await using (var command = _dataSource.CreateCommand("UPDATE shared.outbox_messages SET attempts = 8 WHERE id = @id"))
        { command.Parameters.AddWithValue("id", messageId); await command.ExecuteNonQueryAsync(ct); }
        var processor = _provider.GetRequiredService<OutboxProcessor>();

        await processor.ProcessPendingAsync(ct);
        var (attempts, delay) = await RetryStateAsync(messageId, ct);
        Assert.Equal(9, attempts);
        Assert.InRange(delay.TotalSeconds, OutboxProcessor.MaxRetryDelay.TotalSeconds - 1, OutboxProcessor.MaxRetryDelay.TotalSeconds + 1);

        await MakeDueAsync(messageId, ct);
        await processor.ProcessPendingAsync(ct);
        await using var read = _dataSource.CreateCommand("SELECT dead_lettered_at IS NOT NULL FROM shared.outbox_messages WHERE id = @id");
        read.Parameters.AddWithValue("id", messageId);
        Assert.True((bool)(await read.ExecuteScalarAsync(ct))!);
    }

    private async Task<Guid> EnqueueExplodingAsync(CancellationToken ct)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>();
        var message = OutboxMessage.From(new TestExplodingEvent("retry me"));
        db.Set<OutboxMessage>().Add(message);
        await db.SaveChangesAsync(ct);
        return message.Id;
    }

    private async Task<(int Attempts, TimeSpan Delay)> RetryStateAsync(Guid id, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand(
            "SELECT attempts, extract(epoch FROM next_attempt_at - now())::float8 FROM shared.outbox_messages WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        return (reader.GetInt32(0), TimeSpan.FromSeconds(reader.GetDouble(1)));
    }

    private async Task MakeDueAsync(Guid id, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand("UPDATE shared.outbox_messages SET next_attempt_at = now() - interval '1 second' WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// ItemChanged is an integration event: Workers handle it, not the API. Its realtime push
    /// has to leave that process over the NOTIFY channel the API listens on, or no item edit
    /// ever reaches an open board.
    /// </summary>
    [Fact]
    public async Task an_item_change_handled_from_the_outbox_is_published_on_the_realtime_channel()
    {
        var ct = TestContext.Current.CancellationToken;
        var projectId = Guid.NewGuid();
        await using var listener = await _dataSource.OpenConnectionAsync(ct);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Notification += (_, args) => received.TrySetResult(args.Payload);
        await using (var listen = new NpgsqlCommand($"LISTEN {RealtimeBackplane.Channel}", listener)) await listen.ExecuteNonQueryAsync(ct);

        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>();
            db.Set<OutboxMessage>().Add(OutboxMessage.From(new ItemChanged(Guid.NewGuid(), projectId, Guid.NewGuid(), "RT-1", "ada", ["title"])));
            await db.SaveChangesAsync(ct);
        }
        await _provider.GetRequiredService<OutboxProcessor>().ProcessPendingAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!received.Task.IsCompleted) await listener.WaitAsync(timeout.Token);
        var envelope = System.Text.Json.JsonSerializer.Deserialize<RealtimeEnvelope>(await received.Task, RealtimeBackplane.Json)!;
        Assert.Equal("item.changed", envelope.EventName);
        Assert.Equal(projectId, envelope.ProjectId);
        Assert.Equal("RT-1", envelope.Payload.GetProperty("key").GetString());
    }

    /// <summary>
    /// A bulk edit's priority, assignee, sprint and label changes raise no ItemChanged per row;
    /// the batch's one ItemsBulkUpdated is what reaches the other browsers.
    /// </summary>
    [Fact]
    public async Task a_bulk_edit_handled_from_the_outbox_is_published_once_with_its_keys()
    {
        var ct = TestContext.Current.CancellationToken;
        var projectId = Guid.NewGuid();
        await using var listener = await _dataSource.OpenConnectionAsync(ct);
        var envelopes = new System.Collections.Concurrent.ConcurrentQueue<RealtimeEnvelope>();
        listener.Notification += (_, args) => envelopes.Enqueue(System.Text.Json.JsonSerializer.Deserialize<RealtimeEnvelope>(args.Payload, RealtimeBackplane.Json)!);
        await using (var listen = new NpgsqlCommand($"LISTEN {RealtimeBackplane.Channel}", listener)) await listen.ExecuteNonQueryAsync(ct);

        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>();
            db.Set<OutboxMessage>().Add(OutboxMessage.From(new ItemsBulkUpdated(Guid.NewGuid(), projectId, ["RT-1", "RT-2"], "ada")));
            await db.SaveChangesAsync(ct);
        }
        await _provider.GetRequiredService<OutboxProcessor>().ProcessPendingAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!envelopes.Any(x => x.ProjectId == projectId)) await listener.WaitAsync(timeout.Token);
        var envelope = Assert.Single(envelopes, x => x.ProjectId == projectId);
        Assert.Equal("items.changed", envelope.EventName);
        Assert.Equal(["RT-1", "RT-2"], envelope.Payload.GetProperty("keys").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("ada", envelope.Payload.GetProperty("actorId").GetString());
    }

    /// <summary>
    /// The processor sleeps between polls; the insert trigger wakes it. Its NOTIFY rides the
    /// writing transaction, so a rolled-back or still-open write wakes nobody.
    /// </summary>
    [Fact]
    public async Task an_outbox_insert_notifies_the_processor_when_its_transaction_commits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var listener = await _dataSource.OpenConnectionAsync(ct);
        var notified = 0;
        listener.Notification += (_, args) => { if (args.Channel == OutboxProcessor.Channel) Interlocked.Increment(ref notified); };
        await using (var listen = new NpgsqlCommand($"LISTEN {OutboxProcessor.Channel}", listener)) await listen.ExecuteNonQueryAsync(ct);

        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>();
        await using (var rolledBack = await db.Database.BeginTransactionAsync(ct))
        {
            db.Set<OutboxMessage>().Add(OutboxMessage.From(new TestExplodingEvent("never committed")));
            await db.SaveChangesAsync(ct);
            await rolledBack.RollbackAsync(ct);
        }
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.Set<OutboxMessage>().Add(OutboxMessage.From(new TestExplodingEvent("committed")));
        db.Set<OutboxMessage>().Add(OutboxMessage.From(new TestExplodingEvent("committed too")));
        await db.SaveChangesAsync(ct);
        await listener.WaitAsync(TimeSpan.FromMilliseconds(300), ct);
        Assert.Equal(0, Volatile.Read(ref notified));

        await transaction.CommitAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (Volatile.Read(ref notified) == 0) await listener.WaitAsync(timeout.Token);
        // Postgres folds identical notifications of one transaction: one wake-up for the batch.
        await listener.WaitAsync(TimeSpan.FromMilliseconds(300), ct);
        Assert.Equal(1, Volatile.Read(ref notified));
    }
}
