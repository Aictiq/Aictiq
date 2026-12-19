using System.Net.Http.Json;
using System.Text.Json;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Authorization;

namespace Aictiq.IntegrationTests.Mcp;

public sealed partial class McpTests
{
    [Fact]
    public async Task agents_plan_start_and_complete_a_sprint_under_the_rest_rules()
    {
        var project = await CreateProjectAsync("SPR");
        var story = await CreateItemAsync(project, "Story", WorkItemType.Story);
        var task = await CreateItemAsync(project, "Task under the story", WorkItemType.Task, story.Id);
        var bug = await CreateItemAsync(project, "Open bug");
        var finished = await CreateItemAsync(project, "Bug that gets done");
        await AssignToColleagueAsync(finished);
        var team = story.TeamId!.Value;
        await using var client = await ConnectAsync();

        var first = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = team, ["name"] = "Sprint 1", ["startsOn"] = "2030-01-07", ["endsOn"] = "2030-01-21", ["goal"] = "Ship it",
        }));
        Assert.Contains("conflict", Text(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = team, ["name"] = "Overlapping", ["startsOn"] = "2030-01-14", ["endsOn"] = "2030-01-28",
        })), StringComparison.Ordinal);
        var backwards = await CallAsync(client, "create_sprint", new()
        {
            ["team"] = team, ["name"] = "Backwards", ["startsOn"] = "2030-03-01", ["endsOn"] = "2030-02-01",
        });
        Assert.True(backwards.IsError);
        Assert.Contains("end date", Text(backwards), StringComparison.Ordinal);

        // Planning before the start: there is no current sprint yet, and next is the planned one.
        Assert.Contains("no active sprint", Text(await CallAsync(client, "move_item", new()
        {
            ["key"] = story.Key, ["version"] = story.Version, ["sprint"] = "current",
        })), StringComparison.Ordinal);
        var planned = Json(await CallAsync(client, "move_item", new()
        {
            ["key"] = story.Key, ["version"] = story.Version, ["sprint"] = "next",
        }));
        Assert.Equal(first, planned.GetProperty("sprint").GetGuid());
        Assert.Equal(first, (await GetItemAsync(story.Key)).SprintId);
        Assert.Equal(first, (await GetItemAsync(task.Key)).SprintId);
        // A sprint alone leaves assignees as they are.
        Assert.Equal("2", Text(await CallAsync(client, "bulk_update", new()
        {
            ["project"] = project.Key, ["keys"] = new[] { bug.Key, finished.Key }, ["sprint"] = "next",
        })));
        Assert.Equal(first, (await GetItemAsync(bug.Key)).SprintId);
        Assert.Equal(_colleagueId, (await GetItemAsync(finished.Key)).AssigneeId);

        Assert.Equal(first, SprintId(await CallAsync(client, "start_sprint", new() { ["id"] = first })));
        var second = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = team, ["name"] = "Sprint 2", ["startsOn"] = "2030-01-21", ["endsOn"] = "2030-02-04",
        }));
        Assert.Contains("conflict", Text(await CallAsync(client, "start_sprint", new() { ["id"] = second })), StringComparison.Ordinal);
        Assert.Equal(SprintState.Planned, (await GetSprintAsync(second)).State);

        var done = await GetItemAsync(finished.Key);
        Assert.Contains("version", Text(await CallAsync(client, "transition_item", new()
        {
            ["key"] = done.Key, ["version"] = done.Version, ["toState"] = "Closed",
        })), StringComparison.Ordinal);
        var unsupported = await CallAsync(client, "complete_sprint", new() { ["id"] = first, ["moveUnfinishedTo"] = "somewhere" });
        Assert.True(unsupported.IsError);
        Assert.Equal(SprintState.Active, (await GetSprintAsync(first)).State);

        Assert.Equal(first, SprintId(await CallAsync(client, "complete_sprint", new() { ["id"] = first, ["moveUnfinishedTo"] = "next" })));
        Assert.Equal(SprintState.Completed, (await GetSprintAsync(first)).State);
        foreach (var carried in new[] { story, task, bug }) Assert.Equal(second, (await GetItemAsync(carried.Key)).SprintId);
        Assert.Equal(first, (await GetItemAsync(done.Key)).SprintId);

        var report = Json(await CallAsync(client, "get_sprint_report", new() { ["id"] = first }));
        Assert.Equal(first, report.GetProperty("sprintId").GetGuid());
        Assert.Equal(4, report.GetProperty("items").GetArrayLength());
        Assert.Equal(1, report.GetProperty("outcome").GetProperty("completedItems").GetInt32());
        Assert.Equal(3, report.GetProperty("outcome").GetProperty("carriedOverItems").GetInt32());

        // Finished work of a completed sprint stays in it, through either tool.
        var closed = await GetItemAsync(done.Key);
        Assert.Contains("stays in it", Text(await CallAsync(client, "move_item", new()
        {
            ["key"] = closed.Key, ["version"] = closed.Version, ["sprint"] = "backlog",
        })), StringComparison.Ordinal);
        var bulk = Text(await CallAsync(client, "bulk_update", new()
        {
            ["project"] = project.Key, ["keys"] = new[] { closed.Key, bug.Key }, ["sprint"] = "backlog",
        }));
        Assert.Contains("1 updated", bulk, StringComparison.Ordinal);
        Assert.Contains($"{closed.Key}: ", bulk, StringComparison.Ordinal);
        Assert.Equal(first, (await GetItemAsync(closed.Key)).SprintId);
        Assert.Null((await GetItemAsync(bug.Key)).SprintId);

        // Reopened by mistake: the carried-over story comes back with its task; the bug was
        // moved on since, to the backlog, so it stays there.
        var reopened = Json(await CallAsync(client, "reopen_sprint", new() { ["id"] = first, ["pullBackCarriedOver"] = true }));
        Assert.Equal("Active", reopened.GetProperty("state").GetString(), ignoreCase: true);
        // The recorded outcome is cleared (MCP leaves null fields out).
        Assert.False(reopened.GetProperty("outcome").TryGetProperty("completedItems", out var completedItems) && completedItems.ValueKind != JsonValueKind.Null);
        foreach (var back in new[] { story, task }) Assert.Equal(first, (await GetItemAsync(back.Key)).SprintId);
        Assert.Null((await GetItemAsync(bug.Key)).SprintId);
        Assert.Contains("conflict", Text(await CallAsync(client, "reopen_sprint", new() { ["id"] = first })), StringComparison.Ordinal);
    }

    [Fact]
    public async Task move_item_plans_a_sprint_and_a_column_together_and_resolves_sprint_ids()
    {
        var project = await CreateProjectAsync("SPC");
        var item = await CreateItemAsync(project, "Planned and placed");
        var other = await CreateTeamAsync(project, "Other team", "OTH");
        await ConfigureBoardAsync(item, new BoardColumnConfig("Ready", [item.StateId], null, Guid.NewGuid()));
        await using var client = await ConnectAsync();
        var sprint = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = item.TeamId, ["name"] = "Sprint A", ["startsOn"] = "2031-01-06", ["endsOn"] = "2031-01-20",
        }));
        var foreign = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = other.Id, ["name"] = "Their sprint", ["startsOn"] = "2031-01-06", ["endsOn"] = "2031-01-20",
        }));

        var refused = await CallAsync(client, "move_item", new()
        {
            ["key"] = item.Key, ["version"] = item.Version, ["sprint"] = foreign.ToString(),
        });
        Assert.True(refused.IsError);
        Assert.Contains("item's team", Text(refused), StringComparison.Ordinal);
        Assert.Contains("current, next, backlog", Text(await CallAsync(client, "move_item", new()
        {
            ["key"] = item.Key, ["version"] = item.Version, ["sprint"] = "later",
        })), StringComparison.Ordinal);

        var moved = Json(await CallAsync(client, "move_item", new()
        {
            ["key"] = item.Key, ["version"] = item.Version, ["sprint"] = sprint.ToString(), ["column"] = "Ready",
        }));
        Assert.Equal(sprint, moved.GetProperty("sprint").GetGuid());
        Assert.Equal("Ready", moved.GetProperty("column").GetString());
        var after = await GetItemAsync(item.Key);
        Assert.Equal(sprint, after.SprintId);
        Assert.Equal(after.Version, moved.GetProperty("version").GetUInt32());

        var back = Json(await CallAsync(client, "move_item", new()
        {
            ["key"] = item.Key, ["version"] = after.Version, ["sprint"] = "backlog",
        }));
        Assert.Equal("backlog", back.GetProperty("sprint").GetString());
        Assert.Null((await GetItemAsync(item.Key)).SprintId);
    }

    [Fact]
    public async Task sprint_tools_refuse_guests_outsiders_read_tokens_and_archived_projects()
    {
        var project = await CreateProjectAsync("SPG");
        var item = await CreateItemAsync(project, "Guarded");
        var team = item.TeamId!.Value;
        await using var owner = await ConnectAsync();
        var sprint = SprintId(await CallAsync(owner, "create_sprint", new()
        {
            ["team"] = team, ["name"] = "Guarded sprint", ["startsOn"] = "2032-01-05", ["endsOn"] = "2032-01-19",
        }));

        var guest = await _context.RegisterAsync("sprint-guest@mcp.test", "Sprint", "Guest");
        await AddMemberAsync(guest.User.Id, OrgRole.Guest);
        await using var guestClient = await ConnectAsync(await CreateTokenAsync(_context.ClientFor(guest), [Scopes.Mcp, Scopes.Read, Scopes.Write]));
        // A guest can see the project, so they are told why rather than that it is missing.
        Assert.Contains(ManageRefusal, Text(await CallAsync(guestClient, "create_sprint", new()
        {
            ["team"] = team, ["name"] = "By a guest", ["startsOn"] = "2032-02-02", ["endsOn"] = "2032-02-16",
        })), StringComparison.Ordinal);
        Assert.Contains(ManageRefusal, Text(await CallAsync(guestClient, "start_sprint", new() { ["id"] = sprint })), StringComparison.Ordinal);
        Assert.Contains("not found or no access", Text(await CallAsync(guestClient, "bulk_update", new()
        {
            ["project"] = project.Key, ["keys"] = new[] { item.Key }, ["sprint"] = "next",
        })), StringComparison.Ordinal);

        var hidden = await CreateProjectAsync("SPH", ProjectVisibility.Private);
        var hiddenItem = await CreateItemAsync(hidden, "Private");
        var hiddenSprint = SprintId(await CallAsync(owner, "create_sprint", new()
        {
            ["team"] = hiddenItem.TeamId, ["name"] = "Private sprint", ["startsOn"] = "2032-01-05", ["endsOn"] = "2032-01-19",
        }));
        await using var outsider = await ConnectAsync(await CreateTokenAsync(_colleague, [Scopes.Mcp, Scopes.Read, Scopes.Write]));
        foreach (var tool in new[] { "start_sprint", "complete_sprint", "reopen_sprint", "get_sprint_report" })
        {
            var text = Text(await CallAsync(outsider, tool, new() { ["id"] = hiddenSprint }));
            Assert.Contains("not found or no access", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Private sprint", text, StringComparison.Ordinal);
        }

        await using var reader = await ConnectAsync(await CreateTokenAsync([Scopes.Mcp, Scopes.Read]));
        var denied = await CallAsync(reader, "start_sprint", new() { ["id"] = sprint });
        Assert.True(denied.IsError);
        Assert.Contains("requires the 'write'", Text(denied), StringComparison.Ordinal);
        Assert.NotEqual(true, (await CallAsync(reader, "get_sprint_report", new() { ["id"] = sprint })).IsError);

        (await _owner.PostAsync($"/api/v1/orgs/mcp-org/projects/{project.Key}/archive", null, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        Assert.Contains("archived", Text(await CallAsync(owner, "start_sprint", new() { ["id"] = sprint })), StringComparison.Ordinal);
        Assert.Equal(SprintState.Planned, (await GetSprintAsync(sprint)).State);
    }

    [Fact]
    public async Task bulk_update_resolves_current_and_next_per_item_team_and_refuses_another_teams_sprint()
    {
        var project = await CreateProjectAsync("BTM");
        var home = await CreateItemAsync(project, "Home team item");
        await CreateTeamAsync(project, "Away team", "AWY");
        await using var client = await ConnectAsync();
        var away = Json(await CallAsync(client, "create_item", new() { ["project"] = project.Key, ["title"] = "Away team item", ["team"] = "AWY" }))
            .GetProperty("key").GetString()!;
        var awayTeam = (await GetItemAsync(away)).TeamId!.Value;
        Assert.NotEqual(home.TeamId, awayTeam);

        var homeActive = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = home.TeamId, ["name"] = "Home 1", ["startsOn"] = "2033-01-03", ["endsOn"] = "2033-01-17",
        }));
        SprintId(await CallAsync(client, "start_sprint", new() { ["id"] = homeActive }));
        var homeNext = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = home.TeamId, ["name"] = "Home 2", ["startsOn"] = "2033-01-17", ["endsOn"] = "2033-01-31",
        }));
        var awayNext = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = awayTeam, ["name"] = "Away 1", ["startsOn"] = "2033-01-03", ["endsOn"] = "2033-01-17",
        }));
        string[] keys = [home.Key, away];

        Assert.Equal("2", Text(await CallAsync(client, "bulk_update", new() { ["project"] = project.Key, ["keys"] = keys, ["sprint"] = "next" })));
        Assert.Equal(homeNext, (await GetItemAsync(home.Key)).SprintId);
        Assert.Equal(awayNext, (await GetItemAsync(away)).SprintId);

        var current = Text(await CallAsync(client, "bulk_update", new() { ["project"] = project.Key, ["keys"] = keys, ["sprint"] = "current" }));
        Assert.Contains("1 updated", current, StringComparison.Ordinal);
        Assert.Contains($"{away}: The item's team has no active sprint.", current, StringComparison.Ordinal);
        Assert.Equal(homeActive, (await GetItemAsync(home.Key)).SprintId);
        Assert.Equal(awayNext, (await GetItemAsync(away)).SprintId);

        var foreign = Text(await CallAsync(client, "bulk_update", new() { ["project"] = project.Key, ["keys"] = keys, ["sprint"] = homeNext.ToString() }));
        Assert.Contains("1 updated", foreign, StringComparison.Ordinal);
        Assert.Contains($"{away}: The sprint must be open and belong to the item's team.", foreign, StringComparison.Ordinal);
        Assert.Equal(homeNext, (await GetItemAsync(home.Key)).SprintId);
        Assert.Equal(awayNext, (await GetItemAsync(away)).SprintId);
    }

    [Fact]
    public async Task bulk_update_assigns_and_plans_together_and_refuses_a_blank_sprint()
    {
        var project = await CreateProjectAsync("BAS");
        var item = await CreateItemAsync(project, "Assigned and planned");
        await AssignToColleagueAsync(item);
        await using var client = await ConnectAsync();
        var sprint = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = item.TeamId, ["name"] = "Planned", ["startsOn"] = "2033-02-07", ["endsOn"] = "2033-02-21",
        }));

        // A blank sprint must not fall through to "no sprint", where a missing assignee unassigns.
        var blank = await CallAsync(client, "bulk_update", new() { ["project"] = project.Key, ["keys"] = new[] { item.Key }, ["sprint"] = "  " });
        Assert.True(blank.IsError);
        Assert.Contains("sprint must be", Text(blank), StringComparison.Ordinal);
        Assert.Equal(_colleagueId, (await GetItemAsync(item.Key)).AssigneeId);

        Assert.Equal("1", Text(await CallAsync(client, "bulk_update", new()
        {
            ["project"] = project.Key, ["keys"] = new[] { item.Key }, ["assigneeId"] = _ownerId, ["sprint"] = "next",
        })));
        var after = await GetItemAsync(item.Key);
        Assert.Equal(_ownerId, after.AssigneeId);
        Assert.Equal(sprint, after.SprintId);
    }

    [Fact]
    public async Task move_item_checks_team_board_and_column_before_planning_and_skips_a_move_into_the_same_sprint()
    {
        var project = await CreateProjectAsync("MPC");
        var item = await CreateItemAsync(project, "Checked first");
        var epic = await ClearTeamAsync(await CreateItemAsync(project, "No team", WorkItemType.Epic));
        await ConfigureBoardAsync(item, new BoardColumnConfig("Ready", [item.StateId], null, Guid.NewGuid()));
        await using var client = await ConnectAsync();
        var sprint = SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = item.TeamId, ["name"] = "Checked sprint", ["startsOn"] = "2033-03-07", ["endsOn"] = "2033-03-21",
        }));

        Assert.Contains("not found", Text(await CallAsync(client, "move_item", new()
        {
            ["key"] = item.Key, ["version"] = item.Version, ["sprint"] = "next", ["column"] = "Nowhere",
        })), StringComparison.Ordinal);
        Assert.Contains("no team", Text(await CallAsync(client, "move_item", new()
        {
            ["key"] = epic.Key, ["version"] = epic.Version, ["sprint"] = sprint.ToString(), ["column"] = "Ready",
        })), StringComparison.Ordinal);
        var untouched = await GetItemAsync(item.Key);
        Assert.Null(untouched.SprintId);
        Assert.Equal(item.Version, untouched.Version);
        Assert.Null((await GetItemAsync(epic.Key)).SprintId);

        // A blank sprint is no sprint: the column move alone.
        Assert.Equal("Ready", Json(await CallAsync(client, "move_item", new()
        {
            ["key"] = item.Key, ["version"] = item.Version, ["sprint"] = " ", ["column"] = "Ready",
        })).GetProperty("column").GetString());

        var placed = await GetItemAsync(item.Key);
        var planned = Json(await CallAsync(client, "move_item", new() { ["key"] = item.Key, ["version"] = placed.Version, ["sprint"] = "next" }));
        var version = planned.GetProperty("version").GetUInt32();
        var rank = await ScalarAsync($"SELECT rank FROM work.items WHERE id = '{item.Id}'");
        var again = Json(await CallAsync(client, "move_item", new() { ["key"] = item.Key, ["version"] = version, ["sprint"] = sprint.ToString() }));
        Assert.Equal(version, again.GetProperty("version").GetUInt32());
        Assert.Equal(version, (await GetItemAsync(item.Key)).Version);
        Assert.Equal(rank, await ScalarAsync($"SELECT rank FROM work.items WHERE id = '{item.Id}'"));
        Assert.Contains("conflict", Text(await CallAsync(client, "move_item", new()
        {
            ["key"] = item.Key, ["version"] = version + 1, ["sprint"] = sprint.ToString(),
        })), StringComparison.Ordinal);
    }

    /// <summary>
    /// A race the handler does not catch itself escapes as an exception; REST answers it 409
    /// through the exception handler, and MCP must answer it as a conflict too, not as the
    /// SDK's opaque error. A trigger stands in for the losing side of the race.
    /// </summary>
    [Fact]
    public async Task a_database_conflict_the_handler_does_not_catch_reaches_the_agent_as_a_conflict()
    {
        var project = await CreateProjectAsync("RCE");
        var item = await CreateItemAsync(project, "Raced on save");
        await using var client = await ConnectAsync();
        SprintId(await CallAsync(client, "create_sprint", new()
        {
            ["team"] = item.TeamId, ["name"] = "Target", ["startsOn"] = "2033-04-04", ["endsOn"] = "2033-04-18",
        }));
        await ScalarAsync("""
            CREATE FUNCTION work.test_simulated_race() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE unique_violation USING MESSAGE = 'simulated race'; END $$;
            CREATE TRIGGER test_simulated_race_sprint BEFORE INSERT ON work.sprints
                FOR EACH ROW WHEN (NEW.name = 'Raced') EXECUTE FUNCTION work.test_simulated_race();
            CREATE TRIGGER test_simulated_race_item BEFORE UPDATE ON work.items
                FOR EACH ROW WHEN (NEW.title = 'Raced on save' AND NEW.sprint_id IS DISTINCT FROM OLD.sprint_id)
                EXECUTE FUNCTION work.test_simulated_race();
            """);

        foreach (var (tool, arguments) in new (string, Dictionary<string, object?>)[]
        {
            ("create_sprint", new() { ["team"] = item.TeamId, ["name"] = "Raced", ["startsOn"] = "2033-05-02", ["endsOn"] = "2033-05-16" }),
            ("move_item", new() { ["key"] = item.Key, ["version"] = item.Version, ["sprint"] = "next" }),
            ("bulk_update", new() { ["project"] = project.Key, ["keys"] = new[] { item.Key }, ["sprint"] = "next" }),
        })
        {
            var result = await CallAsync(client, tool, arguments);
            Assert.NotEqual(true, result.IsError);
            Assert.Contains("conflict: A record with the same unique value already exists.", Text(result), StringComparison.Ordinal);
        }
        Assert.Null((await GetItemAsync(item.Key)).SprintId);
    }

    [Fact]
    public async Task sprint_tools_refuse_a_plain_member_and_admit_the_team_lead()
    {
        var project = await CreateProjectAsync("SPM");
        var item = await CreateItemAsync(project, "Planned by a member");
        var team = item.TeamId!.Value;
        await using var owner = await ConnectAsync();
        var sprint = SprintId(await CallAsync(owner, "create_sprint", new()
        {
            ["team"] = team, ["name"] = "Owner's sprint", ["startsOn"] = "2033-01-03", ["endsOn"] = "2033-01-17",
        }));

        // The colleague is an organization Member, so a Member of this organization-visible project.
        await using var member = await ConnectAsync(await CreateTokenAsync(_colleague, [Scopes.Mcp, Scopes.Read, Scopes.Write]));
        var created = await CallAsync(member, "create_sprint", new()
        {
            ["team"] = team, ["name"] = "By a member", ["startsOn"] = "2033-02-07", ["endsOn"] = "2033-02-21",
        });
        Assert.True(created.IsError);
        Assert.Contains(ManageRefusal, Text(created), StringComparison.Ordinal);
        var started = await CallAsync(member, "start_sprint", new() { ["id"] = sprint });
        Assert.True(started.IsError);
        Assert.Contains(ManageRefusal, Text(started), StringComparison.Ordinal);
        Assert.Equal(SprintState.Planned, (await GetSprintAsync(sprint)).State);
        // Planning work into the sprint is still theirs to do.
        Assert.Equal(sprint, Json(await CallAsync(member, "move_item", new()
        {
            ["key"] = item.Key, ["version"] = item.Version, ["sprint"] = sprint.ToString(),
        })).GetProperty("sprint").GetGuid());

        Assert.Equal(sprint, SprintId(await CallAsync(owner, "start_sprint", new() { ["id"] = sprint })));
        var completed = await CallAsync(member, "complete_sprint", new() { ["id"] = sprint });
        Assert.True(completed.IsError);
        Assert.Contains(ManageRefusal, Text(completed), StringComparison.Ordinal);

        (await _owner.PutAsJsonAsync($"/api/v1/orgs/mcp-org/projects/{project.Key}/teams/{team}/members/{_colleagueId}",
            new UpdateTeamMemberRequest(true, null), ApiTestContext.Json, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        Assert.Equal(sprint, SprintId(await CallAsync(member, "complete_sprint", new() { ["id"] = sprint, ["moveUnfinishedTo"] = "backlog" })));
        Assert.Equal(SprintState.Completed, (await GetSprintAsync(sprint)).State);
    }

    /// <summary>
    /// An assign-only bulk edit raises no ItemChanged, so its summary event is the only thing that
    /// reaches other browsers; and one bulk action stays within the REST limit, which keeps its
    /// realtime message under the NOTIFY size limit.
    /// </summary>
    [Fact]
    public async Task bulk_update_announces_an_assign_only_edit_and_takes_at_most_100_keys()
    {
        var ct = TestContext.Current.CancellationToken;
        var project = await CreateProjectAsync("BAN");
        var item = await CreateItemAsync(project, "Assigned only");
        await using var client = await ConnectAsync();

        var tooMany = await CallAsync(client, "bulk_update", new()
        {
            ["project"] = project.Key, ["keys"] = Enumerable.Range(1, 101).Select(n => $"{project.Key}-{n}").ToArray(), ["assigneeId"] = _ownerId,
        });
        Assert.True(tooMany.IsError);
        Assert.Contains("between 1 and 100", Text(tooMany), StringComparison.Ordinal);
        Assert.Null((await GetItemAsync(item.Key)).AssigneeId);

        Assert.Equal("1", Text(await CallAsync(client, "bulk_update", new()
        {
            ["project"] = project.Key, ["keys"] = new[] { item.Key }, ["assigneeId"] = _ownerId,
        })));
        await using var connection = new Npgsql.NpgsqlConnection(_context.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT payload FROM shared.outbox_messages WHERE type = @type AND payload::jsonb -> 'Keys' @> to_jsonb(@key::text)", connection);
        command.Parameters.AddWithValue("type", typeof(Aictiq.Modules.WorkItems.Contracts.ItemsBulkUpdated).FullName!);
        command.Parameters.AddWithValue("key", item.Key);
        Assert.NotNull(await command.ExecuteScalarAsync(ct));
    }

    private const string ManageRefusal = "Only a project admin or the team lead can manage sprints.";

    private static Guid SprintId(ModelContextProtocol.Protocol.CallToolResult result) => Json(result).GetProperty("id").GetGuid();

    private async Task<SprintView> GetSprintAsync(Guid id) =>
        (await _owner.GetFromJsonAsync<SprintView>($"/api/v1/orgs/mcp-org/sprints/{id}", ApiTestContext.Json, TestContext.Current.CancellationToken))!;
}
