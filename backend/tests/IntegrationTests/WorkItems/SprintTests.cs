using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Analytics;
using Aictiq.Modules.Analytics.Domain;
using Aictiq.Modules.Analytics.Endpoints;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Aictiq.IntegrationTests.WorkItems;

[Trait("Category", "Planning")]
public sealed class SprintTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    [Fact]
    public async Task planned_sprint_starts_once_and_completion_carries_unfinished_work_to_the_next_sprint()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var first = await CreateSprintAsync(team.Id, "Sprint 1", new DateOnly(2030, 1, 1), new DateOnly(2030, 1, 8));
        var second = await CreateSprintAsync(team.Id, "Sprint 2", new DateOnly(2030, 1, 8), new DateOnly(2030, 1, 15));
        var item = await CreateAsync(WorkItemType.Bug, "Carry me over");

        var assigned = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([item.Key], new BulkItemSet(null, null, null, team.Id, first.Id, null, null), new Dictionary<string, uint> { [item.Key] = item.Version }), ApiTestContext.Json, CancellationToken);
        assigned.EnsureSuccessStatusCode();

        var started = await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{first.Id}/start", null, CancellationToken);
        started.EnsureSuccessStatusCode();
        var raced = await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{first.Id}/start", null, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, raced.StatusCode);

        var completed = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{first.Id}/complete", new CompleteSprintRequest(second.Id), ApiTestContext.Json, CancellationToken);
        completed.EnsureSuccessStatusCode();
        var moved = await Client.GetFromJsonAsync<WorkItemView>(ItemPath(item.Key), ApiTestContext.Json, CancellationToken);
        Assert.Equal(second.Id, moved!.SprintId);
    }

    [Fact]
    public async Task a_sprint_can_be_read_back_by_id_alone_and_hides_from_non_members()
    {
        // A sprint id travels without its team - in a link, a CLI argument, an agent's
        // notes - so reading one back must not require knowing which team owns it.
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var sprint = await CreateSprintAsync(team.Id, "Readable", new DateOnly(2030, 5, 6), new DateOnly(2030, 5, 20));

        var read = await Client.GetFromJsonAsync<SprintView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}", ApiTestContext.Json, CancellationToken);

        Assert.NotNull(read);
        Assert.Equal(sprint.Id, read.Id);
        Assert.Equal("Readable", read.Name);
        Assert.Equal(team.Id, read.TeamId);
        Assert.Equal(SprintState.Planned, read.State);

        // An unknown id is a 404, not a 403 - the same answer as one belonging elsewhere.
        var missing = await Client.GetAsync($"/api/v1/orgs/work-items/sprints/{Guid.NewGuid()}", CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task database_rejects_overlapping_team_sprints()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        await CreateSprintAsync(team.Id, "First", new DateOnly(2030, 2, 1), new DateOnly(2030, 2, 8));
        var overlap = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{team.Id}/sprints",
            new CreateSprintRequest("Overlap", null, new DateOnly(2030, 2, 7), new DateOnly(2030, 2, 14)), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
    }

    [Fact]
    public async Task capacity_uses_working_days_and_compares_assigned_remaining_hours()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var roster = await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/{team.Id}/members/{UserId}",
            new UpdateTeamMemberRequest(false, null), ApiTestContext.Json, CancellationToken);
        roster.EnsureSuccessStatusCode();
        var sprint = await CreateSprintAsync(team.Id, "Capacity", new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 14));
        var item = await CreateAsync(WorkItemType.Bug, "Capacity work", remainingHours: 18);
        await AssignAsync(item, team.Id, sprint.Id, UserId);

        var initial = await Client.GetFromJsonAsync<SprintCapacityView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/capacity", ApiTestContext.Json, CancellationToken);
        Assert.NotNull(initial);
        Assert.Equal(5, initial.WorkingDays);
        Assert.Equal(40, initial.CapacityHours);
        Assert.Equal(18, initial.AssignedRemainingHours);
        Assert.Equal(45, initial.UtilizationPercent);

        var updated = await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/capacity",
            new UpdateSprintCapacityRequest([new SprintCapacityMemberRequest(UserId, 6, 1)]), ApiTestContext.Json, CancellationToken);
        updated.EnsureSuccessStatusCode();
        var capacity = await updated.Content.ReadFromJsonAsync<SprintCapacityView>(ApiTestContext.Json, CancellationToken);
        Assert.Equal(24, capacity!.CapacityHours);
        Assert.Equal(75, capacity.UtilizationPercent);
        Assert.Equal(1, capacity.Members[0].DaysOff);
    }

    [Fact]
    public async Task velocity_uses_scope_that_existed_when_the_sprint_started()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var completedSprint = await CreateSprintAsync(team.Id, "Velocity one", new DateOnly(2030, 2, 4), new DateOnly(2030, 2, 11));
        var committed = await CreateAsync(WorkItemType.Bug, "Committed", points: 8);
        committed = await AssignAsync(committed, team.Id, completedSprint.Id, UserId);
        await SeedAnalyticsScopeAsync(completedSprint.Id, committed.Id, true, 8, DateTimeOffset.UtcNow.AddMinutes(-2));
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{completedSprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();

        var addedLater = await CreateAsync(WorkItemType.Bug, "Added after start", points: 13);
        await AssignAsync(addedLater, team.Id, completedSprint.Id, UserId);
        await SeedAnalyticsScopeAsync(completedSprint.Id, addedLater.Id, true, 13, DateTimeOffset.UtcNow.AddDays(1));
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{completedSprint.Id}/complete",
            new CompleteSprintRequest(null, true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        var next = await CreateSprintAsync(team.Id, "Velocity next", new DateOnly(2030, 2, 11), new DateOnly(2030, 2, 18));
        var planned = await CreateAsync(WorkItemType.Bug, "Planned", points: 10);
        await AssignAsync(planned, team.Id, next.Id, UserId);
        var velocity = await Client.GetFromJsonAsync<TeamVelocityView>($"/api/v1/orgs/work-items/teams/{team.Id}/velocity?last=6", ApiTestContext.Json, CancellationToken);

        Assert.NotNull(velocity);
        Assert.Single(velocity.Sprints);
        Assert.Equal(8, velocity.Sprints[0].CommittedPoints);
        Assert.Equal(0, velocity.Sprints[0].CompletedPoints);
        Assert.Equal(0, velocity.AverageVelocity);
        Assert.Equal(next.Id, velocity.Forecast!.SprintId);
        Assert.Equal(10, velocity.Forecast.ScopePoints);
        Assert.Equal(-10, velocity.Forecast.DifferencePoints);
    }

    [Fact]
    public async Task an_archived_project_s_sprints_board_and_dashboards_are_read_only()
    {
        // Sprint and board routes name a team or a sprint rather than a project, so the
        // project filter could not close them; archiving has to anyway.
        var created = await Client.PostAsJsonAsync("/api/v1/orgs/work-items/projects",
            new CreateProjectRequest("Archived planning", "ARCP", null, null, null, null), ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();
        var team = (await Client.GetFromJsonAsync<List<TeamView>>("/api/v1/orgs/work-items/projects/ARCP/teams/", ApiTestContext.Json, CancellationToken))![0];
        var sprint = await CreateSprintAsync(team.Id, "Frozen", new DateOnly(2031, 1, 6), new DateOnly(2031, 1, 13));
        var board = (await Client.GetFromJsonAsync<BoardView>($"/api/v1/orgs/work-items/teams/{team.Id}/board", ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsync("/api/v1/orgs/work-items/projects/ARCP/archive", null, CancellationToken)).EnsureSuccessStatusCode();

        foreach (var response in new[]
        {
            await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{team.Id}/sprints", new CreateSprintRequest("Another", null, new DateOnly(2031, 2, 3), new DateOnly(2031, 2, 10)), ApiTestContext.Json, CancellationToken),
            await Client.PatchAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}", new UpdateSprintRequest("Renamed", null, null, null, null, sprint.Version), ApiTestContext.Json, CancellationToken),
            await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken),
            await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/capacity", new UpdateSprintCapacityRequest([]), ApiTestContext.Json, CancellationToken),
            await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/teams/{team.Id}/board", new UpdateBoardRequest(null, "none", null, null, board.Version), ApiTestContext.Json, CancellationToken),
            await Client.PostAsJsonAsync("/api/v1/orgs/work-items/projects/ARCP/dashboards", new DashboardRequest("Mine",
                [new DashboardWidget("w", "markdown", 0, 0, 4, 3, System.Text.Json.JsonDocument.Parse("{}").RootElement)], false, null), ApiTestContext.Json, CancellationToken),
        })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("project-archived", await response.Content.ReadAsStringAsync(CancellationToken));
        }

        var unchanged = await Client.GetFromJsonAsync<SprintView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}", ApiTestContext.Json, CancellationToken);
        Assert.Equal(SprintState.Planned, unchanged!.State);
        Assert.Equal("Frozen", unchanged.Name);
    }

    [Fact]
    public async Task completing_carries_open_work_to_a_new_next_sprint_keeps_cancelled_work_and_records_the_outcome()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, "Sprint 7", new DateOnly(2030, 3, 4), new DateOnly(2030, 3, 18));
        var done = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Done", points: 5), team.Id, sprint.Id, UserId);
        var open = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Open", points: 3), team.Id, sprint.Id, UserId);
        var cancelled = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Cancelled", points: 2), team.Id, sprint.Id, UserId);
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        await SetStateAsync(done, WorkflowStateCategory.Completed);
        await SetStateAsync(cancelled, WorkflowStateCategory.Removed);

        var both = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/complete",
            new CompleteSprintRequest(null, true, true), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        var completed = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/complete",
            new CompleteSprintRequest(null, MoveUnfinishedToNextSprint: true), ApiTestContext.Json, CancellationToken);
        completed.EnsureSuccessStatusCode();
        var view = (await completed.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;

        // Cancelled work is closed: it neither follows the team nor holds progress below 100%.
        Assert.Equal(new SprintOutcome(3, 10, 1, 5, 1, 3), view.Outcome);
        Assert.Equal(1, view.Progress.TotalItems);
        var sprints = (await Client.GetFromJsonAsync<List<SprintView>>($"/api/v1/orgs/work-items/teams/{team.Id}/sprints", ApiTestContext.Json, CancellationToken))!;
        var next = Assert.Single(sprints, x => x.State == SprintState.Planned);
        Assert.Equal("Sprint 8", next.Name);
        Assert.Equal(new DateOnly(2030, 3, 18), next.StartsOn);
        Assert.Equal(next.Id, (await GetItemAsync(open.Key)).SprintId);
        Assert.Equal(sprint.Id, (await GetItemAsync(cancelled.Key)).SprintId);

        var report = (await Client.GetFromJsonAsync<SprintReportView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/report", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(SprintItemOutcome.Completed, report.Items.Single(x => x.Key == done.Key).Outcome);
        Assert.Equal(SprintItemOutcome.CarriedOver, report.Items.Single(x => x.Key == open.Key).Outcome);
        Assert.Equal(SprintItemOutcome.Cancelled, report.Items.Single(x => x.Key == cancelled.Key).Outcome);
        Assert.Equal(1, report.CancelledItems);
        Assert.Equal(0, report.AddedAfterStartItems);
        // The cancel took its estimate out of the scope, but it is cancelled work, not work removed mid-sprint.
        Assert.Equal(0, report.RemovedAfterStartItems);
        Assert.Equal([SprintScopeChange.Added, SprintScopeChange.Removed], (await ScopeLogAsync(cancelled.Id)).Select(x => x.Change));

        // A partial edit of finished sprint history is not a team change, so it is allowed.
        var finished = await GetItemAsync(done.Key);
        var reestimated = await PatchJsonAsync(done.Key, $$"""{"points":8,"version":{{finished.Version}}}""");
        Assert.Equal((sprint.Id, (decimal?)8), (reestimated.SprintId, reestimated.Points));
    }

    [Fact]
    public async Task a_cancelled_item_reopened_straight_into_completed_puts_its_hours_back_into_scope()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, "Sprint 9", new DateOnly(2030, 5, 6), new DateOnly(2030, 5, 20));
        var bug = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Cancelled, then done", estimateHours: 4), team.Id, sprint.Id, UserId);
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        await SetStateAsync(bug, WorkflowStateCategory.Removed);

        await SetStateAsync(bug, WorkflowStateCategory.Completed);

        Assert.Equal(0, (await GetItemAsync(bug.Key)).RemainingHours);
        // The re-added entry carries the work the item had, which its completion then burns
        // down, not the 0 the completion set in the same save.
        Assert.Equal([(SprintScopeChange.Added, (decimal?)4), (SprintScopeChange.Removed, 4), (SprintScopeChange.Added, 4)],
            (await ScopeLogAsync(bug.Id)).Select(x => (x.Change, x.RemainingHours)));
    }

    [Fact]
    public async Task only_the_latest_completed_sprint_reopens_while_none_is_active_and_carried_over_work_stays_where_it_went()
    {
        var team = await TeamAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var sprint = await CreateSprintAsync(team.Id, "Closed too soon", today.AddDays(-2), today.AddDays(5));
        var next = await CreateSprintAsync(team.Id, "After it", today.AddDays(5), today.AddDays(12));
        var open = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Unfinished", points: 3), team.Id, sprint.Id, UserId);
        string Reopen(Guid id) => $"/api/v1/orgs/work-items/sprints/{id}/reopen";
        async Task<Aictiq.Modules.WorkItems.Domain.Sprint> RowAsync()
        {
            await using var scope = Context.Factory.Services.CreateAsyncScope();
            using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
            var db = scope.ServiceProvider.GetRequiredService<Aictiq.Modules.WorkItems.WorkItemsDbContext>();
            return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Sprints, x => x.Id == sprint.Id, CancellationToken);
        }

        Assert.Equal(HttpStatusCode.Conflict, (await Client.PostAsJsonAsync(Reopen(sprint.Id), new ReopenSprintRequest(), ApiTestContext.Json, CancellationToken)).StatusCode);
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        await using (var scope = Context.Factory.Services.CreateAsyncScope())
        {
            // The ending reminder went out before the mistaken completion.
            using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
            var db = scope.ServiceProvider.GetRequiredService<Aictiq.Modules.WorkItems.WorkItemsDbContext>();
            var row = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Sprints, x => x.Id == sprint.Id, CancellationToken);
            row.EndingReminderSentAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(CancellationToken);
        }
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/complete", new CompleteSprintRequest(next.Id), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        // Without the pull-back, carried-over work stays where it went.
        var reopened = await Client.PostAsJsonAsync(Reopen(sprint.Id), new ReopenSprintRequest(), ApiTestContext.Json, CancellationToken);
        Assert.True(reopened.IsSuccessStatusCode, await reopened.Content.ReadAsStringAsync(CancellationToken));
        var view = (await reopened.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((SprintState.Active, new SprintOutcome(1, 3, null, null, null, null)), (view.State, view.Outcome));
        Assert.Equal(next.Id, (await GetItemAsync(open.Key)).SprintId);
        var stored = await RowAsync();
        // The dates are unchanged, so the reminder already sent still stands: no second one.
        Assert.Null(stored.CompletedAt);
        Assert.NotNull(stored.EndingReminderSentAt);
        // Left behind, the item reads as taken out during the sprint, not as carried over.
        var report = (await Client.GetFromJsonAsync<SprintReportView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/report", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(SprintItemOutcome.RemovedMidSprint, report.Items.Single(x => x.Key == open.Key).Outcome);
        // A reopened sprint is the active one; a second reopen has nothing to undo.
        Assert.Equal(HttpStatusCode.Conflict, (await Client.PostAsJsonAsync(Reopen(sprint.Id), new ReopenSprintRequest(), ApiTestContext.Json, CancellationToken)).StatusCode);

        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/complete", new CompleteSprintRequest(next.Id), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{next.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        // The team runs another sprint: one active sprint at a time.
        Assert.Equal(HttpStatusCode.Conflict, (await Client.PostAsJsonAsync(Reopen(sprint.Id), new ReopenSprintRequest(true), ApiTestContext.Json, CancellationToken)).StatusCode);
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{next.Id}/complete", new CompleteSprintRequest(null, true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        // A later sprint has run on this one's history, so it no longer reopens; the latest does.
        Assert.Equal(HttpStatusCode.Conflict, (await Client.PostAsJsonAsync(Reopen(sprint.Id), new ReopenSprintRequest(), ApiTestContext.Json, CancellationToken)).StatusCode);
        Assert.Equal(SprintState.Completed, (await RowAsync()).State);
        (await Client.PostAsJsonAsync(Reopen(next.Id), new ReopenSprintRequest(), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task points_estimated_after_planning_are_what_the_sprint_committed_to()
    {
        // Teams drag work in first and estimate in planning; the commitment is the estimate at start.
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, "Estimate later", new DateOnly(2030, 4, 1), new DateOnly(2030, 4, 15));
        var item = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Unestimated"), team.Id, sprint.Id, UserId);
        await SetPointsAsync(item, 8);
        var started = await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken);
        started.EnsureSuccessStatusCode();
        var view = (await started.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(1, view.Outcome!.CommittedItems);
        Assert.Equal(8, view.Outcome.CommittedPoints);

        var added = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Mid-sprint", points: 3), team.Id, sprint.Id, UserId);
        var report = (await Client.GetFromJsonAsync<SprintReportView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/report", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(1, report.AddedAfterStartItems);
        Assert.True(report.Items.Single(x => x.Key == added.Key).AddedAfterStart);
        Assert.False(report.Items.Single(x => x.Key == item.Key).AddedAfterStart);
    }

    [Fact]
    public async Task an_active_sprint_can_be_renamed_and_extended_and_a_planned_one_deleted()
    {
        var team = await TeamAsync();
        var active = await CreateSprintAsync(team.Id, "Running", new DateOnly(2030, 6, 3), new DateOnly(2030, 6, 17));
        var planned = await CreateSprintAsync(team.Id, "Later", new DateOnly(2030, 6, 24), new DateOnly(2030, 7, 8));
        var item = await AssignAsync(await CreateAsync(WorkItemType.Bug, "Planned work"), team.Id, planned.Id, UserId);
        active = (await (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{active.Id}/start", null, CancellationToken)).Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;

        var renamed = await Client.PatchAsJsonAsync($"/api/v1/orgs/work-items/sprints/{active.Id}",
            new UpdateSprintRequest("Running late", "Ship the importer", null, new DateOnly(2030, 6, 21), null, active.Version), ApiTestContext.Json, CancellationToken);
        renamed.EnsureSuccessStatusCode();
        active = (await renamed.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(("Running late", "Ship the importer", new DateOnly(2030, 6, 21)), (active.Name, active.Goal, active.EndsOn));

        var restart = await Client.PatchAsJsonAsync($"/api/v1/orgs/work-items/sprints/{active.Id}",
            new UpdateSprintRequest(null, null, new DateOnly(2030, 6, 4), null, null, active.Version), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, restart.StatusCode);
        var overlapping = await Client.PatchAsJsonAsync($"/api/v1/orgs/work-items/sprints/{active.Id}",
            new UpdateSprintRequest(null, null, null, new DateOnly(2030, 6, 30), null, active.Version), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, overlapping.StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await Client.DeleteAsync($"/api/v1/orgs/work-items/sprints/{active.Id}", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"/api/v1/orgs/work-items/sprints/{planned.Id}", CancellationToken)).StatusCode);
        Assert.Null((await GetItemAsync(item.Key)).SprintId);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"/api/v1/orgs/work-items/sprints/{planned.Id}", CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task a_sprint_started_early_can_move_to_its_start_day_and_keep_its_length()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, "Early", new DateOnly(2032, 3, 8), new DateOnly(2032, 3, 22));
        await AssignAsync(await CreateAsync(WorkItemType.Bug, "Committed work"), team.Id, sprint.Id, UserId);

        var backwards = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start",
            new StartSprintRequest(new DateOnly(2032, 3, 10), new DateOnly(2032, 3, 10)), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, backwards.StatusCode);

        var started = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start",
            new StartSprintRequest(new DateOnly(2032, 3, 3), new DateOnly(2032, 3, 17)), ApiTestContext.Json, CancellationToken);
        started.EnsureSuccessStatusCode();
        var view = (await started.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((SprintState.Active, new DateOnly(2032, 3, 3), new DateOnly(2032, 3, 17), 14), (view.State, view.StartsOn, view.EndsOn, view.DaysLeft));
        Assert.Equal(1, view.Outcome?.CommittedItems);
    }

    [Fact]
    public async Task new_start_dates_that_overlap_another_sprint_refuse_the_start_and_no_body_keeps_the_plan()
    {
        var team = await TeamAsync();
        var late = await CreateSprintAsync(team.Id, "Late", new DateOnly(2032, 4, 5), new DateOnly(2032, 4, 19));
        var next = await CreateSprintAsync(team.Id, "Next", new DateOnly(2032, 4, 19), new DateOnly(2032, 5, 3));

        var overlapping = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{late.Id}/start",
            new StartSprintRequest(new DateOnly(2032, 4, 9), new DateOnly(2032, 4, 23)), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, overlapping.StatusCode);
        var unchanged = await Client.GetFromJsonAsync<SprintView>($"/api/v1/orgs/work-items/sprints/{late.Id}", ApiTestContext.Json, CancellationToken);
        Assert.Equal((SprintState.Planned, late.StartsOn, late.EndsOn), (unchanged!.State, unchanged.StartsOn, unchanged.EndsOn));

        var started = await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{late.Id}/start", null, CancellationToken);
        started.EnsureSuccessStatusCode();
        var view = (await started.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((SprintState.Active, late.StartsOn, late.EndsOn), (view.State, view.StartsOn, view.EndsOn));
        Assert.Equal(SprintState.Planned, (await Client.GetFromJsonAsync<SprintView>($"/api/v1/orgs/work-items/sprints/{next.Id}", ApiTestContext.Json, CancellationToken))!.State);
    }

    [Fact]
    public async Task a_story_and_its_task_planned_together_in_bulk_both_take_the_whole_set()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, "Together", new DateOnly(2030, 9, 16), new DateOnly(2030, 9, 30));
        var story = await CreateAsync(WorkItemType.Story, "Planned with its task");
        var task = await CreateAsync(WorkItemType.Task, "Planned with its story", story.Id);
        story = await GetItemAsync(story.Key);

        // The parent first, as a list shows it: its move takes the task along, which must not
        // turn the task's own entry into a conflict that skips the assignee.
        var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([story.Key, task.Key], new BulkItemSet(null, UserId, null, team.Id, sprint.Id, null, null),
                new Dictionary<string, uint> { [story.Key] = story.Version, [task.Key] = task.Version }), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();
        var results = (await response.Content.ReadFromJsonAsync<BulkUpdateItemsResponse>(ApiTestContext.Json, CancellationToken))!.Results;

        Assert.Equal([story.Key, task.Key], results.Select(x => x.Key));
        Assert.All(results, x => Assert.Equal(200, x.Status));
        var moved = await GetItemAsync(task.Key);
        Assert.Equal((sprint.Id, UserId), (moved.SprintId, moved.AssigneeId));
        Assert.Equal(sprint.Id, (await GetItemAsync(story.Key)).SprintId);
    }

    [Fact]
    public async Task tasks_follow_their_story_into_and_out_of_sprints()
    {
        var team = await TeamAsync();
        var first = await CreateSprintAsync(team.Id, "Tasks one", new DateOnly(2030, 8, 5), new DateOnly(2030, 8, 19));
        var second = await CreateSprintAsync(team.Id, "Tasks two", new DateOnly(2030, 8, 19), new DateOnly(2030, 9, 2));
        var story = await AssignAsync(await CreateAsync(WorkItemType.Story, "Story"), team.Id, first.Id, UserId);
        var task = await CreateAsync(WorkItemType.Task, "Task", story.Id);
        Assert.Equal(first.Id, task.SprintId);
        // The taskboard row carries the story itself, so it can be closed there.
        var board = await Client.GetFromJsonAsync<TaskboardView>($"/api/v1/orgs/work-items/sprints/{first.Id}/taskboard", ApiTestContext.Json, CancellationToken);
        var row = Assert.Single(board!.Rows);
        Assert.Equal(story.Key, row.Parent!.Key);
        Assert.Contains(row.Cells.SelectMany(x => x.Tasks), x => x.Key == task.Key);

        story = await GetItemAsync(story.Key);
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/items/{story.Key}/move", new MoveItemRequest(null, null, second.Id, null, null, story.Version), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        Assert.Equal(second.Id, (await GetItemAsync(task.Key)).SprintId);

        story = await GetItemAsync(story.Key);
        var backlog = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([story.Key], new BulkItemSet(null, null, null, null, null, null, null, RemoveSprint: true), new Dictionary<string, uint> { [story.Key] = story.Version }), ApiTestContext.Json, CancellationToken);
        backlog.EnsureSuccessStatusCode();
        Assert.Null((await GetItemAsync(story.Key)).SprintId);
        Assert.Null((await GetItemAsync(task.Key)).SprintId);
    }

    [Fact]
    public async Task capacity_without_a_user_is_a_validation_error()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, "No user", new DateOnly(2030, 10, 7), new DateOnly(2030, 10, 21));
        var response = await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/capacity",
            new UpdateSprintCapacityRequest([new SprintCapacityMemberRequest(null, 6, 0)]), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("Sprint 7", "Sprint 8")]
    [InlineData("Sprint 09", "Sprint 10")]
    [InlineData("Q3 kickoff", "CORE 2030-01-01")]
    public void the_next_sprint_counts_on_from_the_last_one(string name, string expected) =>
        Assert.Equal(expected, SprintEndpoints.NextName(name, "CORE", new DateOnly(2030, 1, 1)));

    [Fact]
    public async Task a_partial_patch_changes_only_the_fields_it_names_and_rescopes_only_the_points()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, "Partial", new DateOnly(2030, 3, 4), new DateOnly(2030, 3, 18));
        var epic = await CreateAsync(WorkItemType.Epic, "Partial epic");
        var bug = await CreateAsync(WorkItemType.Bug, "Partial bug", parentId: epic.Id, points: 2, remainingHours: 5, estimateHours: 6);
        bug = await AssignAsync(bug, team.Id, sprint.Id, UserId);
        bug = await PatchJsonAsync(bug.Key, $$"""{"dueDate":"2030-03-10","version":{{bug.Version}}}""");
        var logged = await ScopeLogAsync(bug.Id);

        var patched = await PatchJsonAsync(bug.Key, $$"""{"points":4,"version":{{bug.Version}}}""");

        Assert.Equal(4, patched.Points);
        Assert.Equal(team.Id, patched.TeamId);
        Assert.Equal(sprint.Id, patched.SprintId);
        Assert.Equal(epic.Id, patched.ParentId);
        Assert.Equal(UserId, patched.AssigneeId);
        Assert.Equal(6, patched.EstimateHours);
        Assert.Equal(5, patched.RemainingHours);
        Assert.Equal(new DateOnly(2030, 3, 10), patched.DueDate);
        Assert.Equal(bug.Title, patched.Title);
        Assert.Equal(bug.Priority, patched.Priority);
        // Only the rescope: the old figure out, the new one in, and no removal from the sprint.
        var rescoped = (await ScopeLogAsync(bug.Id)).Skip(logged.Count).ToList();
        Assert.Equal([(SprintScopeChange.Added, (decimal?)4), (SprintScopeChange.Removed, 2)], rescoped.Select(x => (x.Change, x.Points)));
        Assert.All(rescoped, x => Assert.Equal(sprint.Id, x.SprintId));
    }

    [Fact]
    public async Task an_explicit_null_clears_a_field_and_a_whole_record_patch_still_assigns_every_field()
    {
        var team = await TeamAsync();
        var sprint = await CreateSprintAsync(team.Id, "Clearing", new DateOnly(2030, 4, 1), new DateOnly(2030, 4, 15));
        var epic = await CreateAsync(WorkItemType.Epic, "Clearing epic");
        var bug = await CreateAsync(WorkItemType.Bug, "Clearing bug", parentId: epic.Id, points: 3, remainingHours: 4);
        bug = await AssignAsync(bug, team.Id, sprint.Id, UserId);

        var cleared = await PatchJsonAsync(bug.Key, $$"""{"assigneeId":null,"remainingHours":null,"parentId":null,"version":{{bug.Version}}}""");
        Assert.Null(cleared.AssigneeId);
        Assert.Null(cleared.RemainingHours);
        Assert.Null(cleared.ParentId);
        Assert.Equal(3, cleared.Points);
        Assert.Equal(team.Id, cleared.TeamId);
        Assert.Equal(sprint.Id, cleared.SprintId);
        var logged = await ScopeLogAsync(bug.Id);

        // Leaving the team still leaves its sprint, and the sprint logs the removal.
        var teamless = await PatchJsonAsync(bug.Key, $$"""{"teamId":null,"version":{{cleared.Version}}}""");
        Assert.Null(teamless.TeamId);
        Assert.Null(teamless.SprintId);
        var removed = Assert.Single((await ScopeLogAsync(bug.Id)).Skip(logged.Count));
        Assert.Equal((SprintScopeChange.Removed, sprint.Id), (removed.Change, removed.SprintId));

        // A null is validated like any other value: a Task cannot be cut loose from its parent.
        var task = await CreateAsync(WorkItemType.Task, "Needs its parent", parentId: bug.Id);
        var orphaned = await Client.PatchAsync(ItemPath(task.Key), Json($$"""{"parentId":null,"version":{{task.Version}}}"""), CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, orphaned.StatusCode);
        Assert.Equal(bug.Id, (await GetItemAsync(task.Key)).ParentId);

        // The SPA and CLI send the whole record: every field is assigned, nulls included.
        var whole = await Client.PatchAsJsonAsync(ItemPath(bug.Key), new UpdateWorkItemRequest(teamless.Type, "Renamed", null, null, teamless.Priority,
            UserId, team.Id, epic.Id, 5, null, 2, null, null, null, teamless.Version), ApiTestContext.Json, CancellationToken);
        Assert.True(whole.IsSuccessStatusCode, await whole.Content.ReadAsStringAsync(CancellationToken));
        var replaced = (await whole.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(("Renamed", UserId, team.Id, epic.Id, (decimal?)5, (decimal?)2), (replaced.Title, replaced.AssigneeId, replaced.TeamId, replaced.ParentId, replaced.Points, replaced.RemainingHours));
        var nulls = await Client.PatchAsJsonAsync(ItemPath(bug.Key), new UpdateWorkItemRequest(replaced.Type, replaced.Title, null, null, replaced.Priority,
            null, null, null, null, null, null, null, null, null, replaced.Version), ApiTestContext.Json, CancellationToken);
        Assert.True(nulls.IsSuccessStatusCode, await nulls.Content.ReadAsStringAsync(CancellationToken));
        var emptied = (await nulls.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((null, null, null, null, null), (emptied.AssigneeId, emptied.TeamId, emptied.ParentId, emptied.Points, emptied.RemainingHours));

        var dated = await PatchJsonAsync(bug.Key, $$"""{"dueDate":"2030-05-01","version":{{emptied.Version}}}""");
        Assert.Equal(new DateOnly(2030, 5, 1), dated.DueDate);
        Assert.Null((await PatchJsonAsync(bug.Key, $$"""{"dueDate":null,"version":{{dated.Version}}}""")).DueDate);

        // A body without a version is malformed, not a stale write.
        var unversioned = await Client.PatchAsync(ItemPath(bug.Key), Json("""{"points":1}"""), CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, unversioned.StatusCode);
    }

    private static StringContent Json(string body) => new(body, System.Text.Encoding.UTF8, "application/json");

    private async Task<WorkItemView> PatchJsonAsync(string key, string body)
    {
        var response = await Client.PatchAsync(ItemPath(key), Json(body), CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<List<Aictiq.Modules.WorkItems.Domain.SprintScopeLog>> ScopeLogAsync(Guid itemId)
    {
        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        var db = scope.ServiceProvider.GetRequiredService<Aictiq.Modules.WorkItems.WorkItemsDbContext>();
        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.SprintScopeLog.Where(x => x.ItemId == itemId).OrderBy(x => x.At).ThenBy(x => x.Change), CancellationToken);
    }

    private async Task<TeamView> TeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];

    private async Task<WorkItemView> GetItemAsync(string key) =>
        (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(key), ApiTestContext.Json, CancellationToken))!;

    private async Task SetStateAsync(WorkItemView item, WorkflowStateCategory category)
    {
        var state = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == category);
        item = await GetItemAsync(item.Key);
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([item.Key], new BulkItemSet(state.Id, null, null, null, null, null, null), new Dictionary<string, uint> { [item.Key] = item.Version }), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
    }

    private async Task SetPointsAsync(WorkItemView item, decimal points)
    {
        item = await GetItemAsync(item.Key);
        (await Client.PatchAsJsonAsync(ItemPath(item.Key), new UpdateWorkItemRequest(item.Type, item.Title, item.DescriptionMarkdown, item.StateId, item.Priority,
            item.AssigneeId, item.TeamId, item.ParentId, points, item.EstimateHours, item.RemainingHours, item.CompletedHours, item.DueDate, null, item.Version), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
    }

    private async Task<SprintView> CreateSprintAsync(Guid teamId, string name, DateOnly startsOn, DateOnly endsOn)
    {
        var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{teamId}/sprints", new CreateSprintRequest(name, null, startsOn, endsOn), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<WorkItemView> AssignAsync(WorkItemView item, Guid teamId, Guid sprintId, string assigneeId)
    {
        var assigned = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([item.Key], new BulkItemSet(null, assigneeId, null, teamId, sprintId, null, null),
                new Dictionary<string, uint> { [item.Key] = item.Version }), ApiTestContext.Json, CancellationToken);
        assigned.EnsureSuccessStatusCode();
        return (await assigned.Content.ReadFromJsonAsync<BulkUpdateItemsResponse>(ApiTestContext.Json, CancellationToken))!.Results.Single().Item!;
    }

    private async Task SeedAnalyticsScopeAsync(Guid sprintId, Guid itemId, bool added, decimal points, DateTimeOffset at)
    {
        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        var analytics = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
        analytics.SprintScopeLog.Add(new Aictiq.Modules.Analytics.Domain.SprintScopeLog { EventId = Guid.NewGuid(), OrganizationId = Organization.Id,
            SprintId = sprintId, ItemId = itemId, Added = added, Points = points, At = at });
        await analytics.SaveChangesAsync(CancellationToken);
    }
}
