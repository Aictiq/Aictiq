using System.Net;
using System.Net.Http.Json;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Paging;

namespace Aictiq.IntegrationTests.WorkItems;

[Trait("Category", "Planning")]
public sealed class BacklogRankingTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    [Fact]
    public async Task move_persists_an_order_that_every_client_reads_the_same_way()
    {
        var first = await CreateAsync(WorkItemType.Bug, "First");
        var middle = await CreateAsync(WorkItemType.Bug, "Middle");
        var last = await CreateAsync(WorkItemType.Bug, "Last");

        var response = await Client.PostAsJsonAsync(ItemPath(last.Key, "move"),
            new MoveItemRequest(null, first.Key, null, null, null, last.Version), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();

        var list = await Client.GetFromJsonAsync<PagedResult<WorkItemView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/items/", ApiTestContext.Json, CancellationToken);
        Assert.Equal([last.Key, first.Key, middle.Key], list!.Items.Take(3).Select(x => x.Key));
        var tree = await Client.GetFromJsonAsync<List<BacklogNode>>($"/api/v1/orgs/work-items/projects/{Project.Key}/backlog?level=epic", ApiTestContext.Json, CancellationToken);
        Assert.Equal(last.Key, tree![0].Item.Key);
    }

    [Fact]
    public async Task a_move_without_neighbours_puts_the_item_last_not_in_the_middle()
    {
        var first = await CreateAsync(WorkItemType.Bug, "First");
        var middle = await CreateAsync(WorkItemType.Bug, "Middle");
        var last = await CreateAsync(WorkItemType.Bug, "Last");
        (await Client.PostAsJsonAsync(ItemPath(last.Key, "move"),
            new MoveItemRequest(null, first.Key, null, null, null, last.Version), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        // A drop on a folded sprint, a sprint picker, the CLI and MCP send no neighbours.
        var moved = await Client.PostAsJsonAsync(ItemPath(first.Key, "move"),
            new MoveItemRequest(null, null, null, null, null, first.Version), ApiTestContext.Json, CancellationToken);
        moved.EnsureSuccessStatusCode();

        var list = await Client.GetFromJsonAsync<PagedResult<WorkItemView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/items/", ApiTestContext.Json, CancellationToken);
        Assert.Equal([last.Key, middle.Key, first.Key], list!.Items.Select(x => x.Key).Where(x => x == first.Key || x == middle.Key || x == last.Key));
    }

    [Fact]
    public async Task team_backlog_lists_an_unplanned_item_once_when_the_team_has_no_active_or_next_sprint()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var created = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/",
            new CreateWorkItemRequest(WorkItemType.Epic, "Unplanned epic", null, null, null, null, team.Id, null, null, null, null, null, null, null),
            ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();

        var backlog = await Client.GetFromJsonAsync<TeamBacklogView>($"/api/v1/orgs/work-items/teams/{team.Id}/backlog", ApiTestContext.Json, CancellationToken);

        Assert.Empty(backlog!.Sprints);
        Assert.Single(backlog.Backlog);
    }
    [Fact]
    public async Task team_backlog_pages_a_section_as_a_tree_prefix_but_counts_the_whole_section()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var epic = await CreateInTeamAsync(WorkItemType.Epic, "Epic", team.Id, null);
        var story = await CreateInTeamAsync(WorkItemType.Story, "Standalone story", team.Id, null);
        var child = await CreateInTeamAsync(WorkItemType.Story, "Story under the epic", team.Id, epic.Id);
        var path = $"/api/v1/orgs/work-items/teams/{team.Id}/backlog";

        // The child ranks after the standalone story, but it is drawn under its epic, so the
        // first page of two is the epic and its child - never a child without its parent.
        var paged = (await Client.GetFromJsonAsync<TeamBacklogView>($"{path}?take=2", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(3, paged.BacklogCount);
        Assert.Equal([epic.Key, child.Key], paged.Backlog.Select(x => x.Key));

        var expanded = (await Client.GetFromJsonAsync<TeamBacklogView>($"{path}?take=2&expand=backlog:3", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal([epic.Key, story.Key, child.Key], expanded.Backlog.Select(x => x.Key));

        var countsOnly = (await Client.GetFromJsonAsync<TeamBacklogView>($"{path}?take=0", ApiTestContext.Json, CancellationToken))!;
        Assert.Empty(countsOnly.Backlog); Assert.Equal(3, countsOnly.BacklogCount); Assert.Empty(countsOnly.Sprints);

        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync($"{path}?take=2001", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync($"{path}?expand=sideways:5", CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task team_backlog_has_a_paged_section_for_every_open_sprint_active_first_then_by_start()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        // Created out of order: the sections follow the dates, not the creation order.
        var third = await CreateSprintAsync(team.Id, "Sprint 4", new DateOnly(2032, 3, 29), new DateOnly(2032, 4, 12));
        var first = await CreateSprintAsync(team.Id, "Sprint 2", new DateOnly(2032, 3, 1), new DateOnly(2032, 3, 15));
        var second = await CreateSprintAsync(team.Id, "Sprint 3", new DateOnly(2032, 3, 15), new DateOnly(2032, 3, 29));
        var completed = await CreateSprintAsync(team.Id, "Sprint 0", new DateOnly(2032, 2, 2), new DateOnly(2032, 2, 16));
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{completed.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{completed.Id}/complete", new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var active = await CreateSprintAsync(team.Id, "Sprint 1", new DateOnly(2032, 2, 16), new DateOnly(2032, 3, 1));
        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{active.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();

        var story = await CreateAsync(WorkItemType.Story, "Planned three ahead", points: 3);
        var task = await CreateAsync(WorkItemType.Task, "Its task", story.Id, estimateHours: 5);
        var other = await CreateAsync(WorkItemType.Story, "Two ahead", points: 5);
        var cancelled = await CreateAsync(WorkItemType.Story, "Dropped", points: 8);
        var unplanned = await CreateAsync(WorkItemType.Bug, "Still in the backlog", points: 2);
        await MoveToSprintAsync(story, third.Id);
        await MoveToSprintAsync(other, second.Id);
        await MoveToSprintAsync(cancelled, second.Id);
        var removed = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == WorkflowStateCategory.Removed);
        cancelled = (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(cancelled.Key), ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([cancelled.Key], new BulkItemSet(removed.Id, null, null, null, null, null, null), new Dictionary<string, uint> { [cancelled.Key] = cancelled.Version }),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var path = $"/api/v1/orgs/work-items/teams/{team.Id}/backlog";

        var backlog = (await Client.GetFromJsonAsync<TeamBacklogView>(path, ApiTestContext.Json, CancellationToken))!;

        // The completed sprint is history, not a section.
        Assert.Equal([active.Id, first.Id, second.Id, third.Id], backlog.Sprints.Select(x => x.Id));
        Assert.Equal(SprintState.Active, backlog.Sprints[0].State);
        Assert.Equal("Sprint 4", backlog.Sprints[3].Name);
        // The story's open task followed it three sprints ahead.
        Assert.Equal([story.Key, task.Key], backlog.Sprints[3].Items.Select(x => x.Key));
        Assert.Equal(2, backlog.Sprints[3].Count); Assert.Equal(3, backlog.Sprints[3].Points); Assert.Equal(5, backlog.Sprints[3].RemainingHours);
        // A cancelled item is still listed but its estimate is out of the totals.
        Assert.Equal(2, backlog.Sprints[2].Count); Assert.Equal(5, backlog.Sprints[2].Points);
        Assert.Equal(0, backlog.Sprints[1].Count);
        Assert.Equal([unplanned.Key], backlog.Backlog.Select(x => x.Key)); Assert.Equal(2, backlog.BacklogPoints);

        // Each section pages on its own, named by sprint id.
        var paged = (await Client.GetFromJsonAsync<TeamBacklogView>($"{path}?take=0&expand={third.Id}:1", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal([story.Key], paged.Sprints[3].Items.Select(x => x.Key)); Assert.Equal(2, paged.Sprints[3].Count);
        Assert.Empty(paged.Sprints[2].Items); Assert.Equal(2, paged.Sprints[2].Count);
        Assert.Empty(paged.Backlog); Assert.Equal(1, paged.BacklogCount);
        // A sprint that has closed since the page was loaded is no error: its section is gone.
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync($"{path}?expand={Guid.NewGuid()}:10", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync($"{path}?expand=current:10", CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task an_item_created_without_a_team_lands_on_the_default_team_backlog_and_board()
    {
        var teams = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams", ApiTestContext.Json, CancellationToken))!;
        var team = teams.Single(x => x.IsDefault);
        // What the Items page sends: a type and a title, nothing about teams.
        var bug = await CreateAsync(WorkItemType.Bug, "Bug from Items");
        var story = await CreateAsync(WorkItemType.Story, "Story from Items");
        var epic = await CreateAsync(WorkItemType.Epic, "Epic from Items");
        var other = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/teams", new CreateTeamRequest("Other", "OTH"), ApiTestContext.Json, CancellationToken);
        Assert.True(other.IsSuccessStatusCode, await other.Content.ReadAsStringAsync(CancellationToken));
        var otherTeam = (await other.Content.ReadFromJsonAsync<TeamView>(ApiTestContext.Json, CancellationToken))!;
        var parent = await CreateInTeamAsync(WorkItemType.Story, "Other team's story", otherTeam.Id, null);
        var task = await CreateAsync(WorkItemType.Task, "Task follows its parent", parent.Id);

        Assert.Equal(team.Id, bug.TeamId); Assert.Equal(team.Id, story.TeamId);
        Assert.Equal(team.Id, epic.TeamId);
        Assert.Equal(otherTeam.Id, task.TeamId);

        var backlog = (await Client.GetFromJsonAsync<TeamBacklogView>($"/api/v1/orgs/work-items/teams/{team.Id}/backlog", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal([bug.Key, story.Key, epic.Key], backlog.Backlog.Select(x => x.Key));
        var board = await Client.GetAsync($"/api/v1/orgs/work-items/teams/{team.Id}/board", CancellationToken);
        var body = await board.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(board.IsSuccessStatusCode, body);
        Assert.Contains(bug.Key, body); Assert.Contains(story.Key, body);
    }

    [Fact]
    public async Task features_inherit_the_parent_team_and_an_explicit_team_wins()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/teams",
            new CreateTeamRequest("Portfolio", "PORT"), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();
        var otherTeam = (await response.Content.ReadFromJsonAsync<TeamView>(ApiTestContext.Json, CancellationToken))!;
        var epic = await CreateInTeamAsync(WorkItemType.Epic, "Other team's epic", otherTeam.Id, null);
        var feature = await CreateAsync(WorkItemType.Feature, "Inherits epic team", epic.Id);
        var story = await CreateAsync(WorkItemType.Story, "Nested story", feature.Id);
        var explicitFeature = await CreateInTeamAsync(WorkItemType.Feature, "Explicit team", team.Id, epic.Id);

        Assert.Equal(otherTeam.Id, feature.TeamId);
        Assert.Equal(otherTeam.Id, story.TeamId);
        Assert.Equal(team.Id, explicitFeature.TeamId);
        var backlog = (await Client.GetFromJsonAsync<TeamBacklogView>($"/api/v1/orgs/work-items/teams/{otherTeam.Id}/backlog", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal([epic.Key, feature.Key, story.Key], backlog.Backlog.Select(x => x.Key));
        Assert.Equal(epic.Id, backlog.Backlog.Single(x => x.Key == feature.Key).ParentId);
        Assert.Equal(feature.Id, backlog.Backlog.Single(x => x.Key == story.Key).ParentId);

        // A deliberately unteamed parent still falls back to the project's default.
        var clear = await Client.PatchAsJsonAsync(ItemPath(epic.Key),
            new { teamId = (Guid?)null, version = epic.Version }, ApiTestContext.Json, CancellationToken);
        clear.EnsureSuccessStatusCode();
        var fallback = await CreateAsync(WorkItemType.Feature, "Default team fallback", epic.Id);
        Assert.Equal(team.Id, fallback.TeamId);
    }

    private async Task<SprintView> CreateSprintAsync(Guid teamId, string name, DateOnly startsOn, DateOnly endsOn)
    {
        var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{teamId}/sprints", new CreateSprintRequest(name, null, startsOn, endsOn), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task MoveToSprintAsync(WorkItemView item, Guid sprintId)
    {
        var response = await Client.PostAsJsonAsync(ItemPath(item.Key, "move"), new MoveItemRequest(null, null, sprintId, null, null, item.Version), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
    }

    private async Task<WorkItemView> CreateInTeamAsync(WorkItemType type, string title, Guid teamId, Guid? parentId)
    {
        var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/",
            new CreateWorkItemRequest(type, title, null, null, null, null, teamId, parentId, null, null, null, null, null, null), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
    }
}
