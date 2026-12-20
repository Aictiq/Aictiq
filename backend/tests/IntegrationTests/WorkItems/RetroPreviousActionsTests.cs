using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// A retro opens with what the team's previous retro left open: the actions of the same team's
/// retro on the sprint that started last before this one, minus those whose item is completed or
/// removed, each as its item is now.
/// </summary>
/// <remarks>
/// Fay, the organization's owner, runs every retro. The default team has three sprints a fortnight
/// apart; the first two are completed and the third is active.
/// </remarks>
[Trait("Category", "Planning")]
public sealed class RetroPreviousActionsTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    /// <summary>Requests run as the row-level-security bound role, as in production.</summary>
    protected override bool AppRole => true;

    [Fact]
    public async Task a_retro_shows_the_open_actions_of_the_team_s_previous_retro_only()
    {
        var sprints = await SprintsAsync();
        // Started out of order: "previous" follows the sprints' dates, not when a retro was started.
        var first = await RetroWithActionsAsync(sprints[0], "Old open action");
        var third = await RetroWithActionsAsync(sprints[2]);
        var second = await RetroWithActionsAsync(sprints[1], "Open action", "Another open action");

        // Another team's retro on a sprint between the second and the third is not this team's.
        var other = await OtherTeamRetroAsync(new DateOnly(2040, 1, 22), "Other team's action");

        var shown = await ActionsAsync(Client, third.RetroId);
        Assert.Empty(shown.Actions);
        Assert.Equal((second.RetroId, sprints[1]), (shown.PreviousRetro?.Id, shown.PreviousRetro?.SprintId));
        Assert.Equal(["Open action", "Another open action"], shown.Previous.Select(x => x.Title));
        Assert.Equal(second.Actions.Select(x => x.Id), shown.Previous.Select(x => x.Id));

        // The second retro carries the first's; the first is the team's first and carries nothing.
        var fromSecond = await ActionsAsync(Client, second.RetroId);
        Assert.Equal(first.RetroId, fromSecond.PreviousRetro?.Id);
        Assert.Equal(["Old open action"], fromSecond.Previous.Select(x => x.Title));
        var fromFirst = await ActionsAsync(Client, first.RetroId);
        Assert.Null(fromFirst.PreviousRetro);
        Assert.Empty(fromFirst.Previous);
        Assert.Equal(["Old open action"], fromFirst.Actions.Select(x => x.Title));

        // And the other team's retro has no previous one of its own.
        var fromOther = await ActionsAsync(Client, other);
        Assert.Null(fromOther.PreviousRetro);
        Assert.Empty(fromOther.Previous);
    }

    [Fact]
    public async Task a_sprint_without_a_retro_is_skipped()
    {
        var sprints = await SprintsAsync();
        var first = await RetroWithActionsAsync(sprints[0], "Still open from the first");
        var third = await RetroWithActionsAsync(sprints[2]);

        var shown = await ActionsAsync(Client, third.RetroId);
        Assert.Equal((first.RetroId, sprints[0]), (shown.PreviousRetro?.Id, shown.PreviousRetro?.SprintId));
        Assert.Equal(["Still open from the first"], shown.Previous.Select(x => x.Title));
    }

    [Fact]
    public async Task completed_and_removed_actions_stay_behind_and_open_ones_show_their_live_state()
    {
        var sprints = await SprintsAsync();
        var due = new DateOnly(2040, 3, 1);
        var previous = await RetroWithActionsAsync(sprints[1], "Keep open", "Finish it", "Drop it", "Start it");
        var current = await RetroWithActionsAsync(sprints[2]);
        var states = (await WorkflowsAsync()).Single(x => x.IsDefault).States;
        var completed = states.First(x => x.Category == WorkflowStateCategory.Completed);
        var removed = states.First(x => x.Category == WorkflowStateCategory.Removed);
        var active = states.First(x => x.Category == WorkflowStateCategory.Active);

        var byTitle = previous.Actions.ToDictionary(x => x.Title);
        await TransitionAsync(byTitle["Finish it"].ItemKey, completed.Id);
        await TransitionAsync(byTitle["Drop it"].ItemKey, removed.Id);
        await TransitionAsync(byTitle["Start it"].ItemKey, active.Id);

        var shown = await ActionsAsync(Client, current.RetroId);
        Assert.Equal(["Keep open", "Start it"], shown.Previous.Select(x => x.Title));
        var started = shown.Previous.Single(x => x.Title == "Start it");
        Assert.Equal((byTitle["Start it"].ItemKey, active.Name, WorkflowStateCategory.Active, UserId, due),
            (started.ItemKey, started.StateName, started.StateCategory, started.Assignee?.Id, started.DueDate));

        // Reopened, a completed action is open again and comes back.
        var proposed = states.First(x => x.Category == WorkflowStateCategory.Proposed);
        await TransitionAsync(byTitle["Finish it"].ItemKey, proposed.Id);
        Assert.Equal(["Keep open", "Finish it", "Start it"], (await ActionsAsync(Client, current.RetroId)).Previous.Select(x => x.Title));

        // An action's item deleted is no longer an action anywhere.
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync(ItemPath(byTitle["Keep open"].ItemKey), CancellationToken)).StatusCode);
        Assert.Equal(["Finish it", "Start it"], (await ActionsAsync(Client, current.RetroId)).Previous.Select(x => x.Title));
    }

    [Fact]
    public async Task whoever_sees_the_retro_sees_the_previous_actions_and_another_organization_gets_404()
    {
        var sprints = await SprintsAsync();
        await RetroWithActionsAsync(sprints[1], "Carried");
        var current = await RetroWithActionsAsync(sprints[2]);

        using var member = await MemberAsync();
        Assert.Equal(["Carried"], (await ActionsAsync(member, current.RetroId)).Previous.Select(x => x.Title));

        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        (await stranger.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Elsewhere", "elsewhere-previous", null, null),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/v1/orgs/elsewhere-previous/retros/{current.RetroId}/actions", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Org}/retros/{current.RetroId}/actions", CancellationToken)).StatusCode);
    }

    // ---- the scenario ----

    private sealed record RetroWithActions(Guid RetroId, IReadOnlyList<RetroActionView> Actions);

    /// <summary>The default team's three sprints from 2040-01-01, a fortnight each: two completed, the third active.</summary>
    private async Task<List<Guid>> SprintsAsync()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var ids = new List<Guid>();
        for (var n = 0; n < 3; n++)
        {
            var sprint = await SprintAsync(team.Id, new DateOnly(2040, 1, 1).AddDays(14 * n));
            (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
            if (n < 2)
                (await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/complete", new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true),
                    ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
            ids.Add(sprint.Id);
        }
        return ids;
    }

    /// <summary>
    /// A retro on the sprint, moved on to Discuss with one card of Fay's, and an action made from
    /// that card for each title, owned by Fay and due 2040-03-01.
    /// </summary>
    private async Task<RetroWithActions> RetroWithActionsAsync(Guid sprintId, params string[] titles)
    {
        var retro = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/sprints/{sprintId}/retro", new StartRetroRequest(),
            ApiTestContext.Json, CancellationToken)));
        await MoveAsync(retro.Id, RetroPhase.Write);
        var board = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards",
            new AddRetroCardRequest(retro.Columns[0].Id, "Something to follow up"), ApiTestContext.Json, CancellationToken)));
        var card = Assert.Single(board.Columns[0].Cards).Id;
        await MoveAsync(retro.Id, RetroPhase.Discuss);
        var actions = new List<RetroActionView>();
        foreach (var title in titles)
            actions.Add(Parse<RetroActionView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/actions",
                new CreateRetroActionRequest(card, null, title, AssigneeId: UserId, DueDate: new DateOnly(2040, 3, 1)), ApiTestContext.Json, CancellationToken))));
        return new RetroWithActions(retro.Id, actions);
    }

    /// <summary>A second team of the project, its completed sprint starting on the date, and a retro on it with one action.</summary>
    private async Task<Guid> OtherTeamRetroAsync(DateOnly startsOn, string title)
    {
        var team = Parse<TeamView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/projects/{Project.Key}/teams/",
            new CreateTeamRequest("Platform", "PLAT"), ApiTestContext.Json, CancellationToken)));
        var sprint = await SprintAsync(team.Id, startsOn);
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        (await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/complete", new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        return (await RetroWithActionsAsync(sprint.Id, title)).RetroId;
    }

    private async Task TransitionAsync(string key, Guid stateId)
    {
        var item = (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(key), ApiTestContext.Json, CancellationToken))!;
        await BodyAsync(Client.PostAsJsonAsync(ItemPath(key, "transition"), new TransitionRequest(stateId, item.Version), ApiTestContext.Json, CancellationToken));
    }

    private async Task<RetroActionsView> ActionsAsync(HttpClient client, Guid retroId) =>
        Parse<RetroActionsView>(await BodyAsync(client.GetAsync($"{Org}/retros/{retroId}/actions", CancellationToken)));

    private async Task MoveAsync(Guid retroId, RetroPhase phase)
    {
        var current = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retroId}", ApiTestContext.Json, CancellationToken))!;
        await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retroId}/phase", new MoveRetroPhaseRequest(phase, current.Version), ApiTestContext.Json, CancellationToken));
    }

    private async Task<SprintView> SprintAsync(Guid teamId, DateOnly startsOn) =>
        Parse<SprintView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest($"Sprint {startsOn:MMdd}", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken)));

    /// <summary>A member of the organization (and so of the organization-visible project) who is not the facilitator.</summary>
    private async Task<HttpClient> MemberAsync()
    {
        var auth = await Context.RegisterAsync($"retro-previous-{Guid.NewGuid():N}@test.local");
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
        return Context.ClientFor(auth);
    }

    private async Task<string> BodyAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {body}");
        return body;
    }

    private static T Parse<T>(string body) => JsonSerializer.Deserialize<T>(body, ApiTestContext.Json)!;
}
