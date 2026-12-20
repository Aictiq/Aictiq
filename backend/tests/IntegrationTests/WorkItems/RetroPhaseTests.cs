using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// The facilitator's countdown and the end of a retro. The timer's end is a server time that
/// every client counts down to; reaching it never moves the phase. Done is read-only for every
/// write except handing the facilitator role on (and, from story 192, actions).
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroPhaseTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";
    private readonly SwitchableClock _clock = new();

    // Sign-in runs on the real clock: the JWT handler checks a token's lifetime against the
    // machine's time, not the app's TimeProvider. A test sets the app's time once signed in.
    protected override Action<IServiceCollection>? ConfigureServices => services => services.AddSingleton<TimeProvider>(_clock);

    [Fact]
    public async Task the_timer_ends_seconds_after_the_server_s_now_and_reaching_the_end_changes_nothing()
    {
        var retro = await MovedAsync(await NewRetroAsync(), RetroPhase.Write);
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _clock.Now = now;

        var set = await TimerAsync(retro.Id, 300, retro.Version);
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        retro = (await set.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(new RetroTimerView(now.AddSeconds(300), 300), retro.Timer);
        Assert.Equal(now, retro.ServerNow);

        // Past the end: the board still says Write and still shows the timer, now in the past.
        _clock.Now = now.AddSeconds(301);
        var later = await GetAsync(retro.Id);
        Assert.Equal(RetroPhase.Write, later.Phase);
        Assert.Equal(new RetroTimerView(now.AddSeconds(300), 300), later.Timer);
        Assert.Equal(now.AddSeconds(301), later.ServerNow);
        Assert.Equal(retro.Version, later.Version);

        // Setting it again restarts it from the server's now; null stops it.
        var restarted = (await (await TimerAsync(retro.Id, 60, retro.Version)).Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(new RetroTimerView(now.AddSeconds(361), 60), restarted.Timer);
        var stopped = await TimerAsync(retro.Id, null, restarted.Version);
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        Assert.Null((await stopped.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!.Timer);
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retros WHERE id = @id AND (timer_ends_at IS NOT NULL OR timer_seconds IS NOT NULL)", retro.Id))!);
    }

    [Fact]
    public async Task a_timer_runs_30_to_3600_seconds_and_only_the_facilitator_sets_it_on_the_current_version()
    {
        var retro = await MovedAsync(await NewRetroAsync(), RetroPhase.Write);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await TimerAsync(retro.Id, 29, retro.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await TimerAsync(retro.Id, 3601, retro.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await TimerAsync(retro.Id, 300, retro.Version - 1)).StatusCode);
        var member = await JoinWithIdAsync(OrgRole.Member);
        using (var memberClient = member.Client)
            Assert.Equal(HttpStatusCode.Forbidden, (await TimerAsync(retro.Id, 300, retro.Version, memberClient)).StatusCode);
        Assert.Null((await GetAsync(retro.Id)).Timer);

        Assert.Equal(HttpStatusCode.OK, (await TimerAsync(retro.Id, 30, retro.Version)).StatusCode);
        retro = await GetAsync(retro.Id);
        Assert.Equal(HttpStatusCode.OK, (await TimerAsync(retro.Id, 3600, retro.Version)).StatusCode);
        Assert.Equal(3600, (await GetAsync(retro.Id)).Timer!.Seconds);
    }

    [Fact]
    public async Task a_phase_change_clears_the_timer()
    {
        var retro = await MovedAsync(await NewRetroAsync(), RetroPhase.Write);
        retro = (await (await TimerAsync(retro.Id, 300, retro.Version)).Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.NotNull(retro.Timer);

        retro = await MovedAsync(retro, RetroPhase.Group);

        Assert.Null(retro.Timer);
        Assert.Null((await GetAsync(retro.Id)).Timer);
    }

    [Fact]
    public async Task done_refuses_every_write_but_handing_the_facilitator_role_on()
    {
        var retro = await MovedAsync(await NewRetroAsync(), RetroPhase.Write);
        var added = await Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards", new AddRetroCardRequest(retro.Columns[0].Id, "Kept as written"),
            ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var card = (await added.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!.Columns[0].Cards.Single();
        retro = await MovedAsync(retro, RetroPhase.Discuss);
        retro = (await (await TimerAsync(retro.Id, 300, retro.Version)).Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        retro = await MovedAsync(retro, RetroPhase.Done);
        Assert.Null(retro.Timer);
        Assert.Equal(RetroReadOnlyReason.Done, retro.Viewer.ReadOnlyReason);
        Assert.NotNull(await ScalarAsync("SELECT completed_at FROM work.retros WHERE id = @id", retro.Id));

        foreach (var (write, response) in new[]
        {
            ("timer", await TimerAsync(retro.Id, 300, retro.Version)),
            ("stop timer", await TimerAsync(retro.Id, null, retro.Version)),
            ("phase", await Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/phase", new MoveRetroPhaseRequest(RetroPhase.Done, retro.Version), ApiTestContext.Json, CancellationToken)),
            ("columns", await Client.PutAsJsonAsync($"{Org}/retros/{retro.Id}/columns",
                new ReplaceRetroColumnsRequest([.. retro.Columns.Select(x => new RetroColumnInput(x.Id, x.Name))], retro.Version), ApiTestContext.Json, CancellationToken)),
            ("settings", await Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}", new UpdateRetroSettingsRequest(true, false, null, null, retro.Version), ApiTestContext.Json, CancellationToken)),
            ("unchanged settings", await Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}", new UpdateRetroSettingsRequest(retro.IsAnonymous, null, null, null, retro.Version),
                ApiTestContext.Json, CancellationToken)),
            ("add card", await Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards", new AddRetroCardRequest(retro.Columns[0].Id, "Too late"),
                ApiTestContext.Json, CancellationToken)),
            ("edit card", await Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}/cards/{card.Id}", new EditRetroCardRequest("Too late", card.Version),
                ApiTestContext.Json, CancellationToken)),
            ("delete card", await Client.DeleteAsync($"{Org}/retros/{retro.Id}/cards/{card.Id}", CancellationToken)),
        })
        {
            Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{write}: {response.StatusCode}");
            Assert.Contains("retro-done", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        }
        var after = await GetAsync(retro.Id);
        Assert.Equal(retro.Version, after.Version);
        Assert.Equal(("Kept as written", 1), (after.Columns[0].Cards.Single().Text, after.Columns.Sum(x => x.CardCount)));

        // Whoever follows the actions up can still take the retro over.
        var member = await JoinWithIdAsync(OrgRole.Member);
        member.Client.Dispose();
        var handOff = await Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/facilitator", new HandOffRetroRequest(member.UserId, retro.Version),
            ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.OK, handOff.StatusCode);
        Assert.Equal(member.UserId, (await handOff.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!.Facilitator.Id);
    }

    private async Task<RetroBoardView> MovedAsync(RetroBoardView retro, RetroPhase phase)
    {
        var response = await Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/phase", new MoveRetroPhaseRequest(phase, retro.Version), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        var moved = (await response.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(phase, moved.Phase);
        return moved;
    }

    private Task<HttpResponseMessage> TimerAsync(Guid retroId, int? seconds, uint version, HttpClient? client = null) =>
        (client ?? Client).PutAsJsonAsync($"{Org}/retros/{retroId}/timer", new SetRetroTimerRequest(seconds, version), ApiTestContext.Json, CancellationToken);

    private async Task<RetroBoardView> GetAsync(Guid retroId) =>
        (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retroId}", ApiTestContext.Json, CancellationToken))!;

    private async Task<RetroBoardView> NewRetroAsync()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var created = await Client.PostAsJsonAsync($"{Org}/teams/{team.Id}/sprints",
            new CreateSprintRequest("Sprint", null, new DateOnly(2040, 1, 1), new DateOnly(2040, 1, 15)), ApiTestContext.Json, CancellationToken);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(CancellationToken));
        var sprint = (await created.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var started = await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken);
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync(CancellationToken));
        return (await started.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<(string UserId, HttpClient Client)> JoinWithIdAsync(OrgRole role)
    {
        var auth = await Context.RegisterAsync($"retro-phase-{role}-{Guid.NewGuid():N}@test.local".ToLowerInvariant());
        await using (var connection = new NpgsqlConnection(Context.ConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using var command = new NpgsqlCommand(
                "INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory) VALUES (@org, @user, @role, now(), false)", connection);
            command.Parameters.AddWithValue("org", Organization.Id);
            command.Parameters.AddWithValue("user", auth.User.Id);
            command.Parameters.AddWithValue("role", (short)role);
            await command.ExecuteNonQueryAsync(CancellationToken);
        }
        return (auth.User.Id, Context.ClientFor(auth));
    }

    private async Task<object?> ScalarAsync(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        var value = await command.ExecuteScalarAsync(CancellationToken);
        return value is DBNull ? null : value;
    }

    /// <summary>The machine's time until a test sets one.</summary>
    private sealed class SwitchableClock : TimeProvider
    {
        public DateTimeOffset? Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now ?? System.GetUtcNow();
    }
}
