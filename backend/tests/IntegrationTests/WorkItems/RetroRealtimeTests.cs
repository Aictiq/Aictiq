using System.Collections.Concurrent;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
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
/// The retro page and the team's retro list refetch on <c>retro.changed</c>. The push names
/// the retro, its team and its sprint and nothing else: no actor, because on a card write the
/// actor is the card's author.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroRealtimeTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";
    private readonly RecordingPublisher _realtime = new();

    protected override Action<IServiceCollection>? ConfigureServices =>
        services => services.Replace(ServiceDescriptor.Singleton<IRealtimePublisher>(_realtime));

    [Fact]
    public async Task starting_and_handing_off_push_retro_changed_with_only_its_ids()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var created = await Client.PostAsJsonAsync($"{Org}/teams/{team.Id}/sprints",
            new CreateSprintRequest("Live", null, new DateOnly(2030, 3, 4), new DateOnly(2030, 3, 11)), ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();
        var sprint = (await created.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        _realtime.Clear();

        var started = await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken);
        started.EnsureSuccessStatusCode();
        var retro = (await started.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        AssertPushed(retro.Id, team.Id, sprint.Id, "start");

        // Opening the existing retro changes nothing and pushes nothing.
        (await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        Assert.DoesNotContain(_realtime.Drain(), x => x.EventName == "retro.changed");

        var member = await JoinAsync();
        (await Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/facilitator", new HandOffRetroRequest(member, retro.Version),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        AssertPushed(retro.Id, team.Id, sprint.Id, "hand-off");
    }

    [Fact]
    public async Task moving_the_phase_and_setting_the_timer_push_retro_changed()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var created = await Client.PostAsJsonAsync($"{Org}/teams/{team.Id}/sprints",
            new CreateSprintRequest("Phases", null, new DateOnly(2030, 3, 4), new DateOnly(2030, 3, 11)), ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();
        var sprint = (await created.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var started = await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken);
        started.EnsureSuccessStatusCode();
        var retro = (await started.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        _realtime.Clear();

        retro = await ReadAsync(await Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/phase",
            new MoveRetroPhaseRequest(RetroPhase.Write, retro.Version), ApiTestContext.Json, CancellationToken));
        AssertPushed(retro.Id, team.Id, sprint.Id, "phase");

        retro = await ReadAsync(await Client.PutAsJsonAsync($"{Org}/retros/{retro.Id}/timer",
            new SetRetroTimerRequest(300, retro.Version), ApiTestContext.Json, CancellationToken));
        AssertPushed(retro.Id, team.Id, sprint.Id, "timer");

        await ReadAsync(await Client.PutAsJsonAsync($"{Org}/retros/{retro.Id}/timer",
            new SetRetroTimerRequest(null, retro.Version), ApiTestContext.Json, CancellationToken));
        AssertPushed(retro.Id, team.Id, sprint.Id, "stop timer");
    }

    private async Task<RetroBoardView> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
    }

    private void AssertPushed(Guid retroId, Guid teamId, Guid sprintId, string step)
    {
        var pushes = _realtime.Drain().Where(x => x.EventName == "retro.changed").ToList();
        var push = Assert.Single(pushes);
        Assert.Equal(Project.Id, push.ProjectId);
        Assert.Equal(["id", "sprintId", "teamId"], push.Properties.Keys.Order(StringComparer.Ordinal));
        Assert.True(Equals(push.Properties["id"], retroId) && Equals(push.Properties["teamId"], teamId) && Equals(push.Properties["sprintId"], sprintId),
            $"{step} pushed the wrong ids");
    }

    private async Task<string> JoinAsync()
    {
        var auth = await Context.RegisterAsync($"retro-rt-{Guid.NewGuid():N}@test.local");
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory) VALUES (@org, @user, @role, now(), false)", connection);
        command.Parameters.AddWithValue("org", Organization.Id);
        command.Parameters.AddWithValue("user", auth.User.Id);
        command.Parameters.AddWithValue("role", (short)OrgRole.Member);
        await command.ExecuteNonQueryAsync(CancellationToken);
        return auth.User.Id;
    }

    private sealed record Push(Guid ProjectId, string EventName, IReadOnlyDictionary<string, object?> Properties);

    private sealed class RecordingPublisher : IRealtimePublisher
    {
        private readonly ConcurrentQueue<Push> _pushes = new();

        public Task PublishAsync(Guid projectId, string eventName, object payload, CancellationToken cancellationToken = default)
        {
            _pushes.Enqueue(new Push(projectId, eventName, payload.GetType().GetProperties().ToDictionary(x => x.Name, x => x.GetValue(payload))));
            return Task.CompletedTask;
        }

        public List<Push> Drain()
        {
            var drained = new List<Push>();
            while (_pushes.TryDequeue(out var push)) drained.Add(push);
            return drained;
        }

        public void Clear() => _pushes.Clear();
    }
}
