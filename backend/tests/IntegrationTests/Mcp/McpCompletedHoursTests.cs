using System.Net.Http.Json;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;

namespace Aictiq.IntegrationTests.Mcp;

public sealed partial class McpTests
{
    /// <summary>
    /// A finished task has no work left, whichever door finished it. Before, only the board
    /// move and the transition endpoint zeroed the hours, and a task closed through a bulk
    /// edit, the item editor or an agent kept them, so its story read as unfinished work.
    /// </summary>
    [Fact]
    public async Task every_transition_to_a_completed_state_sets_remaining_hours_to_zero()
    {
        var ct = TestContext.Current.CancellationToken;
        var project = await CreateProjectAsync("HRS");
        var story = await CreateItemAsync(project, "Story", WorkItemType.Story);
        var bulk = await CreateEstimatedTaskAsync(project, story.Id, "Bulk closed");
        var patched = await CreateEstimatedTaskAsync(project, story.Id, "Patched closed");
        var agent = await CreateEstimatedTaskAsync(project, story.Id, "Agent closed");
        var workflow = await BoardWorkflowAsync(project.Key);
        var closed = workflow.States.Single(x => x.Category == WorkflowStateCategory.Completed);
        Assert.All([bulk, patched, agent], task => Assert.Equal(4, task.RemainingHours));

        var bulkResponse = await _owner.PostAsJsonAsync($"/api/v1/orgs/mcp-org/projects/{project.Key}/items/bulk",
            new BulkUpdateItemsRequest([bulk.Key], new BulkItemSet(closed.Id, null, null, null, null, null, null),
                new Dictionary<string, uint> { [bulk.Key] = bulk.Version }), ApiTestContext.Json, ct);
        bulkResponse.EnsureSuccessStatusCode();
        // The item editor sends the whole record, the old remaining hours included: the
        // completion still wins over the echoed value.
        var patchResponse = await _owner.PatchAsJsonAsync($"/api/v1/orgs/mcp-org/items/{patched.Key}",
            new UpdateWorkItemRequest(null, null, null, closed.Id, null, null, null, story.Id, null, 4, 4, null, null, null, patched.Version),
            ApiTestContext.Json, ct);
        patchResponse.EnsureSuccessStatusCode();
        await using var client = await ConnectAsync();
        var result = await CallAsync(client, "transition_item", new() { ["key"] = agent.Key, ["version"] = agent.Version, ["toState"] = closed.Name });
        Assert.NotEqual(true, result.IsError);

        foreach (var key in new[] { bulk.Key, patched.Key, agent.Key })
        {
            var task = await GetItemAsync(key);
            Assert.Equal(closed.Id, task.StateId);
            Assert.Equal(0, task.RemainingHours);
            Assert.Equal(4, task.EstimateHours);
        }
        Assert.Equal(0, (await GetItemAsync(story.Key)).Rollup.RemainingHours);
    }

    private async Task<WorkItemView> CreateEstimatedTaskAsync(ProjectView project, Guid parentId, string title)
    {
        var response = await _owner.PostAsJsonAsync($"/api/v1/orgs/mcp-org/projects/{project.Key}/items/",
            new CreateWorkItemRequest(WorkItemType.Task, title, null, null, null, null, null, parentId, null, 4, null, null, null, null),
            ApiTestContext.Json, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, TestContext.Current.CancellationToken))!;
    }
}
