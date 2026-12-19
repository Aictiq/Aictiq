using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.IntegrationTests.WorkItems;
using Aictiq.Modules.Analytics;
using Aictiq.Modules.Analytics.Domain;
using Aictiq.Modules.Analytics.Endpoints;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using System.Text.Json;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aictiq.IntegrationTests.Analytics;

[Trait("Category", "Analytics")]
public sealed class SprintMetricsTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    [Fact]
    public async Task burndown_matches_the_daily_snapshot_and_scope_fixture_for_points_and_hours()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        // In the past, so every point is a daily sample rather than a live read or a day ahead.
        var sprint = await CreateSprintAsync(team.Id, new DateOnly(2025, 1, 6), new DateOnly(2025, 1, 11));
        var first = await CreateAsync(WorkItemType.Bug, "First", points: 5, estimateHours: 10, remainingHours: 10);
        var removed = await CreateAsync(WorkItemType.Bug, "Removed", points: 3, estimateHours: 6, remainingHours: 6);
        var added = await CreateAsync(WorkItemType.Bug, "Added", points: 2, estimateHours: 4, remainingHours: 4);

        await SeedFixtureAsync(sprint.Id, first, removed, added);

        var points = await Client.GetFromJsonAsync<SprintBurndownView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/burndown?unit=points", ApiTestContext.Json, CancellationToken);
        var hours = await Client.GetFromJsonAsync<SprintBurndownView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/burndown?unit=hours", ApiTestContext.Json, CancellationToken);

        Assert.NotNull(points); Assert.NotNull(hours);
        Assert.Equal(BurndownUnit.Points, points.Unit);
        Assert.Equal(BurndownUnit.Hours, hours.Unit);
        // The sprint's end date (exclusive) closes it: its sample is where the last day ended.
        Assert.Equal(new DateOnly(2025, 1, 11), points.Days[^1].Day);
        Assert.Equal([8m, 10m, 7m, 7m, 7m, 7m], points.Days.Select(day => day.Scope));
        Assert.Equal([8m, 10m, 7m, 7m, 7m, 7m], points.Days.Select(day => day.Remaining));
        Assert.Equal([16m, 20m, 14m, 14m, 14m, 14m], hours.Days.Select(day => day.Scope));
        Assert.Equal([16m, 20m, 12m, 12m, 12m, 7m], hours.Days.Select(day => day.Remaining));
        Assert.Equal([0m, 0m, 2m, 2m, 2m, 7m], hours.Days.Select(day => day.Completed));
        // Scope on a sample's day is what had been logged before the sample: the item added on
        // the first day shows on the second, next to the sample that first holds it.
        Assert.Equal(10m, points.Days[0].IdealRemaining);
        Assert.Equal(8m, points.Days[1].IdealRemaining);
        Assert.Equal(0m, points.Days[^1].IdealRemaining);
        Assert.Equal(added.Id, Assert.Single(points.Days[1].ScopeChanges).ItemId);
        var change = Assert.Single(points.Days[2].ScopeChanges);
        Assert.False(change.Added); Assert.Equal(3m, change.Value); Assert.Equal(removed.Id, change.ItemId);
    }

    [Theory]
    [InlineData("bulk")]
    [InlineData("patch")]
    [InlineData("transition")]
    public async Task cancelling_work_in_an_open_sprint_takes_it_out_of_the_scope_and_reopening_puts_it_back(string path)
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 12));
        var keep = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Keep", points: 5), team.Id, sprint.Id);
        var drop = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Drop", points: 3), team.Id, sprint.Id);
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var states = (await WorkflowsAsync()).Single(x => x.IsDefault).States;
        var removedState = states.First(x => x.Category == WorkflowStateCategory.Removed).Id;

        await SetStateAsync(path, drop.Key, removedState);
        await DeliverScopeEventsAsync(sprint.Id);
        // A sample of the first day, as a sweep would take it: the cancelled item is not
        // remaining work, and with its cancel in the scope log it is not completed work either.
        await SeedSnapshotsAsync(sprint.Id, new DateOnly(2030, 1, 7), (keep, keep.StateId), (drop, removedState));

        var cancelled = await BurndownAsync(sprint.Id);
        Assert.All(cancelled.Days, day => Assert.Equal(5m, day.Scope));
        Assert.Equal(5m, cancelled.Days[0].Remaining);
        Assert.Equal(0m, cancelled.Days[0].Completed);
        Assert.Equal([SprintScopeChange.Added, SprintScopeChange.Removed], (await WorkScopeLogAsync(drop.Id)).Select(x => x.Change));
        // The sprint still owns the cancelled item: it is cancelled work, not work taken out mid-sprint.
        var report = (await Client.GetFromJsonAsync<SprintReportView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/report", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(SprintItemOutcome.Cancelled, report.Items.Single(x => x.Key == drop.Key).Outcome);
        Assert.Equal(1, report.CancelledItems);
        Assert.Equal(0, report.RemovedAfterStartItems);

        await SetStateAsync(path, drop.Key, drop.StateId);
        await DeliverScopeEventsAsync(sprint.Id);

        Assert.All((await BurndownAsync(sprint.Id)).Days, day => Assert.Equal(8m, day.Scope));
        Assert.Equal([SprintScopeChange.Added, SprintScopeChange.Removed, SprintScopeChange.Added], (await WorkScopeLogAsync(drop.Id)).Select(x => x.Change));
        Assert.Equal(SprintItemOutcome.Open, (await Client.GetFromJsonAsync<SprintReportView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/report", ApiTestContext.Json, CancellationToken))!
            .Items.Single(x => x.Key == drop.Key).Outcome);
    }

    [Fact]
    public async Task a_cancelled_item_moved_between_sprints_is_not_scope_in_either_and_its_re_estimate_is_not_logged()
    {
        var team = await TeamAsync();
        var first = await CreateSprintAsync(team.Id, new DateOnly(2030, 2, 4), new DateOnly(2030, 2, 9));
        var second = await CreateSprintAsync(team.Id, new DateOnly(2030, 2, 11), new DateOnly(2030, 2, 16));
        var item = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Dropped", points: 3), team.Id, first.Id);
        var removedState = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == WorkflowStateCategory.Removed).Id;
        await SetStateAsync("bulk", item.Key, removedState);

        item = await GetItemAsync(item.Key);
        (await Client.PatchAsync(ItemPath(item.Key), Json($$"""{"points":8,"version":{{item.Version}}}"""), CancellationToken)).EnsureSuccessStatusCode();
        await AssignAsync(await GetItemAsync(item.Key), team.Id, second.Id);

        // Added to the first sprint, taken out once by the cancel, and nothing after that.
        var log = await WorkScopeLogAsync(item.Id);
        Assert.Equal([(first.Id, SprintScopeChange.Added), (first.Id, SprintScopeChange.Removed)], log.Select(x => (x.SprintId, x.Change)));
    }

    [Fact]
    public async Task a_completed_sprint_closes_on_its_end_date_keeps_its_carried_over_work_and_leaves_unsampled_days_empty()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, new DateOnly(2025, 1, 6), new DateOnly(2025, 1, 11));
        var done = await CreateAsync(WorkItemType.Bug, "Done", points: 5, estimateHours: 10, remainingHours: 10);
        var open = await CreateAsync(WorkItemType.Bug, "Carried over", points: 3, estimateHours: 6, remainingHours: 6);
        var completedState = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == WorkflowStateCategory.Completed).Id;
        DateTimeOffset At(int day, int hour) => new(2025, 1, day, hour, 0, 0, TimeSpan.Zero);
        // Planned and started a day late, completed early on the 9th with one item unfinished.
        var startedAt = At(7, 10);
        var completedAt = At(9, 15);
        await using (var scope = Context.Factory.Services.CreateAsyncScope())
        {
            using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
            var work = scope.ServiceProvider.GetRequiredService<Aictiq.Modules.WorkItems.WorkItemsDbContext>();
            var row = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(work.Sprints, x => x.Id == sprint.Id, CancellationToken);
            row.State = SprintState.Completed; row.StartedAt = startedAt; row.CompletedAt = completedAt;
            work.SprintScopeLog.Add(new Aictiq.Modules.WorkItems.Domain.SprintScopeLog { OrganizationId = Organization.Id, SprintId = sprint.Id, ItemId = open.Id,
                Change = SprintScopeChange.Removed, Points = 3, RemainingHours = 6, At = completedAt });
            await work.SaveChangesAsync(CancellationToken);
            var analytics = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
            void Scope(WorkItemView item, bool added, decimal points, decimal hours, DateTimeOffset at) => analytics.SprintScopeLog.Add(new Aictiq.Modules.Analytics.Domain.SprintScopeLog
            {
                EventId = Guid.NewGuid(), OrganizationId = Organization.Id, SprintId = sprint.Id, ItemId = item.Id,
                Added = added, Points = points, RemainingHours = hours, At = at
            });
            Scope(done, true, 5, 10, At(7, 9)); Scope(open, true, 3, 6, At(7, 9));
            // The carry-over, recorded by Workers a moment after the completion.
            Scope(open, false, 3, 6, completedAt.AddMilliseconds(5));
            await analytics.SaveChangesAsync(CancellationToken);
        }
        // No sample on the 6th or 7th: the work was only moved in on the 7th, as the sprint started.
        for (var day = 8; day <= 9; day++)
            await SeedSnapshotsAsync(sprint.Id, new DateOnly(2025, 1, day), (done, done.StateId), (open, open.StateId));
        // The sweep missed the 10th. After the completion only the done item is left in the
        // sprint to be sampled, and that sample is the one that misses the carried-over work.
        await SeedSnapshotsAsync(sprint.Id, new DateOnly(2025, 1, 11), (done with { RemainingHours = 0 }, completedState));

        var points = await BurndownAsync(sprint.Id);
        var hours = await BurndownAsync(sprint.Id, "hours");

        Assert.Equal(6, points.Days.Count);
        Assert.Equal(new DateOnly(2025, 1, 11), points.Days[^1].Day);
        Assert.Equal([null, null, 8m, 8m, null, 3m], points.Days.Select(day => day.Remaining));
        // The carry-over at completion is where the sprint ended, not a scope change.
        Assert.Equal([0m, 0m, 8m, 8m, 8m, 8m], points.Days.Select(day => day.Scope));
        Assert.Equal([null, null, 0m, 0m, null, 5m], points.Days.Select(day => day.Completed));
        Assert.Equal([null, null, 16m, 16m, null, 6m], hours.Days.Select(day => day.Remaining));
        Assert.Equal(8m, points.Days[0].IdealRemaining);
        Assert.Equal(0m, points.Days[^1].IdealRemaining);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("re-estimate")]
    public async Task a_cancel_in_the_same_request_as_a_sprint_move_or_re_estimate_nets_out_when_reopened_and_moved_out(string with)
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, new DateOnly(2030, 3, 4), new DateOnly(2030, 3, 9));
        var item = await CreateAsync(WorkItemType.Bug, "Cancelled with another change", points: 3);
        var removedState = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == WorkflowStateCategory.Removed).Id;
        if (with == "move")
        {
            // One bulk request moves the item into the sprint and cancels it: an add and a
            // removal at the same instant.
            item = await GetItemAsync(item.Key);
            (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
                new BulkUpdateItemsRequest([item.Key], new BulkItemSet(removedState, null, null, team.Id, sprint.Id, null, null), new Dictionary<string, uint> { [item.Key] = item.Version }),
                ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        }
        else
        {
            // One PATCH re-estimates and cancels it: the old estimate out, the new one in and
            // out again, all at the same instant.
            item = await AssignAsync(item, team.Id, sprint.Id);
            (await Client.PatchAsync(ItemPath(item.Key), Json($$"""{"points":5,"stateId":"{{removedState}}","version":{{item.Version}}}"""), CancellationToken)).EnsureSuccessStatusCode();
        }
        Assert.Equal(0, Net(await WorkScopeLogAsync(item.Id)));

        await SetStateAsync("patch", item.Key, item.StateId);
        Assert.Equal(1, Net(await WorkScopeLogAsync(item.Id)));

        item = await GetItemAsync(item.Key);
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([item.Key], new BulkItemSet(null, null, null, null, null, null, null, RemoveSprint: true), new Dictionary<string, uint> { [item.Key] = item.Version }),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var log = await WorkScopeLogAsync(item.Id);
        Assert.Equal(0, Net(log));
        Assert.All(log, x => Assert.Equal(sprint.Id, x.SprintId));
        static int Net(IEnumerable<Aictiq.Modules.WorkItems.Domain.SprintScopeLog> rows) => rows.Sum(x => x.Change == SprintScopeChange.Added ? 1 : -1);
    }

    [Fact]
    public async Task a_day_whose_every_item_was_cancelled_has_nothing_left_rather_than_no_value()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, new DateOnly(2025, 2, 3), new DateOnly(2025, 2, 8));
        var item = await CreateAsync(WorkItemType.Bug, "Cancelled on the second day", points: 5);
        await using (var scope = Context.Factory.Services.CreateAsyncScope())
        {
            using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
            var analytics = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
            foreach (var (added, at) in new[] { (true, new DateTimeOffset(2025, 2, 2, 12, 0, 0, TimeSpan.Zero)), (false, new DateTimeOffset(2025, 2, 4, 12, 0, 0, TimeSpan.Zero)) })
                analytics.SprintScopeLog.Add(new Aictiq.Modules.Analytics.Domain.SprintScopeLog { EventId = Guid.NewGuid(), OrganizationId = Organization.Id,
                    SprintId = sprint.Id, ItemId = item.Id, Added = added, Points = 5, At = at });
            await analytics.SaveChangesAsync(CancellationToken);
        }
        // Sampled while it was open; the sweep skips it once it is cancelled.
        await SeedSnapshotsAsync(sprint.Id, new DateOnly(2025, 2, 3), (item, item.StateId));
        await SeedSnapshotsAsync(sprint.Id, new DateOnly(2025, 2, 4), (item, item.StateId));

        var points = await BurndownAsync(sprint.Id);

        Assert.Equal([5m, 5m, 0m, 0m, 0m, 0m], points.Days.Select(day => day.Scope));
        Assert.Equal([5m, 5m, 0m, 0m, 0m, 0m], points.Days.Select(day => day.Remaining));
    }

    [Fact]
    public async Task the_daily_sample_skips_cancelled_work_but_samples_a_reopened_item_again()
    {
        var cancelled = await CreateAsync(WorkItemType.Bug, "Cancelled");
        var reopened = await CreateAsync(WorkItemType.Bug, "Reopened");
        var removedState = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == WorkflowStateCategory.Removed).Id;
        await SetStateAsync("transition", cancelled.Key, removedState);
        await SetStateAsync("transition", reopened.Key, removedState);
        await SetStateAsync("transition", reopened.Key, reopened.StateId);

        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        var sampled = (await scope.ServiceProvider.GetRequiredService<IWorkItemSnapshotSource>().ListAsync(Organization.Id, null, 1000, CancellationToken))
            .Select(x => x.Id).ToList();

        Assert.Contains(reopened.Id, sampled);
        Assert.DoesNotContain(cancelled.Id, sampled);
    }

    [Fact]
    public async Task a_reopened_sprint_completed_again_reports_burns_down_and_counts_velocity_on_its_second_outcome()
    {
        var team = await TeamAsync();
        // Around today, so today's burndown point is read live and holds the carried-over work.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var sprint = await CreateSprintAsync(team.Id, today.AddDays(-3), today.AddDays(4));
        var next = await CreateSprintAsync(team.Id, today.AddDays(4), today.AddDays(11));
        var done = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Done first time", points: 5), team.Id, sprint.Id);
        var later = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Done after the reopen", points: 3), team.Id, sprint.Id);
        var open = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Still open", points: 2), team.Id, sprint.Id);
        var movedOn = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Moved on meanwhile", points: 1), team.Id, sprint.Id);
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var completedState = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == WorkflowStateCategory.Completed).Id;
        await SetStateAsync("bulk", done.Key, completedState);

        // Completed by mistake, three items carried over to the next sprint; one of them is
        // then moved to the backlog, so it is no longer where the completion sent it.
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/complete", new CompleteSprintRequest(next.Id),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var parked = await GetItemAsync(movedOn.Key);
        (await Client.PostAsJsonAsync(ItemPath(parked.Key, "move"), new MoveItemRequest(null, null, null, null, null, parked.Version, RemoveSprint: true),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        Assert.Null((await GetItemAsync(movedOn.Key)).SprintId);

        var reopened = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/reopen", new ReopenSprintRequest(true), ApiTestContext.Json, CancellationToken);
        Assert.True(reopened.IsSuccessStatusCode, await reopened.Content.ReadAsStringAsync(CancellationToken));
        var view = (await reopened.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(SprintState.Active, view.State);
        // What it committed to at its start still holds; the outcome waits for the real completion.
        Assert.Equal(new SprintOutcome(4, 11, null, null, null, null), view.Outcome);
        Assert.Equal(sprint.Id, (await GetItemAsync(later.Key)).SprintId);
        Assert.Equal(sprint.Id, (await GetItemAsync(open.Key)).SprintId);
        Assert.Null((await GetItemAsync(movedOn.Key)).SprintId);
        Assert.Equal(0, (await Client.GetFromJsonAsync<SprintView>($"/api/v1/orgs/work-items/sprints/{next.Id}", ApiTestContext.Json, CancellationToken))!.Progress.TotalItems);
        Assert.Equal(HttpStatusCode.Conflict, (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/reopen",
            new ReopenSprintRequest(), ApiTestContext.Json, CancellationToken)).StatusCode);

        await SetStateAsync("bulk", later.Key, completedState);
        var completed = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/complete", new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true),
            ApiTestContext.Json, CancellationToken);
        completed.EnsureSuccessStatusCode();
        view = (await completed.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(new SprintOutcome(4, 11, 2, 8, 1, 2), view.Outcome);

        // The first completion's carry-over and the pull-back are history inside the sprint now:
        // the pulled-back work counts where it ended, and the item left behind was taken out mid-sprint.
        var report = (await Client.GetFromJsonAsync<SprintReportView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/report", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(view.Outcome, report.Outcome);
        Assert.Equal(SprintItemOutcome.Completed, report.Items.Single(x => x.Key == done.Key).Outcome);
        Assert.Equal(SprintItemOutcome.Completed, report.Items.Single(x => x.Key == later.Key).Outcome);
        Assert.Equal(SprintItemOutcome.CarriedOver, report.Items.Single(x => x.Key == open.Key).Outcome);
        Assert.Equal(SprintItemOutcome.RemovedMidSprint, report.Items.Single(x => x.Key == movedOn.Key).Outcome);
        Assert.Equal((0, 1, 1m), (report.AddedAfterStartItems, report.RemovedAfterStartItems, report.RemovedAfterStartPoints));

        var velocity = (await Client.GetFromJsonAsync<TeamVelocityView>($"/api/v1/orgs/work-items/teams/{team.Id}/velocity", ApiTestContext.Json, CancellationToken))!;
        var counted = Assert.Single(velocity.Sprints, x => x.SprintId == sprint.Id);
        Assert.Equal((11m, 8m), (counted.CommittedPoints, counted.CompletedPoints));
        // Health stands on the second outcome: two done of the three that were left.
        var health = (await Client.GetFromJsonAsync<SprintHealthView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/health", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(66.7m, health.PercentDone);

        // Scope: the three items that ended in the sprint (the carry-over out and the pull-back
        // in net out); left: only the work carried over by the second completion.
        await DeliverScopeEventsAsync(sprint.Id);
        var point = Assert.Single((await BurndownAsync(sprint.Id)).Days, day => day.Remaining is not null);
        Assert.Equal((10m, (decimal?)2m, (decimal?)8m), (point.Scope, point.Remaining, point.Completed));
    }

    private async Task<SprintBurndownView> BurndownAsync(Guid sprintId, string unit = "points") =>
        (await Client.GetFromJsonAsync<SprintBurndownView>($"/api/v1/orgs/work-items/sprints/{sprintId}/burndown?unit={unit}", ApiTestContext.Json, CancellationToken))!;

    private async Task<TeamView> TeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];

    private async Task<WorkItemView> GetItemAsync(string key) =>
        (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(key), ApiTestContext.Json, CancellationToken))!;

    private static StringContent Json(string body) => new(body, System.Text.Encoding.UTF8, "application/json");

    private async Task<WorkItemView> AssignAsync(WorkItemView item, Guid teamId, Guid sprintId)
    {
        var assigned = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([item.Key], new BulkItemSet(null, null, null, teamId, sprintId, null, null),
                new Dictionary<string, uint> { [item.Key] = item.Version }), ApiTestContext.Json, CancellationToken);
        assigned.EnsureSuccessStatusCode();
        return (await assigned.Content.ReadFromJsonAsync<BulkUpdateItemsResponse>(ApiTestContext.Json, CancellationToken))!.Results.Single().Item!;
    }

    /// <summary>Moves an item to a state through one of the paths a cancel or reopen takes.</summary>
    private async Task SetStateAsync(string path, string key, Guid stateId)
    {
        var item = await GetItemAsync(key);
        var response = path switch
        {
            "bulk" => await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
                new BulkUpdateItemsRequest([key], new BulkItemSet(stateId, null, null, null, null, null, null), new Dictionary<string, uint> { [key] = item.Version }),
                ApiTestContext.Json, CancellationToken),
            "patch" => await Client.PatchAsync(ItemPath(key), Json($$"""{"stateId":"{{stateId}}","version":{{item.Version}}}"""), CancellationToken),
            "transition" => await Client.PostAsJsonAsync(ItemPath(key, "transition"), new TransitionRequest(stateId, item.Version), ApiTestContext.Json, CancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        };
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
    }

    /// <summary>Delivers the sprint's staged scope events to the Analytics handler, as Workers would.
    /// The handler's event id key makes a second delivery of the same event harmless.</summary>
    private async Task DeliverScopeEventsAsync(Guid sprintId)
    {
        var events = new List<SprintScopeChanged>();
        await using (var connection = new NpgsqlConnection(Context.ConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using var command = new NpgsqlCommand(
                "SELECT payload FROM shared.outbox_messages WHERE type = @type AND payload::jsonb ->> 'SprintId' = @sprint ORDER BY occurred_at", connection);
            command.Parameters.AddWithValue("type", typeof(SprintScopeChanged).FullName!);
            command.Parameters.AddWithValue("sprint", sprintId.ToString());
            await using var reader = await command.ExecuteReaderAsync(CancellationToken);
            while (await reader.ReadAsync(CancellationToken)) events.Add(JsonSerializer.Deserialize<SprintScopeChanged>(reader.GetString(0))!);
        }
        Assert.NotEmpty(events);
        // Registered only in the Workers host; built here the same way.
        var handlerType = typeof(AnalyticsDbContext).Assembly.GetType("Aictiq.Modules.Analytics.Events.ScopeAnalyticsEventHandler", throwOnError: true)!;
        foreach (var @event in events)
        {
            await using var scope = Context.Factory.Services.CreateAsyncScope();
            var handler = (IDomainEventHandler<SprintScopeChanged>)ActivatorUtilities.CreateInstance(scope.ServiceProvider, handlerType);
            await handler.HandleAsync(@event, CancellationToken);
        }
    }

    private async Task SeedSnapshotsAsync(Guid sprintId, DateOnly day, params (WorkItemView Item, Guid StateId)[] items)
    {
        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        var analytics = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
        foreach (var (item, stateId) in items)
            analytics.ItemStateDaily.Add(new ItemStateDaily
            {
                OrganizationId = Organization.Id, ItemId = item.Id, Day = day, ProjectId = Project.Id, StateId = stateId, SprintId = sprintId,
                Points = item.Points, EstimateHours = item.EstimateHours, RemainingHours = item.RemainingHours,
                CapturedAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(0, 5)), TimeSpan.Zero)
            });
        await analytics.SaveChangesAsync(CancellationToken);
    }

    private async Task<List<Aictiq.Modules.WorkItems.Domain.SprintScopeLog>> WorkScopeLogAsync(Guid itemId)
    {
        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        var db = scope.ServiceProvider.GetRequiredService<Aictiq.Modules.WorkItems.WorkItemsDbContext>();
        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.SprintScopeLog.Where(x => x.ItemId == itemId).OrderBy(x => x.At).ThenByDescending(x => x.Change), CancellationToken);
    }

    private async Task<SprintView> CreateSprintAsync(Guid teamId, DateOnly startsOn, DateOnly endsOn)
    {
        var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{teamId}/sprints",
            new CreateSprintRequest("Metrics", null, startsOn, endsOn), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task SeedFixtureAsync(Guid sprintId, WorkItemView first, WorkItemView removed, WorkItemView added)
    {
        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        var analytics = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
        var day = new DateOnly(2025, 1, 6);
        void Scope(WorkItemView item, bool isAdded, decimal points, decimal hours, int offset) => analytics.SprintScopeLog.Add(new Aictiq.Modules.Analytics.Domain.SprintScopeLog
        {
            EventId = Guid.NewGuid(), OrganizationId = Organization.Id, SprintId = sprintId, ItemId = item.Id,
            Added = isAdded, Points = points, RemainingHours = hours, At = new DateTimeOffset(day.AddDays(offset).ToDateTime(TimeOnly.FromTimeSpan(TimeSpan.FromHours(12))), TimeSpan.Zero)
        });
        void Snapshot(WorkItemView item, int offset, decimal remainingHours) => analytics.ItemStateDaily.Add(new ItemStateDaily
        {
            OrganizationId = Organization.Id, ItemId = item.Id, Day = day.AddDays(offset), ProjectId = Project.Id,
            StateId = item.StateId, SprintId = sprintId, Points = item.Points, EstimateHours = item.EstimateHours,
            RemainingHours = remainingHours, CompletedHours = (item.EstimateHours ?? 0) - remainingHours,
            CapturedAt = new DateTimeOffset(day.AddDays(offset).ToDateTime(new TimeOnly(0, 5)), TimeSpan.Zero)
        });

        // Changes at noon reach the next day's sample: planned the day before the start, one
        // item added on the first day and one taken out on the second.
        Scope(first, true, 5, 10, -1); Scope(removed, true, 3, 6, -1); Scope(added, true, 2, 4, 0); Scope(removed, false, 3, 6, 1);
        Snapshot(first, 0, 10); Snapshot(removed, 0, 6);
        Snapshot(first, 1, 10); Snapshot(removed, 1, 6); Snapshot(added, 1, 4);
        for (var offset = 2; offset < 5; offset++) { Snapshot(first, offset, 8); Snapshot(added, offset, 4); }
        // Work burnt on the last day shows only in the sample taken on the end date.
        Snapshot(first, 5, 3); Snapshot(added, 5, 4);
        await analytics.SaveChangesAsync(CancellationToken);
    }
}
