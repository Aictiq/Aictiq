using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Authorization;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// The sprint lifecycle (create, edit, delete, start, complete, capacity) belongs to a
/// project Admin, which an organization Owner or Admin is implicitly, and the team's lead.
/// Members still plan work into sprints and move it on the taskboard.
/// </summary>
[Trait("Category", "Planning")]
public sealed class SprintPermissionTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    [Fact]
    public async Task admins_owners_and_the_team_lead_run_the_whole_sprint_lifecycle()
    {
        var team = await DefaultTeamAsync();
        using var orgAdmin = await JoinAsync(OrgRole.Admin);
        using var projectAdmin = await JoinAsync(OrgRole.Member, ProjectRole.Admin);
        var leadJoin = await JoinWithIdAsync(OrgRole.Member);
        using var lead = leadJoin.Client;
        await SetTeamMemberAsync(team.Id, leadJoin.UserId, isLead: true);

        var year = 2040;
        foreach (var client in new[] { Client, orgAdmin, projectAdmin, lead })
        {
            Assert.True((await TeamAsync(client, team.Id)).CanManage);
            var starts = new DateOnly(year++, 1, 1);
            var created = await client.PostAsJsonAsync($"{Org}/teams/{team.Id}/sprints",
                new CreateSprintRequest("Run", null, starts, starts.AddDays(14)), ApiTestContext.Json, CancellationToken);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var sprint = (await created.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;

            var renamed = await client.PatchAsJsonAsync($"{Org}/sprints/{sprint.Id}",
                new UpdateSprintRequest("Renamed", "A goal", null, starts.AddDays(10), null, sprint.Version), ApiTestContext.Json, CancellationToken);
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{Org}/sprints/{sprint.Id}/capacity",
                new UpdateSprintCapacityRequest([]), ApiTestContext.Json, CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/complete",
                new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken)).StatusCode);

            var spare = await CreateSprintAsync(client, team.Id, starts.AddMonths(6));
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Org}/sprints/{spare.Id}", CancellationToken)).StatusCode);
        }
    }

    [Fact]
    public async Task members_guests_and_another_team_s_lead_are_refused_with_403_and_strangers_with_404()
    {
        var team = await DefaultTeamAsync();
        var other = await CreateTeamAsync("Other", "OTH");
        var planned = await CreateSprintAsync(Client, team.Id, new DateOnly(2040, 1, 1));
        var active = await CreateSprintAsync(Client, team.Id, new DateOnly(2040, 2, 1));
        (await Client.PostAsync($"{Org}/sprints/{active.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();

        using var member = await JoinAsync(OrgRole.Member);
        // An explicit project Guest is read-only even though the organization role alone
        // would make them a Member of this organization-visible project.
        using var projectGuest = await JoinAsync(OrgRole.Member, ProjectRole.Guest);
        var guestLeadJoin = await JoinWithIdAsync(OrgRole.Member, ProjectRole.Guest);
        using var guestLead = guestLeadJoin.Client;
        // A guest cannot be made a lead any more; one flagged before that rule still cannot run sprints.
        var refusedLead = await Client.PutAsJsonAsync($"{Org}/projects/{Project.Key}/teams/{team.Id}/members/{guestLeadJoin.UserId}",
            new UpdateTeamMemberRequest(true, null), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refusedLead.StatusCode);
        await SetTeamMemberAsync(team.Id, guestLeadJoin.UserId, isLead: false);
        await using (var connection = new NpgsqlConnection(Context.ConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using var command = new NpgsqlCommand("UPDATE tenancy.team_members SET is_lead = true WHERE team_id = @team AND user_id = @user", connection);
            command.Parameters.AddWithValue("team", team.Id);
            command.Parameters.AddWithValue("user", guestLeadJoin.UserId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(CancellationToken));
        }
        var otherLeadJoin = await JoinWithIdAsync(OrgRole.Member);
        using var otherLead = otherLeadJoin.Client;
        await SetTeamMemberAsync(other.Id, otherLeadJoin.UserId, isLead: true);
        using var orgGuest = await JoinAsync(OrgRole.Guest);

        Assert.True((await TeamAsync(otherLead, other.Id)).CanManage);
        foreach (var client in new[] { member, projectGuest, guestLead, otherLead, orgGuest })
        {
            Assert.False((await TeamAsync(client, team.Id)).CanManage);
            foreach (var response in await LifecycleAsync(client, team.Id, planned, active))
            {
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            }
            // They still read sprints and capacity.
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Org}/teams/{team.Id}/sprints", CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Org}/sprints/{active.Id}/capacity", CancellationToken)).StatusCode);
        }

        var refusal = await member.PostAsync($"{Org}/sprints/{planned.Id}/start", null, CancellationToken);
        Assert.Contains("Only a project admin or the team lead can manage sprints.", await refusal.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);

        // Someone outside the organization cannot see the sprint, so they cannot be told it exists.
        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"{Org}/sprints/{planned.Id}/start", null, CancellationToken)).StatusCode);

        var unchanged = (await Client.GetFromJsonAsync<SprintView>($"{Org}/sprints/{planned.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((SprintState.Planned, "Sprint"), (unchanged.State, unchanged.Name));
        Assert.Equal(SprintState.Active, (await Client.GetFromJsonAsync<SprintView>($"{Org}/sprints/{active.Id}", ApiTestContext.Json, CancellationToken))!.State);
    }

    [Fact]
    public async Task members_still_plan_items_into_the_active_sprint_and_move_them_on_its_board()
    {
        var team = await DefaultTeamAsync();
        var active = await CreateSprintAsync(Client, team.Id, new DateOnly(2040, 1, 1));
        (await Client.PostAsync($"{Org}/sprints/{active.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        (await Client.GetAsync($"{Org}/teams/{team.Id}/board", CancellationToken)).EnsureSuccessStatusCode();
        var item = await CreateAsync(WorkItemType.Bug, "Pulled in mid-sprint");
        using var member = await JoinAsync(OrgRole.Member);

        var added = await member.PostAsJsonAsync($"{Org}/projects/{Project.Key}/items/bulk",
            new BulkUpdateItemsRequest([item.Key], new BulkItemSet(null, null, null, team.Id, active.Id, null, null),
                new Dictionary<string, uint> { [item.Key] = item.Version }), ApiTestContext.Json, CancellationToken);
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync(CancellationToken));
        item = (await member.GetFromJsonAsync<WorkItemView>(ItemPath(item.Key), ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(active.Id, item.SprintId);

        var activeState = (await WorkflowsAsync()).Single(x => x.IsDefault).States.First(x => x.Category == WorkflowStateCategory.Active);
        var moved = await member.PostAsJsonAsync(ItemPath(item.Key, "board-move"), new BoardMoveRequest(activeState.Id, null, item.Version),
            ApiTestContext.Json, CancellationToken);
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync(CancellationToken));
        item = (await member.GetFromJsonAsync<WorkItemView>(ItemPath(item.Key), ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(activeState.Id, item.StateId);

        var removed = await member.PostAsJsonAsync(ItemPath(item.Key, "move"),
            new MoveItemRequest(null, null, null, null, null, item.Version, RemoveSprint: true), ApiTestContext.Json, CancellationToken);
        Assert.True(removed.IsSuccessStatusCode, await removed.Content.ReadAsStringAsync(CancellationToken));
        Assert.Null((await member.GetFromJsonAsync<WorkItemView>(ItemPath(item.Key), ApiTestContext.Json, CancellationToken))!.SprintId);
    }

    [Fact]
    public async Task an_agent_runs_sprints_only_when_its_owner_may_and_its_own_lead_flag_grants_nothing()
    {
        var team = await DefaultTeamAsync();
        var ownerJoin = await JoinWithIdAsync(OrgRole.Admin);
        using var owner = ownerJoin.Client;
        var created = await owner.PostAsJsonAsync($"{Org}/agents", new CreateAgentRequest("planner", [Project.Id]), ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();
        var agentId = (await created.Content.ReadFromJsonAsync<AgentView>(ApiTestContext.Json, CancellationToken))!.UserId;
        var issued = await owner.PostAsJsonAsync($"{Org}/agents/{agentId}/tokens", new CreateAgentTokenRequest("ci", [Scopes.Read, Scopes.Write], null),
            ApiTestContext.Json, CancellationToken);
        issued.EnsureSuccessStatusCode();
        using var agent = Context.Factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            (await issued.Content.ReadFromJsonAsync<Aictiq.SharedKernel.Contracts.AgentTokenIssued>(ApiTestContext.Json, CancellationToken))!.Secret);

        // Its owner is an organization Admin, so a project Admin: the agent runs the team's sprints.
        Assert.True((await TeamAsync(agent, team.Id)).CanManage);
        var first = await CreateSprintAsync(agent, team.Id, new DateOnly(2040, 1, 1));

        // The owner becomes a plain Member: the agent is refused, even once it is named lead itself.
        (await Client.PutAsJsonAsync($"{Org}/members/{ownerJoin.UserId}", new UpdateMemberRequest(OrgRole.Member), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        await SetTeamMemberAsync(team.Id, agentId, isLead: true);
        Assert.False((await TeamAsync(agent, team.Id)).CanManage);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsync($"{Org}/sprints/{first.Id}/start", null, CancellationToken)).StatusCode);

        // The owner leads the team: so may their agent.
        await SetTeamMemberAsync(team.Id, ownerJoin.UserId, isLead: true);
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsync($"{Org}/sprints/{first.Id}/start", null, CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task nobody_may_manage_a_team_of_an_archived_project()
    {
        var team = await DefaultTeamAsync();
        Assert.True(team.CanManage);
        (await Client.PostAsync($"{Org}/projects/{Project.Key}/archive", null, CancellationToken)).EnsureSuccessStatusCode();
        Assert.False((await TeamAsync(Client, team.Id)).CanManage);
    }

    private async Task<List<HttpResponseMessage>> LifecycleAsync(HttpClient client, Guid teamId, SprintView planned, SprintView active) =>
    [
        await client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest("Not mine", null, new DateOnly(2041, 1, 1), new DateOnly(2041, 1, 15)), ApiTestContext.Json, CancellationToken),
        await client.PatchAsJsonAsync($"{Org}/sprints/{planned.Id}",
            new UpdateSprintRequest("Renamed", null, null, null, null, planned.Version), ApiTestContext.Json, CancellationToken),
        await client.PutAsJsonAsync($"{Org}/sprints/{planned.Id}/capacity", new UpdateSprintCapacityRequest([]), ApiTestContext.Json, CancellationToken),
        await client.PostAsync($"{Org}/sprints/{planned.Id}/start", null, CancellationToken),
        await client.PostAsJsonAsync($"{Org}/sprints/{active.Id}/complete",
            new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken),
        await client.DeleteAsync($"{Org}/sprints/{planned.Id}", CancellationToken),
    ];

    private async Task<TeamView> DefaultTeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);

    private async Task<TeamView> TeamAsync(HttpClient client, Guid teamId) =>
        (await client.GetFromJsonAsync<TeamView>($"{Org}/projects/{Project.Key}/teams/{teamId}", ApiTestContext.Json, CancellationToken))!;

    private async Task<TeamView> CreateTeamAsync(string name, string key)
    {
        var response = await Client.PostAsJsonAsync($"{Org}/projects/{Project.Key}/teams/", new CreateTeamRequest(name, key), ApiTestContext.Json, CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TeamView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<SprintView> CreateSprintAsync(HttpClient client, Guid teamId, DateOnly startsOn)
    {
        var response = await client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest("Sprint", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task SetTeamMemberAsync(Guid teamId, string userId, bool isLead) =>
        (await Client.PutAsJsonAsync($"{Org}/projects/{Project.Key}/teams/{teamId}/members/{userId}",
            new UpdateTeamMemberRequest(isLead, null), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

    private async Task<HttpClient> JoinAsync(OrgRole role, ProjectRole? projectRole = null) => (await JoinWithIdAsync(role, projectRole)).Client;

    private async Task<(string UserId, HttpClient Client)> JoinWithIdAsync(OrgRole role, ProjectRole? projectRole = null)
    {
        var auth = await Context.RegisterAsync($"sprint-{role}-{Guid.NewGuid():N}@test.local".ToLowerInvariant());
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
        if (projectRole is { } explicitRole)
            (await Client.PutAsJsonAsync($"{Org}/projects/{Project.Key}/members/{auth.User.Id}",
                new UpdateProjectMemberRequest(explicitRole), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        return (auth.User.Id, Context.ClientFor(auth));
    }
}
