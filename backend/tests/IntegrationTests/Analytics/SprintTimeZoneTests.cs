using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.IntegrationTests.WorkItems;
using Aictiq.Modules.Analytics.Endpoints;
using Aictiq.Modules.Analytics.Workers;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aictiq.IntegrationTests.Analytics;

/// <summary>
/// A sprint's days are its team's days: the team's time zone, else the organization's. Days
/// left, health, burndown and the daily sample once took UTC, the team's zone (or UTC) and the
/// organization's zone, so a team far from UTC saw them disagree for part of every day.
/// </summary>
[Trait("Category", "Analytics")]
public sealed class SprintTimeZoneTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Brisbane = "Australia/Brisbane"; // UTC+10, no daylight saving

    private readonly SwitchableClock _clock = new();

    /// <summary>Requests run as the row-level-security bound role, as in production.</summary>
    protected override bool AppRole => true;

    // Sign-in runs on the real clock: the JWT handler checks a token's lifetime against the
    // machine's time, not the app's TimeProvider. A test sets the app's time once signed in.
    protected override Action<IServiceCollection>? ConfigureServices => services => services.AddSingleton<TimeProvider>(_clock);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_team_in_utc_plus_10_at_23_30_utc_agrees_on_today_across_the_sprint_view_health_burndown_and_snapshot(bool teamOverridesTheZone)
    {
        var team = await TeamAsync();
        if (teamOverridesTheZone)
        {
            var patched = await Client.PatchAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/{team.Id}",
                new UpdateTeamRequest(null, null, null, null, Brisbane, null, team.Version), ApiTestContext.Json, CancellationToken);
            Assert.True(patched.IsSuccessStatusCode, await patched.Content.ReadAsStringAsync(CancellationToken));
        }
        else
        {
            // The team follows the organization, which is the one far from UTC.
            await ExecuteAsync($$"""UPDATE tenancy.organizations SET settings = jsonb_set(settings, '{timeZone}', '"{{Brisbane}}"') WHERE id = '{{Organization.Id}}'""");
        }
        // 23:30 UTC on the 7th is 09:30 on the 8th in Brisbane.
        _clock.Now = new DateTimeOffset(2030, 1, 7, 23, 30, 0, TimeSpan.Zero);
        var today = new DateOnly(2030, 1, 8);
        var sprint = await CreateSprintAsync(team.Id, new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 12));
        var item = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Late night", points: 5), team.Id, sprint.Id);
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();

        await SweepAsync();

        var view = (await Client.GetFromJsonAsync<SprintView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}", ApiTestContext.Json, CancellationToken))!;
        var health = (await Client.GetFromJsonAsync<SprintHealthView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/health", ApiTestContext.Json, CancellationToken))!;
        var burndown = (await Client.GetFromJsonAsync<SprintBurndownView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/burndown?unit=points", ApiTestContext.Json, CancellationToken))!;
        var sampled = await ScalarAsync<string>($"SELECT string_agg(day::text, ',') FROM analytics.item_state_daily WHERE item_id = '{item.Id}'");

        Assert.Equal(sprint.EndsOn.DayNumber - today.DayNumber, view.DaysLeft);
        Assert.Equal(today.DayNumber - sprint.StartsOn.DayNumber, health.DaysElapsed);
        // Today's point is the one read live; the day after has not happened yet.
        Assert.Equal(5m, burndown.Days.Single(day => day.Day == today).Remaining);
        Assert.All(burndown.Days.Where(day => day.Day > today), day => Assert.Null(day.Remaining));
        Assert.Equal(today.ToString("yyyy-MM-dd"), sampled);
    }

    [Fact]
    public async Task a_completed_sprints_health_stays_where_it_was_when_it_closed()
    {
        var team = await TeamAsync();
        _clock.Now = new DateTimeOffset(2030, 1, 9, 12, 0, 0, TimeSpan.Zero);
        var sprint = await CreateSprintAsync(team.Id, new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 12));
        var done = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Done", points: 2), team.Id, sprint.Id);
        var unfinished = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Carried over, unestimated"), team.Id, sprint.Id);
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var completedState = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == WorkflowStateCategory.Completed).Id;
        (await Client.PostAsJsonAsync(ItemPath(done.Key, "transition"), new TransitionRequest(completedState, done.Version),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/complete",
            new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        _clock.Now = new DateTimeOffset(2030, 2, 1, 12, 0, 0, TimeSpan.Zero);
        var health = (await Client.GetFromJsonAsync<SprintHealthView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/health", ApiTestContext.Json, CancellationToken))!;

        // Closed on the 9th, two days in; not the whole five because today is past its end.
        Assert.Equal(2, health.DaysElapsed);
        Assert.Equal(5, health.WorkingDays);
        // One done, one carried over: half, not the 100% the done item alone left behind.
        Assert.Equal(50m, health.PercentDone);
        Assert.Equal(new DateOnly(2030, 1, 11), health.ProjectedCompletionOn);
        // The carried-over item left at completion but still counts as the sprint's.
        Assert.Equal(1, health.UnestimatedCount);
        Assert.Equal(2, health.UnassignedCount);
        Assert.NotEqual(sprint.Id, (await GetItemAsync(unfinished.Key)).SprintId);
    }

    [Fact]
    public async Task a_sample_dated_on_another_zones_calendar_is_retaken_once_the_team_changes_zone()
    {
        var team = await SetZoneAsync(await TeamAsync(), Brisbane);
        var item = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Moving", points: 3), team.Id,
            (await CreateSprintAsync(team.Id, new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 12))).Id);
        // 09:30 on the 8th in Brisbane: the sample for the 8th is taken.
        _clock.Now = new DateTimeOffset(2030, 1, 7, 23, 30, 0, TimeSpan.Zero);
        await SweepAsync();

        // The team moves to the organization's UTC, where the 8th began after that sample.
        await SetZoneAsync(team, "");
        item = await GetItemAsync(item.Key);
        (await Client.PatchAsync(ItemPath(item.Key), new StringContent($$"""{"points":8,"version":{{item.Version}}}""",
            System.Text.Encoding.UTF8, "application/json"), CancellationToken)).EnsureSuccessStatusCode();
        _clock.Now = new DateTimeOffset(2030, 1, 8, 12, 0, 0, TimeSpan.Zero);
        await SweepAsync();

        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM analytics.item_state_daily WHERE item_id = '{item.Id}'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM analytics.item_state_daily WHERE item_id = '{item.Id}' " +
            "AND day = DATE '2030-01-08' AND points = 8 AND captured_at = TIMESTAMPTZ '2030-01-08 12:00:00+00'"));
        // A second sweep the same day keeps the sample it took.
        _clock.Now = new DateTimeOffset(2030, 1, 8, 13, 0, 0, TimeSpan.Zero);
        await SweepAsync();
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM analytics.item_state_daily WHERE item_id = '{item.Id}' " +
            "AND captured_at = TIMESTAMPTZ '2030-01-08 12:00:00+00'"));
    }

    [Fact]
    public async Task an_item_whose_own_team_differs_from_its_sprints_is_sampled_on_the_sprints_teams_day()
    {
        var team = await SetZoneAsync(await TeamAsync(), Brisbane);
        var created = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/",
            new CreateTeamRequest("Utc team", "UTC"), ApiTestContext.Json, CancellationToken);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(CancellationToken));
        var other = (await created.Content.ReadFromJsonAsync<TeamView>(ApiTestContext.Json, CancellationToken))!;
        var item = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Imported", points: 3), team.Id,
            (await CreateSprintAsync(team.Id, new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 12))).Id);
        // What an importer can leave behind: the item on one team, its sprint on another.
        await ExecuteAsync($"UPDATE work.items SET team_id = '{other.Id}' WHERE id = '{item.Id}'");
        _clock.Now = new DateTimeOffset(2030, 1, 7, 23, 30, 0, TimeSpan.Zero);

        await SweepAsync();

        Assert.Equal("2030-01-08", await ScalarAsync<string>($"SELECT day::text FROM analytics.item_state_daily WHERE item_id = '{item.Id}'"));
    }

    [Fact]
    public async Task the_flow_chart_ends_on_the_newest_day_every_team_has_sampled()
    {
        // A Brisbane team in a UTC organization: at 23:30 UTC Brisbane has sampled the 8th,
        // UTC only the 7th, so the 8th would show only some of the project's items.
        await SetZoneAsync(await TeamAsync(), Brisbane);
        _clock.Now = new DateTimeOffset(2030, 1, 7, 23, 30, 0, TimeSpan.Zero);

        var flow = (await Client.GetFromJsonAsync<CumulativeFlowView>($"/api/v1/orgs/work-items/projects/{Project.Key}/flow", ApiTestContext.Json, CancellationToken))!;
        var asked = (await Client.GetFromJsonAsync<CumulativeFlowView>($"/api/v1/orgs/work-items/projects/{Project.Key}/flow?from=2030-01-01&to=2030-01-09", ApiTestContext.Json, CancellationToken))!;

        Assert.Equal(new DateOnly(2030, 1, 7), flow.Days[^1].Day);
        Assert.Equal(new DateOnly(2030, 1, 7), asked.Days[^1].Day);
    }

    // --------------------------------------------------------------------------- helpers

    private async Task SweepAsync() =>
        await ActivatorUtilities.CreateInstance<DailySnapshotService>(Context.Factory.Services, _clock).RunOnceAsync(CancellationToken);

    private async Task<TeamView> SetZoneAsync(TeamView team, string zone)
    {
        var current = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!
            .Single(x => x.Id == team.Id);
        var patched = await Client.PatchAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/{team.Id}",
            new UpdateTeamRequest(null, null, null, null, zone, null, current.Version), ApiTestContext.Json, CancellationToken);
        Assert.True(patched.IsSuccessStatusCode, await patched.Content.ReadAsStringAsync(CancellationToken));
        return (await patched.Content.ReadFromJsonAsync<TeamView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<WorkItemView> GetItemAsync(string key) =>
        (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(key), ApiTestContext.Json, CancellationToken))!;

    private async Task<TeamView> TeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];

    private async Task<SprintView> CreateSprintAsync(Guid teamId, DateOnly startsOn, DateOnly endsOn)
    {
        var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{teamId}/sprints",
            new CreateSprintRequest("Zoned", null, startsOn, endsOn), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<WorkItemView> AssignAsync(WorkItemView item, Guid teamId, Guid sprintId)
    {
        var assigned = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([item.Key], new BulkItemSet(null, null, null, teamId, sprintId, null, null),
                new Dictionary<string, uint> { [item.Key] = item.Version }), ApiTestContext.Json, CancellationToken);
        assigned.EnsureSuccessStatusCode();
        return (await assigned.Content.ReadFromJsonAsync<BulkUpdateItemsResponse>(ApiTestContext.Json, CancellationToken))!.Results.Single().Item!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    /// <summary>The machine's time until a test sets one.</summary>
    private sealed class SwitchableClock : TimeProvider
    {
        public DateTimeOffset? Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now ?? System.GetUtcNow();
    }
}
