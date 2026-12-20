using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// The retro's mood check: a person's score never comes back, not even to them, and the team's
/// result shows only once the check has closed with at least three scores. Every assertion about
/// what a response holds is made on the raw JSON, so a field nobody thought of cannot carry a
/// score either.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroMoodTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";
    private readonly RecordingPublisher _realtime = new();
    private readonly SwitchableBillingState _billing = new();

    /// <summary>Requests run as the RLS-bound app role; the raw SQL here uses the admin connection.</summary>
    protected override bool AppRole => true;

    protected override Action<IServiceCollection>? ConfigureServices =>
        services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IRealtimePublisher>(_realtime));
            services.Replace(ServiceDescriptor.Singleton<IOrganizationBillingState>(_billing));
        };

    /// <summary>Every property a mood response has; a new one has to be added here on purpose.</summary>
    private static readonly string[] MoodFields = ["average", "distribution", "enabled", "minVoters", "myVoteCast", "open", "voters"];

    [Fact]
    public async Task nobody_reads_a_score_and_the_result_shows_once_the_check_closes_with_three_scores()
    {
        var retro = await RetroWithMoodCheckAsync();
        var alice = await JoinAsync(OrgRole.Member, "Alice");
        var bob = await JoinAsync(OrgRole.Member, "Bob");
        var carol = await JoinAsync(OrgRole.Member, "Carol");

        // Scored in Setup: the answer says that Alice scored, never what.
        var scored = await ScoreAsync(alice.Client, retro.Id, 5);
        Assert.Equal(HttpStatusCode.OK, scored.StatusCode);
        var own = await MoodJsonAsync(scored);
        AssertShape(own);
        Assert.Equal((true, true, 1, true, 3), (own.GetProperty("enabled").GetBoolean(), own.GetProperty("open").GetBoolean(),
            own.GetProperty("voters").GetInt32(), own.GetProperty("myVoteCast").GetBoolean(), own.GetProperty("minVoters").GetInt32()));
        AssertNoResult(own);

        // Write: Bob changes his mind, and a third score is no result while the check is open.
        await MoveAsync(retro.Id, RetroPhase.Write);
        Assert.Equal(HttpStatusCode.OK, (await ScoreAsync(bob.Client, retro.Id, 1)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ScoreAsync(bob.Client, retro.Id, 2)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ScoreAsync(carol.Client, retro.Id, 4)).StatusCode);
        var open = await GetMoodAsync(Client, retro.Id);
        AssertShape(open);
        Assert.Equal((3, false, true), (open.GetProperty("voters").GetInt32(), open.GetProperty("myVoteCast").GetBoolean(), open.GetProperty("open").GetBoolean()));
        AssertNoResult(open);
        Assert.Equal(3L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_moods WHERE retro_id = @id", retro.Id))!);
        Assert.Equal(2L, (long)(await ScalarAsync("SELECT score::bigint FROM work.retro_moods WHERE retro_id = @id AND voter_id = @voter",
            retro.Id, ("voter", bob.Id)))!);

        // Grouping closes the check: everyone who can see the retro, a Guest too, reads the result.
        await MoveAsync(retro.Id, RetroPhase.Group);
        var guest = await JoinAsync(OrgRole.Guest, "Gina");
        foreach (var (client, voted) in new[] { (alice.Client, true), (bob.Client, true), (Client, false), (guest.Client, false) })
        {
            var response = await client.GetAsync($"{Org}/retros/{retro.Id}/mood", CancellationToken);
            var body = await response.Content.ReadAsStringAsync(CancellationToken);
            Assert.True(response.IsSuccessStatusCode, body);
            var mood = JsonDocument.Parse(body).RootElement;
            AssertShape(mood);
            Assert.Equal((false, 3, voted), (mood.GetProperty("open").GetBoolean(), mood.GetProperty("voters").GetInt32(), mood.GetProperty("myVoteCast").GetBoolean()));
            Assert.Equal(3.67, mood.GetProperty("average").GetDouble());
            Assert.Equal([0, 1, 0, 1, 1], mood.GetProperty("distribution").EnumerateArray().Select(x => x.GetInt32()));
            foreach (var person in new[] { alice, bob, carol })
            {
                Assert.DoesNotContain(person.Id, body, StringComparison.Ordinal);
                Assert.DoesNotContain(person.LastName, body, StringComparison.Ordinal);
            }
        }

        // The check is closed for good: no new score, no changed one.
        var late = await ScoreAsync(alice.Client, retro.Id, 1);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Contains("retro-mood-closed", await late.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal(5L, (long)(await ScalarAsync("SELECT score::bigint FROM work.retro_moods WHERE retro_id = @id AND voter_id = @voter",
            retro.Id, ("voter", alice.Id)))!);
    }

    [Fact]
    public async Task with_fewer_than_three_scores_the_result_never_shows()
    {
        var retro = await RetroWithMoodCheckAsync();
        var alice = await JoinAsync(OrgRole.Member, "Alice");
        Assert.Equal(HttpStatusCode.OK, (await ScoreAsync(alice.Client, retro.Id, 1)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ScoreAsync(Client, retro.Id, 5)).StatusCode);

        foreach (var phase in new[] { RetroPhase.Group, RetroPhase.Discuss, RetroPhase.Done })
        {
            await MoveAsync(retro.Id, phase);
            foreach (var client in new[] { alice.Client, Client })
            {
                var mood = await GetMoodAsync(client, retro.Id);
                AssertShape(mood);
                Assert.Equal((2, false), (mood.GetProperty("voters").GetInt32(), mood.GetProperty("open").GetBoolean()));
                AssertNoResult(mood);
            }
        }

        // Done is final: a score is refused as any write is.
        var done = await ScoreAsync(alice.Client, retro.Id, 3);
        Assert.Equal(HttpStatusCode.Conflict, done.StatusCode);
        Assert.Contains("retro-done", await done.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task only_people_taking_part_score_and_only_while_the_check_is_open()
    {
        var team = await DefaultTeamAsync();
        var retro = await StartRetroAsync((await StartedSprintAsync(team.Id)).Id);

        // No mood check: nothing to score, and nothing to read but that.
        var off = await ScoreAsync(Client, retro.Id, 3);
        Assert.Equal(HttpStatusCode.Conflict, off.StatusCode);
        Assert.Contains("retro-mood-closed", await off.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        var none = await GetMoodAsync(Client, retro.Id);
        AssertShape(none);
        Assert.Equal((false, false, 0, false), (none.GetProperty("enabled").GetBoolean(), none.GetProperty("open").GetBoolean(),
            none.GetProperty("voters").GetInt32(), none.GetProperty("myVoteCast").GetBoolean()));
        Assert.False((await BoardAsync(Client, retro.Id)).MoodCheck);

        retro = await SettingsAsync(retro, moodCheck: true);
        Assert.True(retro.MoodCheck);

        // A score is 1 to 5.
        foreach (var score in new[] { 0, 6, -1 })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ScoreAsync(Client, retro.Id, score)).StatusCode);

        // A Guest reads and does not score; an agent does not score at all.
        var guest = await JoinAsync(OrgRole.Guest, "Gina");
        Assert.Equal(HttpStatusCode.OK, (await guest.Client.GetAsync($"{Org}/retros/{retro.Id}/mood", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ScoreAsync(guest.Client, retro.Id, 3)).StatusCode);
        using var agent = await AgentClientAsync();
        var refused = await ScoreAsync(agent, retro.Id, 3);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("agent", await refused.Content.ReadAsStringAsync(CancellationToken), StringComparison.OrdinalIgnoreCase);

        // Someone who cannot see the retro, or a retro that does not exist, is a 404.
        Assert.Equal(HttpStatusCode.NotFound, (await ScoreAsync(Client, Guid.NewGuid(), 3)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"{Org}/retros/{Guid.NewGuid()}/mood", CancellationToken)).StatusCode);
        var outsider = await Context.RegisterAsync($"retro-mood-outsider-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(outsider);
        Assert.Equal(HttpStatusCode.NotFound, (await ScoreAsync(stranger, retro.Id, 3)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Org}/retros/{retro.Id}/mood", CancellationToken)).StatusCode);

        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_moods WHERE retro_id = @id", retro.Id))!);
    }

    [Fact]
    public async Task the_facilitator_turns_the_check_on_or_off_in_setup_and_off_clears_the_scores()
    {
        var retro = await RetroWithMoodCheckAsync();
        var alice = await JoinAsync(OrgRole.Member, "Alice");
        Assert.Equal(HttpStatusCode.OK, (await ScoreAsync(alice.Client, retro.Id, 2)).StatusCode);

        // Only the facilitator changes it.
        var notHers = await alice.Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
            new UpdateRetroSettingsRequest(null, null, null, null, retro.Version, MoodCheck: false), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, notHers.StatusCode);

        // Off clears every score, and a stale version changes nothing.
        retro = await BoardAsync(Client, retro.Id);
        var stale = await Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
            new UpdateRetroSettingsRequest(null, null, null, null, retro.Version - 1, MoodCheck: false), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(1L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_moods WHERE retro_id = @id", retro.Id))!);
        _realtime.Clear();
        retro = await SettingsAsync(retro, moodCheck: false);
        Assert.False(retro.MoodCheck);
        Assert.Single(_realtime.Drain());
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_moods WHERE retro_id = @id", retro.Id))!);
        var cleared = await GetMoodAsync(alice.Client, retro.Id);
        Assert.Equal((false, 0, false), (cleared.GetProperty("enabled").GetBoolean(), cleared.GetProperty("voters").GetInt32(),
            cleared.GetProperty("myVoteCast").GetBoolean()));

        // Back on, it starts empty.
        retro = await SettingsAsync(retro, moodCheck: true);
        var fresh = await GetMoodAsync(alice.Client, retro.Id);
        Assert.Equal((true, 0, false), (fresh.GetProperty("enabled").GetBoolean(), fresh.GetProperty("voters").GetInt32(),
            fresh.GetProperty("myVoteCast").GetBoolean()));

        // Once writing starts the setting stays as it is; sending its current value is no change.
        retro = await MoveAsync(retro.Id, RetroPhase.Write);
        var late = await Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
            new UpdateRetroSettingsRequest(null, null, null, null, retro.Version, MoodCheck: false), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Contains("retro-phase", await late.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
            new UpdateRetroSettingsRequest(null, null, null, null, retro.Version, MoodCheck: true), ApiTestContext.Json, CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task a_score_pushes_nothing()
    {
        var retro = await RetroWithMoodCheckAsync();
        var alice = await JoinAsync(OrgRole.Member, "Alice");
        _realtime.Clear();

        Assert.Equal(HttpStatusCode.OK, (await ScoreAsync(alice.Client, retro.Id, 4)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ScoreAsync(alice.Client, retro.Id, 3)).StatusCode);

        // Nothing at all, not only no retro.changed.
        Assert.Empty(_realtime.All());
    }

    [Fact]
    public async Task a_project_guest_who_is_an_organization_member_cannot_score()
    {
        var retro = await RetroWithMoodCheckAsync();
        var grace = await JoinAsync(OrgRole.Member, "Grace");
        (await Client.PutAsJsonAsync($"{Org}/projects/{Project.Key}/members/{grace.Id}", new UpdateProjectMemberRequest(ProjectRole.Guest),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        // Private, so the explicit Guest role is Grace's effective one: in a project the whole
        // organization sees, an organization Member stays a project Member whatever role is set.
        var project = (await Client.GetFromJsonAsync<ProjectView>($"{Org}/projects/{Project.Key}", ApiTestContext.Json, CancellationToken))!;
        (await Client.PatchAsJsonAsync($"{Org}/projects/{Project.Key}", new UpdateProjectRequest(null, null, ProjectVisibility.Private, null, null, project.Version),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        // The organization role passes the route; the project role is what refuses.
        Assert.Equal(HttpStatusCode.OK, (await grace.Client.GetAsync($"{Org}/retros/{retro.Id}/mood", CancellationToken)).StatusCode);
        var refused = await ScoreAsync(grace.Client, retro.Id, 4);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("insufficient-role", await refused.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_moods WHERE retro_id = @id", retro.Id))!);
    }

    [Fact]
    public async Task an_archived_project_or_a_read_only_organization_takes_no_score_and_still_shows_the_check()
    {
        var retro = await RetroWithMoodCheckAsync();

        _billing.ReadOnly.Add(Organization.Id);
        var readOnly = await ScoreAsync(Client, retro.Id, 4);
        Assert.Equal(HttpStatusCode.Conflict, readOnly.StatusCode);
        Assert.Contains("org-read-only", await readOnly.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.True((await GetMoodAsync(Client, retro.Id)).GetProperty("enabled").GetBoolean());
        _billing.ReadOnly.Clear();

        (await Client.PostAsync($"{Org}/projects/{Project.Key}/archive", null, CancellationToken)).EnsureSuccessStatusCode();
        var archived = await ScoreAsync(Client, retro.Id, 4);
        Assert.Equal(HttpStatusCode.Conflict, archived.StatusCode);
        Assert.Contains("project-archived", await archived.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.True((await GetMoodAsync(Client, retro.Id)).GetProperty("enabled").GetBoolean());

        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_moods WHERE retro_id = @id", retro.Id))!);
    }

    [Fact]
    public async Task a_score_after_the_check_closed_is_refused_by_the_database()
    {
        var retro = await RetroWithMoodCheckAsync();
        await MoveAsync(retro.Id, RetroPhase.Group);

        // Straight into the table as the owner of the schema: the trigger, not the endpoint, refuses.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync("""
            INSERT INTO work.retro_moods (id, organization_id, retro_id, voter_id, score)
            SELECT gen_random_uuid(), organization_id, id, 'someone', 3 FROM work.retros WHERE id = @id
            """, retro.Id));
        Assert.Equal("retro_mood_closed", refused.MessageText);
    }

    private static void AssertShape(JsonElement mood) =>
        Assert.Equal(MoodFields, mood.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));

    private static void AssertNoResult(JsonElement mood)
    {
        Assert.Equal(JsonValueKind.Null, mood.GetProperty("average").ValueKind);
        Assert.Equal(JsonValueKind.Null, mood.GetProperty("distribution").ValueKind);
    }

    /// <summary>A retro of a started sprint, still in Setup, with its mood check on.</summary>
    private async Task<RetroBoardView> RetroWithMoodCheckAsync()
    {
        var team = await DefaultTeamAsync();
        var retro = await StartRetroAsync((await StartedSprintAsync(team.Id)).Id);
        retro = await SettingsAsync(retro, moodCheck: true);
        Assert.True(retro.MoodCheck);
        return retro;
    }

    private async Task<RetroBoardView> SettingsAsync(RetroBoardView retro, bool moodCheck)
    {
        var response = await Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
            new UpdateRetroSettingsRequest(null, null, null, null, retro.Version, MoodCheck: moodCheck), ApiTestContext.Json, CancellationToken);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.Contains($"\"moodCheck\":{(moodCheck ? "true" : "false")}", body, StringComparison.Ordinal);
        return Parse<RetroBoardView>(body);
    }

    private Task<HttpResponseMessage> ScoreAsync(HttpClient client, Guid retroId, int score) =>
        client.PutAsJsonAsync($"{Org}/retros/{retroId}/mood", new SetRetroMoodRequest(score), ApiTestContext.Json, CancellationToken);

    private async Task<JsonElement> GetMoodAsync(HttpClient client, Guid retroId) =>
        await MoodJsonAsync(await client.GetAsync($"{Org}/retros/{retroId}/mood", CancellationToken));

    private async Task<JsonElement> MoodJsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.DoesNotContain("score", body, StringComparison.OrdinalIgnoreCase);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<RetroBoardView> MoveAsync(Guid retroId, RetroPhase phase)
    {
        var current = await BoardAsync(Client, retroId);
        var response = await Client.PostAsJsonAsync($"{Org}/retros/{retroId}/phase", new MoveRetroPhaseRequest(phase, current.Version), ApiTestContext.Json, CancellationToken);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, body);
        return Parse<RetroBoardView>(body);
    }

    private async Task<RetroBoardView> BoardAsync(HttpClient client, Guid retroId) =>
        (await client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retroId}", ApiTestContext.Json, CancellationToken))!;

    private async Task<RetroBoardView> StartRetroAsync(Guid sprintId)
    {
        var response = await Client.PostAsJsonAsync($"{Org}/sprints/{sprintId}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, body);
        return Parse<RetroBoardView>(body);
    }

    private async Task<TeamView> DefaultTeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);

    private async Task<SprintView> StartedSprintAsync(Guid teamId)
    {
        var startsOn = new DateOnly(2040, 1, 1);
        var response = await Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest("Sprint", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, body);
        var sprint = Parse<SprintView>(body);
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        return sprint;
    }

    private async Task<HttpClient> AgentClientAsync()
    {
        var created = await Client.PostAsJsonAsync($"{Org}/agents", new CreateAgentRequest("mood-bot", [Project.Id]), ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();
        var agentId = (await created.Content.ReadFromJsonAsync<AgentView>(ApiTestContext.Json, CancellationToken))!.UserId;
        var issued = await Client.PostAsJsonAsync($"{Org}/agents/{agentId}/tokens", new CreateAgentTokenRequest("ci", [Scopes.Read, Scopes.Write], null),
            ApiTestContext.Json, CancellationToken);
        issued.EnsureSuccessStatusCode();
        var agent = Context.Factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            (await issued.Content.ReadFromJsonAsync<AgentTokenIssued>(ApiTestContext.Json, CancellationToken))!.Secret);
        return agent;
    }

    private sealed record Person(string Id, string LastName, HttpClient Client);

    private async Task<Person> JoinAsync(OrgRole role, string firstName)
    {
        var lastName = $"Q{Guid.NewGuid():N}"[..17];
        var auth = await Context.RegisterAsync($"retro-mood-{firstName}-{Guid.NewGuid():N}@test.local".ToLowerInvariant(), firstName, lastName);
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
        return new Person(auth.User.Id, lastName, Context.ClientFor(auth));
    }

    private static T Parse<T>(string body) => JsonSerializer.Deserialize<T>(body, ApiTestContext.Json)!;

    private async Task<object?> ScalarAsync(string sql, Guid id, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync(CancellationToken);
    }

    private sealed record Push(string EventName);

    private sealed class RecordingPublisher : IRealtimePublisher
    {
        private readonly ConcurrentQueue<Push> _pushes = new();

        public Task PublishAsync(Guid projectId, string eventName, object payload, CancellationToken cancellationToken = default)
        {
            _pushes.Enqueue(new Push(eventName));
            return Task.CompletedTask;
        }

        /// <summary>Every push since the last clear, whatever its name.</summary>
        public List<Push> All() => [.. _pushes];

        /// <summary>The <c>retro.changed</c> pushes since the last drain.</summary>
        public List<Push> Drain()
        {
            var drained = new List<Push>();
            while (_pushes.TryDequeue(out var push)) drained.Add(push);
            return drained.Where(x => x.EventName == "retro.changed").ToList();
        }

        public void Clear() => _pushes.Clear();
    }

    private sealed class SwitchableBillingState : IOrganizationBillingState
    {
        public ConcurrentBag<Guid> ReadOnly { get; } = [];

        public Task<bool> IsReadOnlyAsync(Guid organizationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ReadOnly.Contains(organizationId));

        public Task<string?> GetEntitledPlanAsync(Guid organizationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }
}
