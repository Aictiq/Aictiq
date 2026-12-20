using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// A team's and a project's own retro templates: listed next to the built-in ones, managed by
/// whoever manages the team (a project Admin or its lead) or, for the whole project, by a
/// project Admin, and copied into a retro that starts from one, never referenced.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroTemplatesTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    /// <summary>Requests run as the row-level-security bound role, as in production.</summary>
    protected override bool AppRole => true;

    [Fact]
    public async Task saved_templates_are_listed_after_the_built_ins_with_the_team_s_before_the_project_s()
    {
        var team = await DefaultTeamAsync();
        var other = await CreateTeamAsync("Platform", "PLAT");
        var forProject = await CreatedAsync(Client, new CreateRetroTemplateRequest(null, "zz Whole project", ["Keep", "Change"]));
        var forTeam = await CreatedAsync(Client, new CreateRetroTemplateRequest(team.Id, "Sailboat", ["Wind", "Anchors", "Rocks", "Island"], 8, 2));
        var forOther = await CreatedAsync(Client, new CreateRetroTemplateRequest(other.Id, "Platform only", ["Up", "Down"]));
        Assert.Equal((RetroTemplateScope.Project, (Guid?)null, 5, 3), (forProject.Scope, forProject.TeamId, forProject.VotesPerPerson, forProject.MaxVotesPerTarget));
        Assert.Equal((RetroTemplateScope.Team, (Guid?)team.Id, 8, 2), (forTeam.Scope, forTeam.TeamId, forTeam.VotesPerPerson, forTeam.MaxVotesPerTarget));

        var listed = await ListAsync(Client, team.Id);

        Assert.Equal(["went-well", "start-stop-continue", "mad-sad-glad", "four-ls", null, null], listed.Templates.Select(x => x.Key));
        Assert.Equal([forTeam.Id, forProject.Id], listed.Templates.Where(x => x.Id is not null).Select(x => x.Id));
        Assert.All(listed.Templates.Take(4), x => Assert.Equal((RetroTemplateScope.BuiltIn, false, (uint?)null), (x.Scope, x.CanManage, x.Version)));
        Assert.Equal(["Wind", "Anchors", "Rocks", "Island"], listed.Templates[4].Columns);
        Assert.True(listed.Templates.Skip(4).All(x => x.CanManage));
        Assert.True(listed.CanCreateTeamTemplate && listed.CanCreateProjectTemplate);
        // Another team sees the project's template and its own, not this team's.
        Assert.Equal([forOther.Id, forProject.Id], (await ListAsync(Client, other.Id)).Templates.Where(x => x.Id is not null).Select(x => x.Id));
        // The organization-wide list of built-in templates stays as it was.
        Assert.Equal(4, (await Client.GetFromJsonAsync<List<Aictiq.Modules.WorkItems.Domain.BuiltInRetroTemplate>>($"{Org}/retro-templates",
            ApiTestContext.Json, CancellationToken))!.Count);
    }

    [Fact]
    public async Task a_retro_starts_from_a_saved_template_with_copies_of_its_columns_and_vote_limits()
    {
        var team = await DefaultTeamAsync();
        var template = await CreatedAsync(Client, new CreateRetroTemplateRequest(team.Id, "Sailboat", ["Wind", "Anchors", "Rocks", "Island"], 8, 2));
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));

        var started = await StartAsync(sprint.Id, new StartRetroRequest(TemplateId: template.Id));

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var retro = (await started.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(["Wind", "Anchors", "Rocks", "Island"], retro.Columns.Select(x => x.Name));
        Assert.Equal((8, 2), (retro.Voting.VotesPerPerson, retro.Voting.MaxPerTarget));

        // Changing and then deleting the template leaves the retro as it started.
        var changed = await PatchAsync(Client, template.Id, new UpdateRetroTemplateRequest("Sailboat v2", ["Sun", "Storm"], 3, 1, template.Version!.Value));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var updated = (await changed.Content.ReadFromJsonAsync<RetroTemplateView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(Client, template.Id, updated.Version)).StatusCode);
        var after = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(["Wind", "Anchors", "Rocks", "Island"], after.Columns.Select(x => x.Name));
        Assert.Equal((8, 2), (after.Voting.VotesPerPerson, after.Voting.MaxPerTarget));

        // Starting again opens the sprint's retro, though the template it names is gone.
        var again = await StartAsync(sprint.Id, new StartRetroRequest(TemplateId: template.Id));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(retro.Id, (await again.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!.Id);

        // A project template starts any team's retro; a built-in one keeps the default limits.
        var whole = await CreatedAsync(Client, new CreateRetroTemplateRequest(null, "Whole project", ["Keep", "Change"], 4, 4));
        var platform = await CreateTeamAsync("Platform", "PLAT");
        var fromProject = await StartedAsync((await StartedSprintAsync(platform.Id, new DateOnly(2040, 1, 1))).Id, new StartRetroRequest(TemplateId: whole.Id));
        // Joined, because a tuple compares a list by reference.
        Assert.Equal(("Keep|Change", 4, 4), (string.Join("|", fromProject.Columns.Select(x => x.Name)), fromProject.Voting.VotesPerPerson, fromProject.Voting.MaxPerTarget));
        var otherTeam = await CreateTeamAsync("Mobile", "MOB");
        var builtIn = await StartedAsync((await StartedSprintAsync(otherTeam.Id, new DateOnly(2040, 1, 1))).Id, new StartRetroRequest("four-ls"));
        Assert.Equal(("Liked|Learned|Lacked|Longed for", 5, 3),
            (string.Join("|", builtIn.Columns.Select(x => x.Name)), builtIn.Voting.VotesPerPerson, builtIn.Voting.MaxPerTarget));
    }

    [Fact]
    public async Task a_template_of_another_team_or_project_is_refused_like_one_that_does_not_exist()
    {
        var team = await DefaultTeamAsync();
        var other = await CreateTeamAsync("Platform", "PLAT");
        var otherTeams = await CreatedAsync(Client, new CreateRetroTemplateRequest(other.Id, "Platform only", ["Up", "Down"]));
        (await Client.PostAsJsonAsync($"{Org}/projects", new CreateProjectRequest("Elsewhere", "ELS", null, ProjectVisibility.Organization, null, null),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var elsewhere = await CreatedAsync(Client, new CreateRetroTemplateRequest(null, "Elsewhere", ["A", "B"]), "ELS");
        var mine = await CreatedAsync(Client, new CreateRetroTemplateRequest(team.Id, "Mine", ["A", "B"]));
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));

        foreach (var request in new[]
        {
            new StartRetroRequest(TemplateId: otherTeams.Id),
            new StartRetroRequest(TemplateId: elsewhere.Id),
            new StartRetroRequest(TemplateId: Guid.NewGuid()),
            new StartRetroRequest("four-ls", mine.Id),
        })
        {
            var refused = await StartAsync(sprint.Id, request);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Contains("templateId", await refused.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        }
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retros WHERE sprint_id = @id", sprint.Id))!);
    }

    [Fact]
    public async Task a_team_lead_manages_the_team_s_templates_and_only_a_project_admin_the_project_s()
    {
        var team = await DefaultTeamAsync();
        var other = await CreateTeamAsync("Platform", "PLAT");
        var lead = await JoinWithIdAsync(OrgRole.Member);
        await SetTeamMemberAsync(team.Id, lead.UserId, isLead: true);
        var otherLead = await JoinWithIdAsync(OrgRole.Member);
        await SetTeamMemberAsync(other.Id, otherLead.UserId, isLead: true);
        using var leadClient = lead.Client;
        using var otherLeadClient = otherLead.Client;
        using var member = (await JoinWithIdAsync(OrgRole.Member)).Client;
        using var guest = (await JoinWithIdAsync(OrgRole.Guest)).Client;
        var whole = await CreatedAsync(Client, new CreateRetroTemplateRequest(null, "Whole project", ["Keep", "Change"]));

        // The lead saves, renames and deletes the team's templates.
        var saved = await CreatedAsync(leadClient, new CreateRetroTemplateRequest(team.Id, "Ours", ["Up", "Down"]));
        var renamed = await PatchAsync(leadClient, saved.Id, new UpdateRetroTemplateRequest("Ours, renamed", null, null, null, saved.Version!.Value));
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        saved = (await renamed.Content.ReadFromJsonAsync<RetroTemplateView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(("Ours, renamed", "Up|Down"), (saved.Name, string.Join("|", saved.Columns)));
        var asLead = await ListAsync(leadClient, team.Id);
        Assert.Equal((true, false), (asLead.CanCreateTeamTemplate, asLead.CanCreateProjectTemplate));
        Assert.Equal([true, false], asLead.Templates.Where(x => x.Id is not null).Select(x => x.CanManage));

        // But not the project's, nor another team's.
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(leadClient, new CreateRetroTemplateRequest(null, "Lead's project one", ["A", "B"]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PatchAsync(leadClient, whole.Id, new UpdateRetroTemplateRequest("Taken", null, null, null, whole.Version!.Value))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(leadClient, whole.Id, whole.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(otherLeadClient, new CreateRetroTemplateRequest(team.Id, "Not mine", ["A", "B"]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PatchAsync(otherLeadClient, saved.Id, new UpdateRetroTemplateRequest("Not mine", null, null, null, saved.Version!.Value))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(otherLeadClient, saved.Id, saved.Version)).StatusCode);

        // A member who leads nothing, and a guest, see the templates and change none.
        foreach (var client in new[] { member, guest })
        {
            var seen = await ListAsync(client, team.Id);
            Assert.Equal((false, false), (seen.CanCreateTeamTemplate, seen.CanCreateProjectTemplate));
            Assert.All(seen.Templates, x => Assert.False(x.CanManage));
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, new CreateRetroTemplateRequest(team.Id, "Sneaky", ["A", "B"]))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PatchAsync(client, saved.Id, new UpdateRetroTemplateRequest("Sneaky", null, null, null, saved.Version!.Value))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(client, saved.Id, saved.Version)).StatusCode);
        }

        // Anyone who may start a retro starts it from the team's template.
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        var started = await member.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(TemplateId: saved.Id), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(leadClient, saved.Id, saved.Version)).StatusCode);
        Assert.Equal([whole.Id], (await ListAsync(Client, team.Id)).Templates.Where(x => x.Id is not null).Select(x => x.Id));
    }

    [Fact]
    public async Task people_who_cannot_see_the_project_get_404_for_its_templates()
    {
        (await Client.PostAsJsonAsync($"{Org}/projects", new CreateProjectRequest("Secret project", "SEC", null, ProjectVisibility.Private, null, null),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var secretTeam = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/SEC/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var secret = await CreatedAsync(Client, new CreateRetroTemplateRequest(secretTeam.Id, "Secret", ["A", "B"]), "SEC");
        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        using var outsider = (await JoinWithIdAsync(OrgRole.Member)).Client;

        foreach (var client in new[] { outsider, stranger })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Org}/teams/{secretTeam.Id}/retro-templates", CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, new CreateRetroTemplateRequest(secretTeam.Id, "In", ["A", "B"]), "SEC")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await PatchAsync(client, secret.Id, new UpdateRetroTemplateRequest("Out", null, null, null, secret.Version!.Value))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(client, secret.Id, secret.Version)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await PatchAsync(Client, Guid.NewGuid(), new UpdateRetroTemplateRequest("Nothing", null, null, null, 1))).StatusCode);
        Assert.Equal("Secret", (string?)await ScalarAsync("SELECT name FROM work.retro_templates WHERE id = @id", secret.Id!.Value));
    }

    [Fact]
    public async Task a_template_follows_the_rules_a_retro_s_columns_and_limits_do()
    {
        var team = await DefaultTeamAsync();
        (await Client.PostAsJsonAsync($"{Org}/projects", new CreateProjectRequest("Elsewhere", "ELS", null, ProjectVisibility.Organization, null, null),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var elsewhereTeam = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/ELS/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);

        foreach (var (field, request) in new (string, CreateRetroTemplateRequest)[]
        {
            ("name", new(team.Id, "   ", ["A", "B"])),
            ("name", new(team.Id, new string('n', 81), ["A", "B"])),
            ("columns", new(team.Id, "One column", ["A"])),
            ("columns", new(team.Id, "Seven", [.. Enumerable.Range(1, 7).Select(n => $"C{n}")])),
            ("columns", new(team.Id, "Blank", ["A", "  "])),
            ("columns", new(team.Id, "Long", ["A", new string('c', 61)])),
            ("columns", new(team.Id, "Twins", ["Same", "same"])),
            ("votesPerPerson", new(team.Id, "None", ["A", "B"], 0)),
            ("votesPerPerson", new(team.Id, "Many", ["A", "B"], 21)),
            ("maxVotesPerTarget", new(team.Id, "Over", ["A", "B"], 3, 4)),
            ("teamId", new(elsewhereTeam.Id, "Their team", ["A", "B"])),
        })
        {
            var refused = await PostAsync(Client, request);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Contains($"\"{field}\"", await refused.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        }

        // The limits themselves are fine, and names are trimmed.
        var widest = await CreatedAsync(Client, new CreateRetroTemplateRequest(team.Id, $"  {new string('n', 80)}  ",
            [new string('c', 60), .. Enumerable.Range(2, 5).Select(n => $" C{n} ")], 20, 20));
        Assert.Equal((new string('n', 80), "C2"), (widest.Name, widest.Columns[1]));

        // A name is unique in its team or project, ignoring case; a team and its project may share one.
        await CreatedAsync(Client, new CreateRetroTemplateRequest(team.Id, "Sailboat", ["A", "B"]));
        // A taken name is said on the name field, unlike a stale version, so a form can keep its edits.
        await AssertNameTakenAsync(PostAsync(Client, new CreateRetroTemplateRequest(team.Id, "SAILBOAT", ["A", "B"])));
        await CreatedAsync(Client, new CreateRetroTemplateRequest(null, "Sailboat", ["A", "B"]));
        await AssertNameTakenAsync(PostAsync(Client, new CreateRetroTemplateRequest(null, "sailboat", ["A", "B"])));

        // An edit is checked the same way, with the fields it leaves out as they are.
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await PatchAsync(Client, widest.Id, new UpdateRetroTemplateRequest(null, null, 2, null, widest.Version!.Value))).StatusCode);
        await AssertNameTakenAsync(PatchAsync(Client, widest.Id, new UpdateRetroTemplateRequest("sailBOAT", null, null, null, widest.Version!.Value)));

        // Names at the edges of case rules: whichever side decides they are alike, the answer is a
        // 422 on columns (or the template is saved), never a database error.
        foreach (var twins in new[] { new[] { "Straße", "STRASSE" }, ["ǅemal", "ǆemal"], ["Kelvin", "\u212Aelvin"] })
        {
            var response = await PostAsync(Client, new CreateRetroTemplateRequest(team.Id, $"Twins {Guid.NewGuid():N}", twins));
            Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity, $"{twins[1]}: {response.StatusCode}");
        }
    }

    private async Task AssertNameTakenAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("\"name\"", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task changes_are_a_compare_and_swap_on_the_template_s_version()
    {
        var team = await DefaultTeamAsync();
        var template = await CreatedAsync(Client, new CreateRetroTemplateRequest(team.Id, "Sailboat", ["Wind", "Rocks"]));
        var changed = await PatchAsync(Client, template.Id, new UpdateRetroTemplateRequest(null, ["Wind", "Rocks", "Island"], null, null, template.Version!.Value));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var current = (await changed.Content.ReadFromJsonAsync<RetroTemplateView>(ApiTestContext.Json, CancellationToken))!;
        Assert.NotEqual(template.Version, current.Version);

        // Both written from the first read: neither overwrites the change made since.
        Assert.Equal(HttpStatusCode.Conflict, (await PatchAsync(Client, template.Id, new UpdateRetroTemplateRequest("Stale", null, null, null, template.Version!.Value))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await DeleteAsync(Client, template.Id, template.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Client.DeleteAsync($"{Org}/retro-templates/{template.Id}", CancellationToken)).StatusCode);
        var listed = Assert.Single((await ListAsync(Client, team.Id)).Templates, x => x.Id == template.Id);
        Assert.Equal(("Sailboat", "Wind|Rocks|Island", current.Version), (listed.Name, string.Join("|", listed.Columns), listed.Version));

        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(Client, template.Id, current.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(Client, template.Id, current.Version)).StatusCode);
    }

    [Fact]
    public async Task an_archived_project_keeps_its_templates_readable_and_refuses_changes()
    {
        var team = await DefaultTeamAsync();
        var template = await CreatedAsync(Client, new CreateRetroTemplateRequest(team.Id, "Sailboat", ["Wind", "Rocks"]));
        (await Client.PostAsync($"{Org}/projects/{Project.Key}/archive", null, CancellationToken)).EnsureSuccessStatusCode();

        // Listed, and offered for no change, not even to a project Admin.
        var listed = await ListAsync(Client, team.Id);
        Assert.False(Assert.Single(listed.Templates, x => x.Id == template.Id).CanManage);
        Assert.Equal((false, false), (listed.CanCreateTeamTemplate, listed.CanCreateProjectTemplate));
        foreach (var response in new[]
        {
            await PostAsync(Client, new CreateRetroTemplateRequest(team.Id, "New", ["A", "B"])),
            await PatchAsync(Client, template.Id, new UpdateRetroTemplateRequest("Renamed", null, null, null, template.Version!.Value)),
            await DeleteAsync(Client, template.Id, template.Version),
        })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("project-archived", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        }
    }

    // ---- helpers ----

    private async Task<RetroTemplatesView> ListAsync(HttpClient client, Guid teamId) =>
        (await client.GetFromJsonAsync<RetroTemplatesView>($"{Org}/teams/{teamId}/retro-templates", ApiTestContext.Json, CancellationToken))!;

    private Task<HttpResponseMessage> PostAsync(HttpClient client, CreateRetroTemplateRequest request, string? projectKey = null) =>
        client.PostAsJsonAsync($"{Org}/projects/{projectKey ?? Project.Key}/retro-templates", request, ApiTestContext.Json, CancellationToken);

    private async Task<RetroTemplateView> CreatedAsync(HttpClient client, CreateRetroTemplateRequest request, string? projectKey = null)
    {
        var response = await PostAsync(client, request, projectKey);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<RetroTemplateView>(ApiTestContext.Json, CancellationToken))!;
    }

    private Task<HttpResponseMessage> PatchAsync(HttpClient client, Guid? templateId, UpdateRetroTemplateRequest request) =>
        client.PatchAsJsonAsync($"{Org}/retro-templates/{templateId}", request, ApiTestContext.Json, CancellationToken);

    private Task<HttpResponseMessage> DeleteAsync(HttpClient client, Guid? templateId, uint? version) =>
        client.DeleteAsync($"{Org}/retro-templates/{templateId}?version={version}", CancellationToken);

    private Task<HttpResponseMessage> StartAsync(Guid sprintId, StartRetroRequest request) =>
        Client.PostAsJsonAsync($"{Org}/sprints/{sprintId}/retro", request, ApiTestContext.Json, CancellationToken);

    private async Task<RetroBoardView> StartedAsync(Guid sprintId, StartRetroRequest request)
    {
        var response = await StartAsync(sprintId, request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<TeamView> DefaultTeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);

    private async Task<TeamView> CreateTeamAsync(string name, string key)
    {
        var response = await Client.PostAsJsonAsync($"{Org}/projects/{Project.Key}/teams/", new CreateTeamRequest(name, key), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<TeamView>(ApiTestContext.Json, CancellationToken))!;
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

    private async Task SetTeamMemberAsync(Guid teamId, string userId, bool isLead) =>
        (await Client.PutAsJsonAsync($"{Org}/projects/{Project.Key}/teams/{teamId}/members/{userId}",
            new UpdateTeamMemberRequest(isLead, null), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

    private async Task<(string UserId, HttpClient Client)> JoinWithIdAsync(OrgRole role)
    {
        var auth = await Context.RegisterAsync($"retro-templates-{role}-{Guid.NewGuid():N}@test.local".ToLowerInvariant());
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
        var value = await command.ExecuteScalarAsync(CancellationToken);
        return value is DBNull ? null : value;
    }
}
