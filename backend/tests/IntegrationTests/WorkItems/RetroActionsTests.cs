using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Identity.Endpoints;
using Aictiq.Modules.Notifications.Delivery;
using Aictiq.Modules.Notifications.Events;
using Aictiq.Modules.Notifications.Templates;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Paging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// A retro's actions: while discussing (and once done) the facilitator turns a card or a group
/// into a real work item of the team, labelled <c>retro-action</c>, linked back to the retro. The
/// item is found wherever items are found, the retro shows it as it is now, and nothing about it
/// names who wrote the card.
/// </summary>
/// <remarks>
/// Fay, the organization's owner, starts and facilitates every retro and writes two cards; Alice
/// writes one; Bob owns the actions. Alice's card is grouped with Fay's first one.
/// </remarks>
[Trait("Category", "Planning")]
public sealed class RetroActionsTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    /// <summary>Requests run as the row-level-security bound role, as in production: the label insert and the action row run under RLS.</summary>
    protected override bool AppRole => true;

    private readonly RecordingPublisher _realtime = new();

    /// <summary>
    /// The realtime recorder, and what the assignment handler needs besides the API's own
    /// services: notification handlers and their email queue are the Workers', not the API's.
    /// </summary>
    protected override Action<IServiceCollection>? ConfigureServices => services =>
    {
        services.Replace(ServiceDescriptor.Singleton<IRealtimePublisher>(_realtime));
        services.AddOptions<NotificationEmailOptions>();
        services.AddSingleton<EmailTemplateRenderer>();
        services.AddScoped<NotificationEmailService>();
    };

    [Fact]
    public async Task an_action_is_a_labelled_story_in_the_team_backlog_found_by_filter_search_board_and_mcp()
    {
        var s = await ScenarioAsync();
        var unrelated = await CreateAsync(WorkItemType.Story, "Unrelated flaky story");
        var due = new DateOnly(2040, 2, 1);

        var action = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "Stabilise the flaky deploys",
            AssigneeId: s.Bob.Id, DueDate: due));
        Assert.Equal((WorkItemType.Story, WorkflowStateCategory.Proposed, s.Bob.Id, due, s.LoneCardId, (Guid?)null, (Guid?)null),
            (action.Type, action.StateCategory, action.Assignee?.Id, action.DueDate, action.CardId, action.GroupId, action.SprintId));

        var item = await ItemAsync(action.ItemKey);
        Assert.Equal((s.TeamId, (Guid?)null, s.Bob.Id, true, 2), (item.TeamId!.Value, item.SprintId, item.AssigneeId, item.IsWatching, item.WatcherCount));
        Assert.Equal("retro-action", Assert.Single(item.Labels).Name);
        Assert.Contains("Fay's lone card", item.DescriptionMarkdown, StringComparison.Ordinal);
        Assert.Contains($"/teams/{s.TeamId}/retros/{s.RetroId}", item.DescriptionMarkdown, StringComparison.Ordinal);

        // The team's backlog, a label filter, search and the board all find it; the unrelated story only where it matches.
        var backlog = (await Client.GetFromJsonAsync<TeamBacklogView>($"{Org}/teams/{s.TeamId}/backlog", ApiTestContext.Json, CancellationToken))!;
        Assert.Contains(backlog.Backlog, x => x.Key == action.ItemKey);
        var labelled = (await Client.GetFromJsonAsync<PagedResult<WorkItemView>>(
            $"{Org}/projects/{Project.Key}/items/?filter={Uri.EscapeDataString("label:retro-action")}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal([action.ItemKey], labelled.Items.Select(x => x.Key));
        var search = (await Client.GetFromJsonAsync<SearchResponse>($"{Org}/projects/{Project.Key}/search?q=stabilise", ApiTestContext.Json, CancellationToken))!;
        Assert.Contains(search.Items, x => x.Key == action.ItemKey);
        var board = (await Client.GetFromJsonAsync<BoardView>($"{Org}/teams/{s.TeamId}/board?filter={Uri.EscapeDataString("label:retro-action")}",
            ApiTestContext.Json, CancellationToken))!;
        Assert.Equal([action.ItemKey], board.Columns.SelectMany(x => x.Cards).Select(x => x.Key));
        Assert.DoesNotContain(unrelated.Key, JsonSerializer.Serialize(board, ApiTestContext.Json), StringComparison.Ordinal);

        await using var mcp = await McpAsync();
        var found = await mcp.CallToolAsync("search_items", new Dictionary<string, object?> { ["project"] = Project.Key, ["filter"] = "label:retro-action" },
            cancellationToken: CancellationToken);
        Assert.NotEqual(true, found.IsError);
        var text = Assert.Single(found.Content.OfType<TextContentBlock>()).Text;
        Assert.Contains(action.ItemKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(unrelated.Key, text, StringComparison.Ordinal);

        // Everyone who can see the retro sees its actions, and the team's list counts them.
        var listed = await ActionsAsync(s.Alice.Client, s.RetroId);
        Assert.Equal(action.Id, Assert.Single(listed.Actions).Id);
        var summary = Assert.Single((await Client.GetFromJsonAsync<List<RetroSummaryView>>($"{Org}/teams/{s.TeamId}/retros", ApiTestContext.Json, CancellationToken))!);
        Assert.Equal((1, 1), (summary.ActionCount, summary.OpenActionCount));
    }

    [Fact]
    public async Task the_retro_shows_each_item_as_it_is_now_and_an_action_goes_with_its_item()
    {
        var s = await ScenarioAsync();
        var first = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(null, s.GroupId, "Pair on reviews", AssigneeId: s.Bob.Id));
        var second = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "Write the runbook"));
        Assert.Equal(s.GroupId, first.GroupId);

        // Closed on the item itself: the retro shows the item's state as it is now, not a copy.
        var completed = (await WorkflowsAsync()).Single().States.Single(x => x.Category == WorkflowStateCategory.Completed);
        var item = await ItemAsync(first.ItemKey);
        (await Client.PostAsJsonAsync(ItemPath(first.ItemKey, "transition"), new TransitionRequest(completed.Id, item.Version),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var shown = (await ActionsAsync(Client, s.RetroId)).Actions.Single(x => x.Id == first.Id);
        Assert.Equal((completed.Name, WorkflowStateCategory.Completed, s.Bob.Id), (shown.StateName, shown.StateCategory, shown.Assignee?.Id));
        var summary = Assert.Single((await Client.GetFromJsonAsync<List<RetroSummaryView>>($"{Org}/teams/{s.TeamId}/retros", ApiTestContext.Json, CancellationToken))!);
        Assert.Equal((2, 1), (summary.ActionCount, summary.OpenActionCount));

        // Deleting the item deletes the action; unlinking an action leaves its item.
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync(ItemPath(first.ItemKey), CancellationToken)).StatusCode);
        Assert.Equal([second.Id], (await ActionsAsync(Client, s.RetroId)).Actions.Select(x => x.Id));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.retro_actions WHERE item_id = @id", first.ItemId));
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"{Org}/retros/{s.RetroId}/actions/{second.Id}", CancellationToken)).StatusCode);
        Assert.Empty((await ActionsAsync(Client, s.RetroId)).Actions);
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync(ItemPath(second.ItemKey), CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.DeleteAsync($"{Org}/retros/{s.RetroId}/actions/{second.Id}", CancellationToken)).StatusCode);

        // An item is the action of one retro at most, once.
        await AddActionAsync(s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "Once"));
        var twice = await Assert.ThrowsAsync<PostgresException>(() => CountAsync("""
            INSERT INTO work.retro_actions (id, organization_id, retro_id, item_id, created_at, created_by)
            SELECT gen_random_uuid(), organization_id, retro_id, item_id, now(), created_by FROM work.retro_actions WHERE retro_id = @id
            """, s.RetroId));
        Assert.Equal((PostgresErrorCodes.UniqueViolation, "ux_retro_actions_item"), (twice.SqlState, twice.ConstraintName));
    }

    [Fact]
    public async Task adding_and_unlinking_an_action_each_push_one_retro_change_naming_ids_only_once_committed()
    {
        var s = await ScenarioAsync();
        // At the moment of each push, what the action wrote must already be readable from another connection.
        var seen = new ConcurrentQueue<long>();
        _realtime.OnPush = async retroId => seen.Enqueue(await CountAsync("""
            SELECT count(*) FROM work.retro_actions a JOIN work.items i ON i.id = a.item_id WHERE a.retro_id = @id
            """, retroId));
        _realtime.Drain();

        var action = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "Pushed once", AssigneeId: s.Bob.Id));
        AssertPushed(s);
        Assert.Equal([1L], seen.ToArray());

        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"{Org}/retros/{s.RetroId}/actions/{action.Id}", CancellationToken)).StatusCode);
        AssertPushed(s);
        Assert.Equal([1L, 0L], seen.ToArray());

        // A refused action pushes nothing.
        await AssertProblemAsync(PostActionAsync(Client, s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "  ")),
            HttpStatusCode.UnprocessableEntity, "\"title\"");
        Assert.DoesNotContain(_realtime.Drain(), x => x.EventName == "retro.changed");
    }

    [Fact]
    public async Task an_action_is_a_story_or_a_task_under_a_parent_and_its_fields_are_checked_like_any_item()
    {
        var s = await ScenarioAsync();
        var story = await CreateAsync(WorkItemType.Story, "Release pipeline");
        var stranger = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");

        foreach (var (request, field) in new (CreateRetroActionRequest, string)[]
        {
            (new(s.LoneCardId, null, "Alone", WorkItemType.Task), "parentKey"),
            (new(s.LoneCardId, null, "Story under a story", ParentKey: story.Key), "parentKey"),
            (new(s.LoneCardId, null, "A bug", WorkItemType.Bug), "type"),
            (new(s.LoneCardId, null, "Elsewhere", WorkItemType.Task, "NOPE-1"), "parentKey"),
            (new(s.LoneCardId, null, "Planned", WorkItemType.Task, story.Key, Sprint: "next"), "sprint"),
            (new(s.LoneCardId, null, "Someday", Sprint: "later"), "sprint"),
            (new(s.LoneCardId, null, "   "), "title"),
            (new(s.LoneCardId, null, "Outsider", AssigneeId: stranger.User.Id), "assigneeId"),
            (new(s.LoneCardId, s.GroupId, "Both"), "cardId"),
            (new(null, null, "Neither"), "cardId"),
            (new(Guid.NewGuid(), null, "No such card"), "cardId"),
            (new(null, Guid.NewGuid(), "No such group"), "groupId"),
        })
        {
            var refused = await PostActionAsync(Client, s.RetroId, request);
            var body = await refused.Content.ReadAsStringAsync(CancellationToken);
            Assert.True(refused.StatusCode == HttpStatusCode.UnprocessableEntity, $"{request.Title}: {(int)refused.StatusCode} {body}");
            Assert.Contains($"\"{field}\"", body, StringComparison.Ordinal);
        }
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM work.items WHERE project_id = @id", Project.Id));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.retro_actions WHERE retro_id = @id", s.RetroId));

        var task = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "Cache the build", WorkItemType.Task, story.Key));
        Assert.Equal(WorkItemType.Task, task.Type);
        Assert.Equal(story.Id, (await ItemAsync(task.ItemKey)).ParentId);
    }

    [Fact]
    public async Task only_the_facilitator_records_actions_from_discuss_on_and_never_in_a_read_only_project()
    {
        var s = await ScenarioAsync(phase: RetroPhase.Vote);
        var request = new CreateRetroActionRequest(s.LoneCardId, null, "Too early");
        await AssertProblemAsync(PostActionAsync(Client, s.RetroId, request), HttpStatusCode.Conflict, "retro-phase");

        await MoveAsync(s.RetroId, RetroPhase.Discuss);
        await AssertProblemAsync(PostActionAsync(s.Alice.Client, s.RetroId, request), HttpStatusCode.Forbidden, "insufficient-role");
        var action = await AddActionAsync(s.RetroId, request);
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Bob.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/actions/{action.Id}", CancellationToken)).StatusCode);

        // A finished retro still records its follow-ups.
        await MoveAsync(s.RetroId, RetroPhase.Done);
        await AddActionAsync(s.RetroId, request with { Title = "After the meeting" });

        // Another organization's people do not learn the retro exists.
        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        (await stranger.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Elsewhere", "elsewhere-actions", null, null),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/v1/orgs/elsewhere-actions/retros/{s.RetroId}/actions", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"/api/v1/orgs/elsewhere-actions/retros/{s.RetroId}/actions", request,
            ApiTestContext.Json, CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Org}/retros/{s.RetroId}/actions", CancellationToken)).StatusCode);

        // An archived project's retro shows its actions and takes no new ones.
        (await Client.PostAsync($"{Org}/projects/{Project.Key}/archive", null, CancellationToken)).EnsureSuccessStatusCode();
        await AssertProblemAsync(PostActionAsync(Client, s.RetroId, request with { Title = "Archived" }), HttpStatusCode.Conflict, "project-archived");
        Assert.Equal(HttpStatusCode.Conflict, (await Client.DeleteAsync($"{Org}/retros/{s.RetroId}/actions/{action.Id}", CancellationToken)).StatusCode);
        Assert.Equal(2, (await ActionsAsync(s.Bob.Client, s.RetroId)).Actions.Count);
    }

    [Fact]
    public async Task an_action_from_an_anonymous_retro_names_nobody_who_wrote_a_card()
    {
        var s = await ScenarioAsync(anonymous: true);
        var fromCard = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(s.AliceCardId, null, "Answer Alice's point", AssigneeId: s.Bob.Id));
        var fromGroup = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(null, s.GroupId, "Answer the group", AssigneeId: s.Bob.Id));

        // Run what the Workers process would: the assignment events become Bob's notifications.
        await NotifyAssigneesAsync([fromCard.ItemId, fromGroup.ItemId]);

        foreach (var action in new[] { fromCard, fromGroup })
        {
            Assert.Equal(1L, await CountAsync("""
                SELECT count(*) FROM notify.notifications WHERE item_id = @id AND user_id = @bob AND kind = 0 AND actor_id = @fay
                """, action.ItemId, ("bob", s.Bob.Id), ("fay", UserId)));
            var item = await BodyAsync(Client.GetAsync(ItemPath(action.ItemKey), CancellationToken));
            Assert.Contains(s.AliceMarker, item, StringComparison.Ordinal);
            AssertNoAlice(s, item);
            AssertNoAlice(s, await BodyAsync(Client.GetAsync(ItemPath(action.ItemKey, "history"), CancellationToken)));
            AssertNoAlice(s, await BodyAsync(s.Bob.Client.GetAsync(ItemPath(action.ItemKey), CancellationToken)));
            // Watching it are the facilitator who made it and its owner, nobody else.
            Assert.Equal(2L, await CountAsync("SELECT count(*) FROM work.watchers WHERE item_id = @id AND user_id IN (@fay, @bob)", action.ItemId,
                ("fay", UserId), ("bob", s.Bob.Id)));
            Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.watchers WHERE item_id = @id AND user_id = @alice", action.ItemId, ("alice", s.Alice.Id)));
            // What notifications are made from (the item's events) and the notifications themselves.
            Assert.Equal(0L, await CountAsync("""
                SELECT count(*) FROM shared.outbox_messages
                WHERE payload::text LIKE '%' || @id::text || '%' AND (payload::text LIKE '%' || @alice || '%' OR payload::text ILIKE '%' || @email || '%')
                """, action.ItemId, ("alice", s.Alice.Id), ("email", s.Alice.Email)));
            Assert.Equal(0L, await CountAsync("""
                SELECT count(*) FROM notify.notifications
                WHERE item_id = @id AND (user_id = @alice OR actor_id = @alice OR message LIKE '%' || @last || '%')
                """, action.ItemId, ("alice", s.Alice.Id), ("last", s.Alice.LastName)));
            Assert.Equal(0L, await CountAsync("""
                SELECT count(*) FROM notify.email_outbox
                WHERE (subject LIKE '%' || @key || '%' OR body_text LIKE '%' || @key || '%')
                  AND (to_address ILIKE @email OR subject LIKE '%' || @last || '%' OR body_text LIKE '%' || @last || '%' OR body_html LIKE '%' || @last || '%')
                """, Guid.Empty, ("key", action.ItemKey), ("email", s.Alice.Email), ("last", s.Alice.LastName)));
            // The item's audit trail names the facilitator who made it, never the card's author.
            Assert.Equal(0L, await CountAsync("""
                SELECT count(*) FROM audit.audit_log
                WHERE entity_id = @id::text AND (user_id = @alice OR coalesce(new_value, '') LIKE '%' || @alice || '%')
                """, action.ItemId, ("alice", s.Alice.Id)));
        }
        // An untitled group is still a group: both its cards, under a heading, not just the first card.
        var grouped = (await ItemAsync(fromGroup.ItemKey)).DescriptionMarkdown;
        Assert.Contains("> **Untitled group**", grouped, StringComparison.Ordinal);
        Assert.Contains("> - Fay's grouped card", grouped, StringComparison.Ordinal);
        Assert.Contains(s.AliceMarker, grouped, StringComparison.Ordinal);
        AssertNoAlice(s, await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}/actions", CancellationToken)));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM audit.audit_log WHERE entity_type LIKE 'Retro%'", Guid.Empty));
    }

    [Fact]
    public async Task next_sprint_plans_the_action_into_the_team_s_earliest_planned_sprint_and_its_scope()
    {
        var s = await ScenarioAsync();
        var request = new CreateRetroActionRequest(s.LoneCardId, null, "Plan it", Sprint: "next");
        var none = await AssertProblemAsync(PostActionAsync(Client, s.RetroId, request), HttpStatusCode.UnprocessableEntity, "\"sprint\"");
        Assert.Contains("no planned sprint", none, StringComparison.Ordinal);

        var later = await SprintAsync(s.TeamId, new DateOnly(2040, 3, 1));
        var next = await SprintAsync(s.TeamId, new DateOnly(2040, 2, 1));
        var action = await AddActionAsync(s.RetroId, request);
        Assert.Equal(next.Id, action.SprintId);
        Assert.Equal(next.Id, (await ItemAsync(action.ItemKey)).SprintId);
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM work.sprint_scope_log WHERE sprint_id = @id AND item_id = @item AND change = 0",
            next.Id, ("item", action.ItemId)));
        var backlog = (await Client.GetFromJsonAsync<TeamBacklogView>($"{Org}/teams/{s.TeamId}/backlog", ApiTestContext.Json, CancellationToken))!;
        Assert.Contains(backlog.Sprints.Single(x => x.Id == next.Id).Items, x => x.Key == action.ItemKey);
        Assert.Empty(backlog.Sprints.Single(x => x.Id == later.Id).Items);
    }

    [Fact]
    public async Task first_actions_at_once_share_one_retro_action_label()
    {
        var s = await ScenarioAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(n =>
            PostActionAsync(Client, s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, $"Action {n}"))));
        foreach (var response in responses)
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM work.labels WHERE project_id = @id AND lower(name) = 'retro-action'", Project.Id));
        Assert.Equal(5L, await CountAsync("""
            SELECT count(*) FROM work.item_labels il JOIN work.labels l ON l.id = il.label_id
            WHERE l.project_id = @id AND l.name = 'retro-action'
            """, Project.Id));
        Assert.Equal(5, (await ActionsAsync(Client, s.RetroId)).Actions.Count);
    }

    [Fact]
    public async Task retro_actions_are_under_forced_row_level_security() =>
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM pg_class WHERE oid = 'work.retro_actions'::regclass AND relrowsecurity AND relforcerowsecurity", Guid.Empty));

    // ---- the scenario ----

    private sealed record Person(string Id, string Email, string LastName, HttpClient Client);

    private sealed record Scenario(Guid RetroId, Guid TeamId, Guid AliceCardId, Guid LoneCardId, Guid GroupId, string AliceMarker, Person Alice, Person Bob);

    /// <summary>
    /// Fay starts a retro on the default team's active sprint (anonymous if asked). Alice writes a
    /// card in the first column, Fay one beside it and one on its own in the second column; Fay
    /// groups the first two and moves the retro on to <paramref name="phase"/>.
    /// </summary>
    private async Task<Scenario> ScenarioAsync(bool anonymous = false, RetroPhase phase = RetroPhase.Discuss)
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var sprint = await SprintAsync(team.Id, new DateOnly(2040, 1, 1));
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var retro = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken)));
        if (anonymous)
            retro = Parse<RetroBoardView>(await BodyAsync(Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
                new UpdateRetroSettingsRequest(true, null, null, null, retro.Version), ApiTestContext.Json, CancellationToken)));
        await MoveAsync(retro.Id, RetroPhase.Write);

        var alice = await JoinAsync("Alice");
        var bob = await JoinAsync("Bob");
        var marker = $"alice-point-{Guid.NewGuid():N}";
        var aliceCard = await AddCardAsync(alice.Client, retro.Id, retro.Columns[0].Id, marker);
        var fayCard = await AddCardAsync(Client, retro.Id, retro.Columns[0].Id, "Fay's grouped card");
        var loneCard = await AddCardAsync(Client, retro.Id, retro.Columns[1].Id, "Fay's lone card");
        await MoveAsync(retro.Id, RetroPhase.Group);
        var grouped = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards/{fayCard}/group",
            new GroupRetroCardRequest(aliceCard, null, null), ApiTestContext.Json, CancellationToken)));
        for (var next = RetroPhase.Vote; next <= phase; next++) await MoveAsync(retro.Id, next);
        return new Scenario(retro.Id, team.Id, aliceCard, loneCard, Assert.Single(grouped.Groups).Id, marker, alice, bob);
    }

    /// <summary>
    /// Hands each item's assignment event to the handler the Workers process runs for it, in a
    /// scope of its own as the outbox does, under the row-level-security bound role. Draining
    /// the outbox through the API's services would mark the events processed and notify nobody:
    /// the API registers no notification handlers.
    /// </summary>
    private async Task NotifyAssigneesAsync(Guid[] itemIds)
    {
        foreach (var itemId in itemIds)
        {
            await using var connection = new NpgsqlConnection(Context.ConnectionString);
            await connection.OpenAsync(CancellationToken);
            await using var command = new NpgsqlCommand(
                "SELECT payload::text FROM shared.outbox_messages WHERE type LIKE '%WorkItemAssigned%' AND payload ->> 'ItemId' = @id::text", connection);
            command.Parameters.AddWithValue("id", itemId);
            var payload = (string)Assert.Single(await ReadAllAsync(command))!;
            await using var scope = Context.Factory.Services.CreateAsyncScope();
            await ActivatorUtilities.CreateInstance<AssignmentNotificationHandler>(scope.ServiceProvider)
                .HandleAsync(JsonSerializer.Deserialize<WorkItemAssigned>(payload)!, CancellationToken);
        }

        async Task<List<object>> ReadAllAsync(NpgsqlCommand command)
        {
            await using var reader = await command.ExecuteReaderAsync(CancellationToken);
            var rows = new List<object>();
            while (await reader.ReadAsync(CancellationToken)) rows.Add(reader.GetValue(0));
            return rows;
        }
    }

    private void AssertPushed(Scenario s)
    {
        var push = Assert.Single(_realtime.Drain(), x => x.EventName == "retro.changed");
        Assert.Equal((Project.Id, (object?)s.RetroId), (push.ProjectId, push.Properties["id"]));
        Assert.Equal(["id", "sprintId", "teamId"], push.Properties.Keys.Order(StringComparer.Ordinal));
    }

    private static void AssertNoAlice(Scenario s, string body)
    {
        Assert.DoesNotContain(s.Alice.Id, body, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Alice.LastName, body, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Alice.Email, body, StringComparison.OrdinalIgnoreCase);
    }

    private Task<HttpResponseMessage> PostActionAsync(HttpClient client, Guid retroId, CreateRetroActionRequest request) =>
        client.PostAsJsonAsync($"{Org}/retros/{retroId}/actions", request, ApiTestContext.Json, CancellationToken);

    private async Task<RetroActionView> AddActionAsync(Guid retroId, CreateRetroActionRequest request)
    {
        using var response = await PostActionAsync(Client, retroId, request);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode} {body}");
        return Parse<RetroActionView>(body);
    }

    private async Task<RetroActionsView> ActionsAsync(HttpClient client, Guid retroId) =>
        (await client.GetFromJsonAsync<RetroActionsView>($"{Org}/retros/{retroId}/actions", ApiTestContext.Json, CancellationToken))!;

    private async Task<WorkItemView> ItemAsync(string key) =>
        (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(key), ApiTestContext.Json, CancellationToken))!;

    private async Task<Guid> AddCardAsync(HttpClient client, Guid retroId, Guid columnId, string text)
    {
        var board = Parse<RetroBoardView>(await BodyAsync(client.PostAsJsonAsync($"{Org}/retros/{retroId}/cards", new AddRetroCardRequest(columnId, text),
            ApiTestContext.Json, CancellationToken)));
        return board.Columns.Single(x => x.Id == columnId).Cards.Single(x => x.Mine && x.Text == text).Id;
    }

    private async Task MoveAsync(Guid retroId, RetroPhase phase)
    {
        var current = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retroId}", ApiTestContext.Json, CancellationToken))!;
        await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retroId}/phase", new MoveRetroPhaseRequest(phase, current.Version), ApiTestContext.Json, CancellationToken));
    }

    private async Task<SprintView> SprintAsync(Guid teamId, DateOnly startsOn) =>
        Parse<SprintView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest($"Sprint {startsOn:MMdd}", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken)));

    private async Task<Person> JoinAsync(string firstName)
    {
        var lastName = $"Q{Guid.NewGuid():N}"[..17];
        var email = $"retro-action-{firstName}-{Guid.NewGuid():N}@test.local".ToLowerInvariant();
        var auth = await Context.RegisterAsync(email, firstName, lastName);
        await using (var connection = new NpgsqlConnection(Context.ConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using var command = new NpgsqlCommand(
                "INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory) VALUES (@org, @user, @role, now(), false)", connection);
            command.Parameters.AddWithValue("org", Organization.Id);
            command.Parameters.AddWithValue("user", auth.User.Id);
            command.Parameters.AddWithValue("role", (short)OrgRole.Member);
            await command.ExecuteNonQueryAsync(CancellationToken);
        }
        return new Person(auth.User.Id, email, lastName, Context.ClientFor(auth));
    }

    /// <summary>An MCP session for Fay, through a personal access token of this organization.</summary>
    private async Task<McpClient> McpAsync()
    {
        var created = Parse<AccessTokenCreated>(await BodyAsync(Client.PostAsJsonAsync("/api/v1/me/tokens",
            new CreateAccessTokenRequest("mcp", [Scopes.Mcp, Scopes.Read], Organization.Id, null), ApiTestContext.Json, CancellationToken)));
        var http = Context.Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Secret);
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") },
            http, loggerFactory: null, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: CancellationToken);
    }

    private async Task<string> AssertProblemAsync(Task<HttpResponseMessage> request, HttpStatusCode status, string problem)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} {body}");
        Assert.Contains(problem, body, StringComparison.Ordinal);
        return body;
    }

    private async Task<string> BodyAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {body}");
        return body;
    }

    private static T Parse<T>(string body) => JsonSerializer.Deserialize<T>(body, ApiTestContext.Json)!;

    /// <summary>One number from the admin connection: <c>@id</c> is the given id, plus any named parameters.</summary>
    private async Task<long> CountAsync(string sql, Guid id, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed record Push(Guid ProjectId, string EventName, IReadOnlyDictionary<string, object?> Properties);

    /// <summary>Records every push; <see cref="OnPush"/> runs at the moment of a <c>retro.changed</c> push, before the request returns.</summary>
    private sealed class RecordingPublisher : IRealtimePublisher
    {
        private readonly ConcurrentQueue<Push> _pushes = new();

        public Func<Guid, Task>? OnPush { get; set; }

        public async Task PublishAsync(Guid projectId, string eventName, object payload, CancellationToken cancellationToken = default)
        {
            var push = new Push(projectId, eventName, payload.GetType().GetProperties().ToDictionary(x => x.Name, x => x.GetValue(payload)));
            if (eventName == "retro.changed" && OnPush is { } onPush) await onPush((Guid)push.Properties["id"]!);
            _pushes.Enqueue(push);
        }

        public List<Push> Drain()
        {
            var drained = new List<Push>();
            while (_pushes.TryDequeue(out var push)) drained.Add(push);
            return drained;
        }
    }
}
