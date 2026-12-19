using System.Collections.Concurrent;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// The sprints list, the backlog's sprint headers and the sprint page refetch on
/// <c>sprint.changed</c>. Every write that changes what they show has to push it to the
/// project, or a team in stand-up watches one browser move and the others stand still.
/// </summary>
[Trait("Category", "Planning")]
public sealed class SprintRealtimeTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private readonly RecordingPublisher _realtime = new();

    protected override Action<IServiceCollection>? ConfigureServices =>
        services => services.Replace(ServiceDescriptor.Singleton<IRealtimePublisher>(_realtime));

    [Fact]
    public async Task every_sprint_lifecycle_step_and_a_capacity_change_push_sprint_changed_to_the_project()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))![0];
        (await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/teams/{team.Id}/members/{UserId}",
            new UpdateTeamMemberRequest(false, null), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        var created = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{team.Id}/sprints",
            new CreateSprintRequest("Live", null, new DateOnly(2030, 3, 4), new DateOnly(2030, 3, 11)), ApiTestContext.Json, CancellationToken);
        created.EnsureSuccessStatusCode();
        var sprint = (await created.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        AssertPushed(sprint.Id, "create");

        (await Client.PatchAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}",
            new UpdateSprintRequest("Live, renamed", null, null, null, null, sprint.Version), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        AssertPushed(sprint.Id, "edit");

        (await Client.PutAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/capacity",
            new UpdateSprintCapacityRequest([new SprintCapacityMemberRequest(UserId, 6, 1)]), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        AssertPushed(sprint.Id, "capacity");

        (await Client.PostAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        AssertPushed(sprint.Id, "start");

        (await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/sprints/{sprint.Id}/complete",
            new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        AssertPushed(sprint.Id, "complete");

        var planned = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/teams/{team.Id}/sprints",
            new CreateSprintRequest("Dropped", null, new DateOnly(2030, 3, 11), new DateOnly(2030, 3, 18)), ApiTestContext.Json, CancellationToken);
        planned.EnsureSuccessStatusCode();
        var dropped = (await planned.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        _realtime.Clear();
        (await Client.DeleteAsync($"/api/v1/orgs/work-items/sprints/{dropped.Id}", CancellationToken)).EnsureSuccessStatusCode();
        AssertPushed(dropped.Id, "delete");
    }

    private void AssertPushed(Guid sprintId, string step)
    {
        var pushes = _realtime.Drain();
        Assert.True(pushes.Any(x => x.ProjectId == Project.Id && x.EventName == "sprint.changed" && x.SprintId == sprintId),
            $"{step} did not push sprint.changed for the sprint; pushed: {string.Join(", ", pushes.Select(x => x.EventName))}");
    }

    private sealed class RecordingPublisher : IRealtimePublisher
    {
        private readonly ConcurrentQueue<(Guid ProjectId, string EventName, Guid? SprintId)> _pushes = new();

        public Task PublishAsync(Guid projectId, string eventName, object payload, CancellationToken cancellationToken = default)
        {
            var id = payload.GetType().GetProperty("id")?.GetValue(payload) as Guid?;
            _pushes.Enqueue((projectId, eventName, id));
            return Task.CompletedTask;
        }

        public List<(Guid ProjectId, string EventName, Guid? SprintId)> Drain()
        {
            var drained = new List<(Guid, string, Guid?)>();
            while (_pushes.TryDequeue(out var push)) drained.Add(push);
            return drained;
        }

        public void Clear() => _pushes.Clear();
    }
}
