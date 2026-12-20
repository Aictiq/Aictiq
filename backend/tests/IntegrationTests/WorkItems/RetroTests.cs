using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// Starting a sprint's retrospective: one per sprint however it is asked for, visible exactly
/// where the sprint is, read-only in an archived project, and run by a facilitator who can
/// hand the role on.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    [Fact]
    public async Task starting_creates_the_retro_and_starting_again_opens_the_same_one()
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));

        var created = await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var retro = (await created.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((sprint.Id, team.Id, Project.Key, "Sprint"), (retro.SprintId, retro.TeamId, retro.ProjectKey, retro.SprintName));
        Assert.Equal((RetroPhase.Setup, UserId, false), (retro.Phase, retro.Facilitator.Id, retro.IsAnonymous));
        Assert.Equal((5, 3), (retro.Voting.VotesPerPerson, retro.Voting.MaxPerTarget));
        Assert.Equal(["Went well", "To improve", "Actions"], retro.Columns.Select(x => x.Name));
        Assert.Null(retro.Timer);
        Assert.Equal(new RetroViewerView(true, true, true, RetroReadOnlyReason.None), retro.Viewer);
        Assert.EndsWith($"/retros/{retro.Id}", created.Headers.Location!.ToString(), StringComparison.Ordinal);

        // A body is optional, and a second start (here from a completed sprint) opens the first.
        (await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/complete",
            new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var again = await Client.PostAsync($"{Org}/sprints/{sprint.Id}/retro", null, CancellationToken);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(retro.Id, (await again.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!.Id);

        var read = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((retro.Id, SprintState.Completed), (read.Id, read.SprintState));
        var listed = Assert.Single((await Client.GetFromJsonAsync<List<RetroSummaryView>>($"{Org}/teams/{team.Id}/retros", ApiTestContext.Json, CancellationToken))!);
        Assert.Equal((retro.Id, sprint.Id, "Sprint", RetroPhase.Setup, UserId), (listed.Id, listed.SprintId, listed.SprintName, listed.Phase, listed.Facilitator.Id));
        Assert.Equal(1L, (long)(await ScalarAsync("SELECT count(*) FROM work.retros WHERE sprint_id = @id", sprint.Id))!);
    }

    [Fact]
    public async Task five_starts_at_once_make_one_retro()
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken)));

        Assert.All(responses, response => Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK, response.StatusCode.ToString()));
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        var ids = new HashSet<Guid>();
        foreach (var response in responses) ids.Add((await response.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!.Id);
        Assert.Single(ids);
        Assert.Equal(1L, (long)(await ScalarAsync("SELECT count(*) FROM work.retros WHERE sprint_id = @id", sprint.Id))!);
    }

    [Fact]
    public async Task a_planned_sprint_has_no_retro_yet()
    {
        var team = await DefaultTeamAsync();
        var planned = await CreateSprintAsync(team.Id, new DateOnly(2040, 1, 1));

        var response = await Client.PostAsJsonAsync($"{Org}/sprints/{planned.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retros WHERE sprint_id = @id", planned.Id))!);
    }

    [Fact]
    public async Task only_people_who_see_the_project_see_its_retros_and_guests_only_read_them()
    {
        // A private project: an organization Member who was not added cannot see it.
        var created = await Client.PostAsJsonAsync($"{Org}/projects",
            new CreateProjectRequest("Secret project", "SEC", null, ProjectVisibility.Private, null, null), ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();
        var secretTeam = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/SEC/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var secretSprint = await StartedSprintAsync(secretTeam.Id, new DateOnly(2040, 1, 1));
        var secret = await StartRetroAsync(Client, secretSprint.Id);

        using var outsider = (await JoinWithIdAsync(OrgRole.Member)).Client;
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"{Org}/retros/{secret.Id}", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"{Org}/teams/{secretTeam.Id}/retros", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsync($"{Org}/sprints/{secretSprint.Id}/retro", null, CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsJsonAsync($"{Org}/retros/{secret.Id}/facilitator",
            new HandOffRetroRequest(UserId, secret.Version), ApiTestContext.Json, CancellationToken)).StatusCode);

        // Someone outside the organization, asking through their own organization or this one.
        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Org}/retros/{secret.Id}", CancellationToken)).StatusCode);
        var theirs = await stranger.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Elsewhere", "elsewhere", null, null), ApiTestContext.Json, CancellationToken);
        theirs.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/v1/orgs/elsewhere/retros/{secret.Id}", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/v1/orgs/elsewhere/sprints/{secretSprint.Id}/retro", null, CancellationToken)).StatusCode);

        // An organization Guest reads the retros of an organization-visible project and starts none.
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        using var guest = (await JoinWithIdAsync(OrgRole.Guest)).Client;
        Assert.Equal(HttpStatusCode.Forbidden, (await guest.PostAsync($"{Org}/sprints/{sprint.Id}/retro", null, CancellationToken)).StatusCode);
        var retro = await StartRetroAsync(Client, sprint.Id);
        var seen = (await guest.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(new RetroViewerView(false, false, false, RetroReadOnlyReason.None), seen.Viewer);
        Assert.Single((await guest.GetFromJsonAsync<List<RetroSummaryView>>($"{Org}/teams/{team.Id}/retros", ApiTestContext.Json, CancellationToken))!);

        // A project Guest of a private project reads too, and is refused a start with 403.
        var projectGuest = await JoinWithIdAsync(OrgRole.Member);
        (await Client.PutAsJsonAsync($"{Org}/projects/SEC/members/{projectGuest.UserId}",
            new UpdateProjectMemberRequest(ProjectRole.Guest), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        using var secretGuest = projectGuest.Client;
        Assert.Equal(HttpStatusCode.OK, (await secretGuest.GetAsync($"{Org}/retros/{secret.Id}", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await secretGuest.PostAsync($"{Org}/sprints/{secretSprint.Id}/retro", null, CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task an_archived_project_s_retros_stay_readable_and_refuse_every_write()
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        var retro = await StartRetroAsync(Client, sprint.Id);
        var next = await CreateSprintAsync(team.Id, new DateOnly(2040, 2, 1));
        var member = await JoinWithIdAsync(OrgRole.Member);
        member.Client.Dispose();

        (await Client.PostAsync($"{Org}/projects/{Project.Key}/archive", null, CancellationToken)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Conflict, (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/retro", null, CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Client.PostAsync($"{Org}/sprints/{next.Id}/retro", null, CancellationToken)).StatusCode);
        var handOff = await Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/facilitator", new HandOffRetroRequest(member.UserId, retro.Version), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, handOff.StatusCode);
        Assert.Contains("project-archived", await handOff.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);

        var read = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((UserId, new RetroViewerView(false, true, false, RetroReadOnlyReason.Archived)), (read.Facilitator.Id, read.Viewer));
        Assert.Single((await Client.GetFromJsonAsync<List<RetroSummaryView>>($"{Org}/teams/{team.Id}/retros", ApiTestContext.Json, CancellationToken))!);
    }

    [Fact]
    public async Task the_facilitator_or_the_team_lead_hands_the_role_on_and_nobody_else()
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        var lead = await JoinWithIdAsync(OrgRole.Member);
        await SetTeamMemberAsync(team.Id, lead.UserId, isLead: true);
        var member = await JoinWithIdAsync(OrgRole.Member);
        var other = await JoinWithIdAsync(OrgRole.Member);
        using var leadClient = lead.Client;
        using var memberClient = member.Client;
        using var otherClient = other.Client;

        // A member starts it and is its facilitator; they hand it to someone else.
        var retro = await StartRetroAsync(memberClient, sprint.Id);
        Assert.Equal(member.UserId, retro.Facilitator.Id);
        var handed = await HandOffAsync(memberClient, retro.Id, other.UserId, retro.Version);
        Assert.Equal(HttpStatusCode.OK, handed.StatusCode);
        retro = (await handed.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(other.UserId, retro.Facilitator.Id);
        Assert.Equal(new RetroViewerView(true, false, false, RetroReadOnlyReason.None), retro.Viewer);

        // The former facilitator is now an ordinary member: 403.
        var refused = await HandOffAsync(memberClient, retro.Id, member.UserId, retro.Version);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);

        // The team lead takes it over while its facilitator is away.
        Assert.True((await leadClient.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!.Viewer.CanHandOff);
        var takenOver = await HandOffAsync(leadClient, retro.Id, lead.UserId, retro.Version);
        Assert.Equal(HttpStatusCode.OK, takenOver.StatusCode);
        retro = (await takenOver.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((lead.UserId, true), (retro.Facilitator.Id, retro.Viewer.IsFacilitator));

        // A stale version is a conflict, not a silent overwrite.
        Assert.Equal(HttpStatusCode.Conflict, (await HandOffAsync(leadClient, retro.Id, other.UserId, retro.Version - 1)).StatusCode);

        // The new facilitator must be a person who can take part: not an outsider, a guest or an agent.
        var outsider = await Context.RegisterAsync($"outsider-{Guid.NewGuid():N}@test.local");
        var guest = await JoinWithIdAsync(OrgRole.Guest);
        guest.Client.Dispose();
        var agent = await Client.PostAsJsonAsync($"{Org}/agents", new CreateAgentRequest("retro-bot", [Project.Id]), ApiTestContext.Json, CancellationToken);
        agent.EnsureSuccessStatusCode();
        var agentId = (await agent.Content.ReadFromJsonAsync<AgentView>(ApiTestContext.Json, CancellationToken))!.UserId;
        foreach (var target in new[] { outsider.User.Id, guest.UserId, agentId, "", "no-such-user" })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await HandOffAsync(leadClient, retro.Id, target, retro.Version)).StatusCode);

        var final = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(lead.UserId, final.Facilitator.Id);
    }

    [Fact]
    public async Task an_agent_cannot_start_a_retro_because_it_would_facilitate_it()
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        var created = await Client.PostAsJsonAsync($"{Org}/agents", new CreateAgentRequest("retro-starter", [Project.Id]), ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();
        var agentId = (await created.Content.ReadFromJsonAsync<AgentView>(ApiTestContext.Json, CancellationToken))!.UserId;
        var issued = await Client.PostAsJsonAsync($"{Org}/agents/{agentId}/tokens", new CreateAgentTokenRequest("ci", [Scopes.Read, Scopes.Write], null),
            ApiTestContext.Json, CancellationToken);
        issued.EnsureSuccessStatusCode();
        using var agent = Context.Factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            (await issued.Content.ReadFromJsonAsync<AgentTokenIssued>(ApiTestContext.Json, CancellationToken))!.Secret);

        var refused = await agent.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retros WHERE sprint_id = @id", sprint.Id))!);
        // It still reads the team's retros, like any project member.
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"{Org}/teams/{team.Id}/retros", CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task retros_are_under_forced_row_level_security()
    {
        // Every retro table, including the ones later stories add, so none ships without it.
        var unguarded = (string?)await ScalarAsync("""
            SELECT coalesce(string_agg(c.relname, ', '), '') FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'work' AND c.relkind = 'r' AND c.relname LIKE 'retro%' AND NOT (c.relrowsecurity AND c.relforcerowsecurity)
            """, Guid.Empty);
        Assert.Equal("", unguarded);
        Assert.True((bool)(await ScalarAsync("SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid = 'work.retros'::regclass", Guid.Empty))!);
    }

    [Fact]
    public async Task the_team_s_list_dates_each_retro_and_counts_a_done_retro_s_open_actions_live()
    {
        var team = await DefaultTeamAsync();
        var older = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        (await Client.PostAsJsonAsync($"{Org}/sprints/{older.Id}/complete",
            new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var done = await StartRetroAsync(Client, older.Id);
        var running = await StartRetroAsync(Client, (await StartedSprintAsync(team.Id, new DateOnly(2040, 2, 1))).Id);

        // A card, an action made from it in Discuss, then Done.
        await MoveAsync(done.Id, RetroPhase.Write);
        var written = (await (await Client.PostAsJsonAsync($"{Org}/retros/{done.Id}/cards", new AddRetroCardRequest(done.Columns[0].Id, "Keep pairing"),
            ApiTestContext.Json, CancellationToken)).Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        await MoveAsync(done.Id, RetroPhase.Discuss);
        var created = await Client.PostAsJsonAsync($"{Org}/retros/{done.Id}/actions",
            new CreateRetroActionRequest(written.Columns[0].Cards.Single().Id, null, "Pair every day"), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var action = (await created.Content.ReadFromJsonAsync<RetroActionView>(ApiTestContext.Json, CancellationToken))!;
        var finished = await MoveAsync(done.Id, RetroPhase.Done);
        Assert.Equal(RetroReadOnlyReason.Done, finished.Viewer.ReadOnlyReason);

        var list = await ListAsync(team.Id);
        Assert.Equal([running.Id, done.Id], list.Select(x => x.Id));
        var past = list[1];
        Assert.Equal((RetroPhase.Done, 1, 1, 1), (past.Phase, past.CardCount, past.ActionCount, past.OpenActionCount));
        Assert.Equal(finished.CreatedAt, past.CreatedAt);
        Assert.NotNull(past.CompletedAt);
        Assert.True(past.CompletedAt >= past.CreatedAt);
        Assert.Equal((RetroPhase.Setup, (DateTimeOffset?)null), (list[0].Phase, list[0].CompletedAt));

        // Done is final for the retro, not for its actions' items: closing one shows in the list at once.
        var completed = (await WorkflowsAsync()).Single().States.Single(x => x.Category == WorkflowStateCategory.Completed);
        var item = (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(action.ItemKey), ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsJsonAsync(ItemPath(action.ItemKey, "transition"), new TransitionRequest(completed.Id, item.Version),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var after = (await ListAsync(team.Id)).Single(x => x.Id == done.Id);
        Assert.Equal((1, 0, past.CompletedAt), (after.ActionCount, after.OpenActionCount, after.CompletedAt));

        // The read-only board opens from the list for anyone who can see the project, a Guest too.
        using var guest = (await JoinWithIdAsync(OrgRole.Guest)).Client;
        var seen = (await guest.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{done.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((RetroPhase.Done, RetroReadOnlyReason.Done), (seen.Phase, seen.Viewer.ReadOnlyReason));
        Assert.Equal("Keep pairing", seen.Columns[0].Cards.Single().Text);
    }

    private async Task<List<RetroSummaryView>> ListAsync(Guid teamId) =>
        (await Client.GetFromJsonAsync<List<RetroSummaryView>>($"{Org}/teams/{teamId}/retros", ApiTestContext.Json, CancellationToken))!;

    private async Task<RetroBoardView> MoveAsync(Guid retroId, RetroPhase phase)
    {
        var current = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retroId}", ApiTestContext.Json, CancellationToken))!;
        var response = await Client.PostAsJsonAsync($"{Org}/retros/{retroId}/phase", new MoveRetroPhaseRequest(phase, current.Version), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
    }

    private Task<HttpResponseMessage> HandOffAsync(HttpClient client, Guid retroId, string userId, uint version) =>
        client.PostAsJsonAsync($"{Org}/retros/{retroId}/facilitator", new HandOffRetroRequest(userId, version), ApiTestContext.Json, CancellationToken);

    private async Task<RetroBoardView> StartRetroAsync(HttpClient client, Guid sprintId)
    {
        var response = await client.PostAsJsonAsync($"{Org}/sprints/{sprintId}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<TeamView> DefaultTeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);

    private async Task<SprintView> CreateSprintAsync(Guid teamId, DateOnly startsOn)
    {
        var response = await Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest("Sprint", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<SprintView> StartedSprintAsync(Guid teamId, DateOnly startsOn)
    {
        var sprint = await CreateSprintAsync(teamId, startsOn);
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        return sprint;
    }

    private async Task SetTeamMemberAsync(Guid teamId, string userId, bool isLead) =>
        (await Client.PutAsJsonAsync($"{Org}/projects/{Project.Key}/teams/{teamId}/members/{userId}",
            new UpdateTeamMemberRequest(isLead, null), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

    private async Task<(string UserId, HttpClient Client)> JoinWithIdAsync(OrgRole role)
    {
        var auth = await Context.RegisterAsync($"retro-{role}-{Guid.NewGuid():N}@test.local".ToLowerInvariant());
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
        return await command.ExecuteScalarAsync(CancellationToken);
    }
}

/// <summary>
/// A read-only organization (a lapsed payment, an ended evaluation) keeps its retros readable
/// and refuses to start one, like every other project write. The billing state is replaced
/// here: what makes an organization read-only is Billing's own tests' business.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroReadOnlyOrganizationTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";
    private readonly SwitchableBillingState _billing = new();

    protected override Action<IServiceCollection>? ConfigureServices =>
        services => services.Replace(ServiceDescriptor.Singleton<IOrganizationBillingState>(_billing));

    [Fact]
    public async Task a_read_only_organization_refuses_a_start_and_still_shows_its_retros()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var first = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        var started = await Client.PostAsync($"{Org}/sprints/{first.Id}/retro", null, CancellationToken);
        started.EnsureSuccessStatusCode();
        var retro = (await started.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsJsonAsync($"{Org}/sprints/{first.Id}/complete",
            new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var second = await StartedSprintAsync(team.Id, new DateOnly(2040, 2, 1));

        _billing.ReadOnly.Add(Organization.Id);

        var refused = await Client.PostAsync($"{Org}/sprints/{second.Id}/retro", null, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("org-read-only", await refused.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        var read = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(new RetroViewerView(false, true, false, RetroReadOnlyReason.OrgReadOnly), read.Viewer);
        Assert.Single((await Client.GetFromJsonAsync<List<RetroSummaryView>>($"{Org}/teams/{team.Id}/retros", ApiTestContext.Json, CancellationToken))!);
    }

    private async Task<SprintView> StartedSprintAsync(Guid teamId, DateOnly startsOn)
    {
        var response = await Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest("Sprint", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        var sprint = (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        return sprint;
    }

    private sealed class SwitchableBillingState : IOrganizationBillingState
    {
        public System.Collections.Concurrent.ConcurrentBag<Guid> ReadOnly { get; } = [];

        public Task<bool> IsReadOnlyAsync(Guid organizationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ReadOnly.Contains(organizationId));

        public Task<string?> GetEntitledPlanAsync(Guid organizationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }
}
