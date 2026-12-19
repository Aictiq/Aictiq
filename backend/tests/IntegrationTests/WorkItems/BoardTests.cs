using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Authorization;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

[Trait("Category", "Planning")]
public sealed class BoardTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    [Fact]
    public async Task board_columns_with_the_same_state_keep_cards_in_their_dropped_column()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var item = await CreateAsync(WorkItemType.Bug, "Card with a distinct board placement");
        await AssignAsync(team.Id, item); item = await GetAsync(item.Key);
        var initialResponse = await Client.GetAsync($"/api/v1/orgs/work-items/teams/{team.Id}/board", CancellationToken); Assert.True(initialResponse.IsSuccessStatusCode, await initialResponse.Content.ReadAsStringAsync(CancellationToken)); var initial = await initialResponse.Content.ReadFromJsonAsync<BoardView>(ApiTestContext.Json, CancellationToken);
        var workflow = (await WorkflowsAsync()).Single(); var proposed = workflow.States.Single(x => x.Category == WorkflowStateCategory.Proposed); var active = workflow.States.First(x => x.Category == WorkflowStateCategory.Active);
        var config = new UpdateBoardRequest([new BoardColumnConfig("To do", [proposed.Id], null, Guid.Empty), new BoardColumnConfig("In review", [active.Id], null, Guid.Empty), new BoardColumnConfig("Testing", [active.Id], null, Guid.Empty)], null, null, null, initial!.Version);

        var saved = await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/teams/{team.Id}/board", config, ApiTestContext.Json, CancellationToken);

        saved.EnsureSuccessStatusCode();
        var board = (await saved.Content.ReadFromJsonAsync<BoardView>(ApiTestContext.Json, CancellationToken))!;
        var inReview = board.Columns.Single(x => x.Name == "In review"); var testing = board.Columns.Single(x => x.Name == "Testing");
        Assert.Equal(active.Id, Assert.Single(inReview.StateIds)); Assert.Equal(active.Id, Assert.Single(testing.StateIds)); Assert.NotEqual(inReview.Id, testing.Id);
        var moved = await Client.PostAsJsonAsync(ItemPath(item.Key, "board-move"), new BoardMoveRequest(active.Id, null, item.Version, ToColumnId: testing.Id), ApiTestContext.Json, CancellationToken);
        moved.EnsureSuccessStatusCode();
        var rendered = await Client.GetFromJsonAsync<BoardView>($"/api/v1/orgs/work-items/teams/{team.Id}/board", ApiTestContext.Json, CancellationToken);
        Assert.Empty(rendered!.Columns.Single(x => x.Name == "In review").Cards);
        Assert.Equal(item.Key, Assert.Single(rendered.Columns.Single(x => x.Name == "Testing").Cards).Key);
    }

    [Fact]
    public async Task board_move_by_column_name_switches_shared_state_columns_and_transitions_otherwise()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var item = await CreateAsync(WorkItemType.Bug, "Card moved by column name");
        await AssignAsync(team.Id, item); item = await GetAsync(item.Key);
        var boardPath = $"/api/v1/orgs/work-items/teams/{team.Id}/board";
        var initial = (await Client.GetFromJsonAsync<BoardView>(boardPath, ApiTestContext.Json, CancellationToken))!;
        var workflow = (await WorkflowsAsync()).Single(); var proposed = workflow.States.Single(x => x.Category == WorkflowStateCategory.Proposed); var active = workflow.States.First(x => x.Category == WorkflowStateCategory.Active);
        var config = new UpdateBoardRequest([new BoardColumnConfig("To do", [proposed.Id], null, Guid.Empty), new BoardColumnConfig("Developer review", [active.Id], null, Guid.Empty), new BoardColumnConfig("In testing", [active.Id], null, Guid.Empty), new BoardColumnConfig("Twin", [active.Id], null, Guid.Empty), new BoardColumnConfig("twin", [active.Id], null, Guid.Empty)], null, null, null, initial.Version);
        (await Client.PutAsJsonAsync(boardPath, config, ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var board = (await Client.GetFromJsonAsync<BoardView>(boardPath, ApiTestContext.Json, CancellationToken))!;

        var review = await Client.PostAsJsonAsync(ItemPath(item.Key, "board-move"), new BoardMoveRequest(null, null, item.Version, Column: "developer review"), ApiTestContext.Json, CancellationToken);
        Assert.True(review.IsSuccessStatusCode, await review.Content.ReadAsStringAsync(CancellationToken));
        var reviewed = (await review.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(active.Id, reviewed.StateId); Assert.Equal(board.Columns.Single(x => x.Name == "Developer review").Id, reviewed.BoardColumnId);

        var test = await Client.PostAsJsonAsync(ItemPath(item.Key, "board-move"), new BoardMoveRequest(null, null, reviewed.Version, Column: "In testing"), ApiTestContext.Json, CancellationToken);
        test.EnsureSuccessStatusCode();
        var tested = (await test.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(active.Id, tested.StateId); Assert.Equal(board.Columns.Single(x => x.Name == "In testing").Id, tested.BoardColumnId);

        var unknown = await Client.PostAsJsonAsync(ItemPath(item.Key, "board-move"), new BoardMoveRequest(null, null, tested.Version, Column: "Nowhere"), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode); Assert.Contains("not found", await unknown.Content.ReadAsStringAsync(CancellationToken));
        var ambiguous = await Client.PostAsJsonAsync(ItemPath(item.Key, "board-move"), new BoardMoveRequest(null, null, tested.Version, Column: "TWIN"), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode); Assert.Contains("ambiguous", await ambiguous.Content.ReadAsStringAsync(CancellationToken));
        var both = await Client.PostAsJsonAsync(ItemPath(item.Key, "board-move"), new BoardMoveRequest(proposed.Id, null, tested.Version, Column: "To do"), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        Assert.Equal(tested.Version, (await GetAsync(item.Key)).Version);

        var back = await Client.PostAsJsonAsync(ItemPath(item.Key, "board-move"), new BoardMoveRequest(null, null, tested.Version, Column: "To do"), ApiTestContext.Json, CancellationToken);
        back.EnsureSuccessStatusCode();
        var reopened = (await back.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(proposed.Id, reopened.StateId); Assert.Equal(board.Columns.Single(x => x.Name == "To do").Id, reopened.BoardColumnId);
    }

    [Fact]
    public async Task merged_columns_show_cards_and_wip_blocks_a_second_move()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var first = await CreateAsync(WorkItemType.Bug, "First");
        var second = await CreateAsync(WorkItemType.Bug, "Second");
        await AssignAsync(team.Id, first, second);
        first = await GetAsync(first.Key); second = await GetAsync(second.Key);
        var initialResponse = await Client.GetAsync($"/api/v1/orgs/work-items/teams/{team.Id}/board", CancellationToken); Assert.True(initialResponse.IsSuccessStatusCode, await initialResponse.Content.ReadAsStringAsync(CancellationToken)); var initial = await initialResponse.Content.ReadFromJsonAsync<BoardView>(ApiTestContext.Json, CancellationToken);
        var active = (await WorkflowsAsync()).Single().States.Where(x => x.Category == WorkflowStateCategory.Active).ToList();
        var proposed = (await WorkflowsAsync()).Single().States.Single(x => x.Category == WorkflowStateCategory.Proposed);
        var config = new UpdateBoardRequest([new BoardColumnConfig("To do", [proposed.Id], null, Guid.Empty), new BoardColumnConfig("Doing", active.Select(x => x.Id).ToList(), 1, Guid.Empty)], "assignee", null, null, initial!.Version);
        var saved = await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/teams/{team.Id}/board", config, ApiTestContext.Json, CancellationToken);
        saved.EnsureSuccessStatusCode();
        var board = (await saved.Content.ReadFromJsonAsync<BoardView>(ApiTestContext.Json, CancellationToken))!;
        var move = await Client.PostAsJsonAsync(ItemPath(first.Key, "board-move"), new BoardMoveRequest(active[0].Id, null, first.Version), ApiTestContext.Json, CancellationToken);
        move.EnsureSuccessStatusCode();
        var moved = (await move.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
        var blocked = await Client.PostAsJsonAsync(ItemPath(second.Key, "board-move"), new BoardMoveRequest(active[0].Id, moved.Key, second.Version), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var rendered = await Client.GetFromJsonAsync<BoardView>($"/api/v1/orgs/work-items/teams/{team.Id}/board", ApiTestContext.Json, CancellationToken);
        Assert.True(rendered!.Columns.Single(x => x.Name == "Doing").WipExceeded == false);
        Assert.Equal("assignee", rendered.Swimlane);
    }

    [Fact]
    public async Task board_columns_page_cards_in_rank_order_but_count_the_whole_column()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var first = await CreateAsync(WorkItemType.Bug, "First"); var second = await CreateAsync(WorkItemType.Bug, "Second"); var third = await CreateAsync(WorkItemType.Bug, "Third");
        await AssignAsync(team.Id, first, second, third);
        var mine = await GetAsync(third.Key);
        var assigned = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk", new BulkUpdateItemsRequest([mine.Key], new BulkItemSet(null, UserId, null, null, null, null, null), new Dictionary<string, uint> { [mine.Key] = mine.Version }), ApiTestContext.Json, CancellationToken); assigned.EnsureSuccessStatusCode();
        var boardPath = $"/api/v1/orgs/work-items/teams/{team.Id}/board";

        var paged = (await Client.GetFromJsonAsync<BoardView>($"{boardPath}?take=2", ApiTestContext.Json, CancellationToken))!;
        var column = paged.Columns.Single(x => x.Count > 0);
        Assert.Equal(3, column.Count);
        Assert.Equal([first.Key, second.Key], column.Cards.Select(x => x.Key));

        var expanded = (await Client.GetFromJsonAsync<BoardView>($"{boardPath}?take=2&expand={column.Id}:3", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal([first.Key, second.Key, third.Key], expanded.Columns.Single(x => x.Id == column.Id).Cards.Select(x => x.Key));

        var configOnly = (await Client.GetFromJsonAsync<BoardView>($"{boardPath}?take=0", ApiTestContext.Json, CancellationToken))!;
        Assert.Empty(configOnly.Columns.SelectMany(x => x.Cards)); Assert.Equal(3, configOnly.Columns.Single(x => x.Id == column.Id).Count);

        var filtered = (await Client.GetFromJsonAsync<BoardView>($"{boardPath}?assigneeIds={UserId}", ApiTestContext.Json, CancellationToken))!;
        var filteredColumn = filtered.Columns.Single(x => x.Id == column.Id);
        Assert.Equal(1, filteredColumn.Count); Assert.Equal(third.Key, Assert.Single(filteredColumn.Cards).Key);

        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync($"{boardPath}?take=501", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync($"{boardPath}?expand=not-a-column", CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task board_cards_name_their_epic_feature_and_assignee_at_any_depth_also_for_a_guest()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var epic = await CreateAsync(WorkItemType.Epic, "Checkout"); var feature = await CreateAsync(WorkItemType.Feature, "Payments", epic.Id);
        var deep = await CreateAsync(WorkItemType.Story, "Under a feature", feature.Id); var direct = await CreateAsync(WorkItemType.Story, "Under the epic", epic.Id);
        var bug = await CreateAsync(WorkItemType.Bug, "Under a story", deep.Id); var loose = await CreateAsync(WorkItemType.Story, "On its own");
        await AssignAsync(team.Id, deep, direct, bug, loose);
        var leaver = await Context.RegisterAsync($"leaver-{Guid.NewGuid():N}@test.local", "Lena", "Leaver"); await AddMemberAsync(leaver.User.Id, OrgRole.Member);
        var mine = await GetAsync(loose.Key);
        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk", new BulkUpdateItemsRequest([mine.Key], new BulkItemSet(null, leaver.User.Id, null, null, null, null, null), new Dictionary<string, uint> { [mine.Key] = mine.Version }), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        (await Client.DeleteAsync($"/api/v1/orgs/work-items/members/{leaver.User.Id}", CancellationToken)).EnsureSuccessStatusCode();
        var guest = await Context.RegisterAsync($"guest-{Guid.NewGuid():N}@test.local", "Gus", "Guest"); await AddMemberAsync(guest.User.Id, OrgRole.Guest);
        using var guestClient = Context.ClientFor(guest);

        foreach (var client in new[] { Client, guestClient })
        {
            var board = (await client.GetFromJsonAsync<BoardView>($"/api/v1/orgs/work-items/teams/{team.Id}/board", ApiTestContext.Json, CancellationToken))!;
            var cards = board.Columns.SelectMany(x => x.Cards).ToDictionary(x => x.Key);

            var epicRef = new ItemAncestorRef(epic.Key, "Checkout"); var featureRef = new ItemAncestorRef(feature.Key, "Payments");
            Assert.Equal((epicRef, featureRef), (cards[deep.Key].Epic, cards[deep.Key].Feature));
            Assert.Equal((epicRef, featureRef), (cards[bug.Key].Epic, cards[bug.Key].Feature));
            Assert.Equal(epicRef, cards[direct.Key].Epic); Assert.Null(cards[direct.Key].Feature);
            Assert.Null(cards[loose.Key].Epic); Assert.Null(cards[loose.Key].Feature);
            // The assignee has left the organization; the card still names them.
            Assert.Equal(leaver.User.Id, cards[loose.Key].AssigneeId); Assert.Equal("Lena Leaver", cards[loose.Key].AssigneeName);
            Assert.Null(cards[deep.Key].AssigneeName);
        }
    }

    [Fact]
    public async Task board_default_grouping_accepts_every_offered_option_and_refuses_others()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        await WorkflowsAsync(); // A new board takes its columns from the workflow, which this creates.
        var boardPath = $"/api/v1/orgs/work-items/teams/{team.Id}/board";
        foreach (var grouping in new[] { "assignee", "epic", "feature", "label", "priority", "sprint", "none" })
        {
            var current = (await Client.GetFromJsonAsync<BoardView>(boardPath, ApiTestContext.Json, CancellationToken))!;
            var saved = await Client.PutAsJsonAsync(boardPath, new UpdateBoardRequest(null, grouping, null, null, current.Version), ApiTestContext.Json, CancellationToken);
            Assert.True(saved.IsSuccessStatusCode, $"{grouping}: {await saved.Content.ReadAsStringAsync(CancellationToken)}");
            Assert.Equal(grouping, (await Client.GetFromJsonAsync<BoardView>(boardPath, ApiTestContext.Json, CancellationToken))!.Swimlane);
        }
        var version = (await Client.GetFromJsonAsync<BoardView>(boardPath, ApiTestContext.Json, CancellationToken))!.Version;
        var refused = await Client.PutAsJsonAsync(boardPath, new UpdateBoardRequest(null, "component", null, null, version), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode); Assert.Contains("swimlane", await refused.Content.ReadAsStringAsync(CancellationToken));
    }

    [Fact]
    public async Task taskboard_aggregates_task_hours_under_its_story_and_keeps_unparented_tasks()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var sprint = await CreateSprintAsync(team.Id);
        var epic = await CreateAsync(WorkItemType.Epic, "Epic"); var feature = await CreateAsync(WorkItemType.Feature, "Feature", epic.Id);
        var story = await CreateAsync(WorkItemType.Story, "Story", feature.Id); var task = await CreateAsync(WorkItemType.Task, "Task", story.Id, estimateHours: 3);
        var offSprintStory = await CreateAsync(WorkItemType.Story, "Off sprint parent", feature.Id); var loose = await CreateAsync(WorkItemType.Task, "Loose", offSprintStory.Id, estimateHours: 2);
        await AssignAsync(team.Id, story, task, loose);
        var scoped = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk", new BulkUpdateItemsRequest([story.Key, task.Key, loose.Key], new BulkItemSet(null, null, null, null, sprint.Id, null, null), new Dictionary<string, uint> { [story.Key] = (await GetAsync(story.Key)).Version, [task.Key] = (await GetAsync(task.Key)).Version, [loose.Key] = (await GetAsync(loose.Key)).Version }), ApiTestContext.Json, CancellationToken); scoped.EnsureSuccessStatusCode();
        var board = await Client.GetFromJsonAsync<TaskboardView>($"/api/v1/orgs/work-items/sprints/{sprint.Id}/taskboard", ApiTestContext.Json, CancellationToken);
        Assert.Equal(3, Assert.Single(board!.Rows).RemainingHours);
        Assert.Equal(2, board.UnparentedTasks.Sum(x => x.RemainingHours));
    }

    [Fact]
    public async Task taskboard_shows_the_team_board_columns_and_a_drop_by_column_picks_an_allowed_state()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        var sprint = await CreateSprintAsync(team.Id);
        var story = await CreateAsync(WorkItemType.Story, "Story"); var task = await CreateAsync(WorkItemType.Task, "Task", story.Id, estimateHours: 3);
        await AssignAsync(team.Id, story, task);
        var scoped = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk", new BulkUpdateItemsRequest([story.Key, task.Key], new BulkItemSet(null, null, null, null, sprint.Id, null, null), new Dictionary<string, uint> { [story.Key] = (await GetAsync(story.Key)).Version, [task.Key] = (await GetAsync(task.Key)).Version }), ApiTestContext.Json, CancellationToken); scoped.EnsureSuccessStatusCode();
        var workflow = (await WorkflowsAsync()).Single(); var review = workflow.States.Single(x => x.Name == "In Review"); var resolved = workflow.States.Single(x => x.Name == "Resolved");
        var boardPath = $"/api/v1/orgs/work-items/teams/{team.Id}/board";
        var initial = (await Client.GetFromJsonAsync<BoardView>(boardPath, ApiTestContext.Json, CancellationToken))!;
        // One column for two states: a drop by column must pick the state the workflow allows.
        var columns = initial.Columns.Where(x => !x.StateIds.Contains(review.Id) && !x.StateIds.Contains(resolved.Id))
            .Select(x => new BoardColumnConfig(x.Name, x.StateIds, x.WipLimit, x.Id)).Append(new BoardColumnConfig("Review", [resolved.Id, review.Id], null, Guid.Empty)).ToList();
        (await Client.PutAsJsonAsync(boardPath, new UpdateBoardRequest(columns, null, null, null, initial.Version), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var transitions = workflow.States.Where(x => x.Id != resolved.Id).Select(x => new WorkflowTransitionInput(null, x.Id)).ToList();
        (await Client.PutAsJsonAsync(WorkflowPath(workflow.Id), new ReplaceWorkflowRequest(workflow.Name, workflow.States.Select(x => new WorkflowStateInput(x.Id, x.Name, x.Category, x.Position, x.Color, x.IsInitial, null)).ToList(), transitions, workflow.Version), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var taskboardPath = $"/api/v1/orgs/work-items/sprints/{sprint.Id}/taskboard";

        var byColumn = (await Client.GetFromJsonAsync<TaskboardView>($"{taskboardPath}?columns=board", ApiTestContext.Json, CancellationToken))!;
        var row = Assert.Single(byColumn.Rows);
        var reviewCell = row.Cells.Single(x => x.Name == "Review");
        Assert.Equal(columns.Count, row.Cells.Count);
        Assert.Empty(reviewCell.Tasks);
        Assert.Equal(task.Key, Assert.Single(row.Cells, x => x.Tasks.Count > 0).Tasks.Single().Key);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync($"{taskboardPath}?columns=states", CancellationToken)).StatusCode);

        var moved = await Client.PostAsJsonAsync(ItemPath(task.Key, "board-move"), new BoardMoveRequest(null, null, (await GetAsync(task.Key)).Version, ToColumnId: reviewCell.ColumnId), ApiTestContext.Json, CancellationToken);
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync(CancellationToken));
        var after = await GetAsync(task.Key);
        Assert.Equal(review.Id, after.StateId);
        Assert.Equal(reviewCell.ColumnId, after.BoardColumnId);
        var refreshed = (await Client.GetFromJsonAsync<TaskboardView>($"{taskboardPath}?columns=board", ApiTestContext.Json, CancellationToken))!;
        var cell = Assert.Single(refreshed.Rows).Cells.Single(x => x.Name == "Review");
        Assert.Equal(task.Key, Assert.Single(cell.Tasks).Key);
        Assert.Equal(3, cell.RemainingHours);
        var unknown = await Client.PostAsJsonAsync(ItemPath(task.Key, "board-move"), new BoardMoveRequest(null, null, after.Version, ToColumnId: Guid.NewGuid()), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    private async Task AssignAsync(Guid teamId, params WorkItemView[] items)
    {
        var versions = items.ToDictionary(x => x.Key, x => x.Version);
        var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/bulk", new BulkUpdateItemsRequest(items.Select(x => x.Key).ToList(), new BulkItemSet(null, null, null, teamId, null, null, null), versions), ApiTestContext.Json, CancellationToken); response.EnsureSuccessStatusCode();
    }
    private async Task AddMemberAsync(string userId, OrgRole role)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString); await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory) VALUES (@org, @user, @role, now(), false)", connection);
        command.Parameters.AddWithValue("org", Organization.Id); command.Parameters.AddWithValue("user", userId); command.Parameters.AddWithValue("role", (short)role);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }
    private async Task<SprintView> CreateSprintAsync(Guid teamId) { var response = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{teamId}/sprints", new CreateSprintRequest("Sprint", null, new DateOnly(2030, 1, 1), new DateOnly(2030, 1, 8)), ApiTestContext.Json, CancellationToken); response.EnsureSuccessStatusCode(); return (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!; }
    private async Task<WorkItemView> GetAsync(string key) => (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(key), ApiTestContext.Json, CancellationToken))!;
}
