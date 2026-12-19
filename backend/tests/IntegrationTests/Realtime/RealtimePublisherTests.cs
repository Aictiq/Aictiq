using Aictiq.Api.Realtime;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.Modules.WorkItems.Events;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Realtime;
using Aictiq.SharedKernel.Authorization;
using Aictiq.Modules.Notifications.Delivery;
using Microsoft.Extensions.DependencyInjection;

namespace Aictiq.IntegrationTests.Realtime;

[Trait("Category", "Realtime")]
public sealed class RealtimePublisherTests
{
    /// <summary>
    /// SignalR activates a hub through <c>ActivatorUtilities</c>, which refuses a type
    /// whose constructors are all satisfiable rather than choosing between them. A second
    /// constructor added "for tests" therefore breaks every real connection - the hub
    /// throws inside OnConnectedAsync and the browser sees only a closed socket, which no
    /// test that news up the hub directly can notice. This asserts the activation path.
    /// </summary>
    [Fact]
    public void hub_has_exactly_one_activatable_constructor()
    {
        var services = new ServiceCollection()
            .AddSingleton<IProjectAccess>(new HubAccess(null))
            .AddSingleton<INotificationPresence>(new NoPresence())
            .BuildServiceProvider();

        // CreateFactory, not CreateInstance: the factory is what SignalR's DefaultHubActivator
        // builds, and it is the one that refuses an ambiguous type. CreateInstance quietly
        // picks the greediest match and so cannot see this bug at all.
        var factory = ActivatorUtilities.CreateFactory(typeof(ProjectHub), Type.EmptyTypes);

        Assert.NotNull(factory(services, null));
    }

    [Fact]
    public async Task non_member_cannot_join_a_project_group()
    {
        var groups = new RecordingGroups();
        var hub = new ProjectHub(new HubAccess(null))
        {
            Context = new TestHubContext("ada"),
            Groups = groups,
        };

        var error = await Assert.ThrowsAsync<HubException>(() => hub.JoinProject("WEB"));

        Assert.Equal("Project not found.", error.Message);
        Assert.Empty(groups.Added);
    }

    [Fact]
    public async Task member_joins_only_its_resolved_project_group()
    {
        var projectId = Guid.CreateVersion7();
        var groups = new RecordingGroups();
        var hub = new ProjectHub(new HubAccess(new ProjectRef(projectId, "WEB", "Web", false)))
        {
            Context = new TestHubContext("ada"),
            Groups = groups,
        };

        await hub.JoinProject("WEB");

        Assert.Equal([("connection-1", ProjectHub.Group(projectId))], groups.Added);
    }

    [Fact]
    public async Task item_change_is_published_to_its_project_with_only_refetch_metadata()
    {
        var publisher = new RecordingPublisher();
        var projectId = Guid.CreateVersion7();
        var itemId = Guid.CreateVersion7();

        await new ItemChangedRealtimeHandler(publisher).HandleAsync(
            new ItemChanged(Guid.NewGuid(), projectId, itemId, "WEB-42", "ada", ["stateId"]), CancellationToken.None);

        Assert.Equal(projectId, publisher.ProjectId);
        Assert.Equal("item.changed", publisher.EventName);
        var payload = Assert.IsType<Dictionary<string, object>>(publisher.Payload);
        Assert.Equal(itemId, payload["id"]);
        Assert.Equal("WEB-42", payload["key"]);
        Assert.False(payload.ContainsKey("descriptionMarkdown"));
    }

    [Fact]
    public async Task a_bulk_edit_over_the_key_limit_is_published_without_its_keys()
    {
        var publisher = new RecordingPublisher();
        var projectId = Guid.CreateVersion7();
        var keys = Enumerable.Range(1, ItemsBulkUpdatedRealtimeHandler.MaxKeys + 1).Select(n => $"WEB-{n}").ToList();

        await new ItemsBulkUpdatedRealtimeHandler(publisher).HandleAsync(new ItemsBulkUpdated(Guid.NewGuid(), projectId, keys, "ada"), CancellationToken.None);
        var payload = Assert.IsType<Dictionary<string, object>>(publisher.Payload);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(payload["keys"]));

        await new ItemsBulkUpdatedRealtimeHandler(publisher).HandleAsync(new ItemsBulkUpdated(Guid.NewGuid(), projectId, keys[..2], "ada"), CancellationToken.None);
        payload = Assert.IsType<Dictionary<string, object>>(publisher.Payload);
        Assert.Equal(["WEB-1", "WEB-2"], Assert.IsAssignableFrom<IReadOnlyList<string>>(payload["keys"]));
    }

    /// <summary>A comment refreshes only its own item's thread, which the browser finds by key.</summary>
    [Fact]
    public async Task a_new_comment_is_published_with_its_item_key()
    {
        var publisher = new RecordingPublisher();
        var projectId = Guid.CreateVersion7();
        var itemId = Guid.CreateVersion7();
        var commentId = Guid.CreateVersion7();

        await new CommentAddedRealtimeHandler(publisher).HandleAsync(new RealtimeCommentAdded(projectId, itemId, "WEB-7", commentId, "ada"), CancellationToken.None);

        Assert.Equal("comment.added", publisher.EventName);
        Assert.Equal(projectId, publisher.ProjectId);
        var payload = Assert.IsType<Dictionary<string, object>>(publisher.Payload);
        Assert.Equal("WEB-7", payload["itemKey"]);
        Assert.Equal(itemId, payload["itemId"]);
        Assert.Equal(commentId, payload["commentId"]);
    }

    /// <summary>pg_notify refuses a payload over 8000 bytes. An envelope over the limit keeps its
    /// short fields, which is all a refetch needs, instead of failing the push.</summary>
    [Fact]
    public void an_oversized_envelope_keeps_its_ids_and_drops_its_lists()
    {
        var runId = Guid.CreateVersion7();
        var lines = Enumerable.Range(0, 400).Select(n => $"log line {n} with some agent output").ToArray();
        var small = new RealtimeEnvelope(null, null, runId, "run.log",
            System.Text.Json.JsonSerializer.SerializeToElement(new { runId, seq = 7, lines = lines[..2] }, RealtimeBackplane.Json));
        var large = small with { Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { runId, seq = 7, lines }, RealtimeBackplane.Json) };

        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(small, RealtimeBackplane.Json), RealtimeBackplane.Serialize(small));
        var text = RealtimeBackplane.Serialize(large);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) <= RealtimeBackplane.MaxPayloadBytes);
        var slim = System.Text.Json.JsonSerializer.Deserialize<RealtimeEnvelope>(text, RealtimeBackplane.Json)!;
        Assert.Equal("run.log", slim.EventName);
        Assert.Equal(runId, slim.RunId);
        Assert.Equal(runId, slim.Payload.GetProperty("runId").GetGuid());
        Assert.Equal(7, slim.Payload.GetProperty("seq").GetInt32());
        Assert.False(slim.Payload.TryGetProperty("lines", out _));
    }

    [Fact]
    public async Task deleted_items_are_published_to_their_project_without_ids_or_attachments()
    {
        var publisher = new RecordingPublisher();
        var projectId = Guid.CreateVersion7();

        await new WorkItemsDeletedRealtimeHandler(publisher).HandleAsync(
            new WorkItemsDeleted(Guid.NewGuid(), projectId, [Guid.NewGuid()], ["attachments/secret.png"], "ada"), CancellationToken.None);

        Assert.Equal(projectId, publisher.ProjectId);
        Assert.Equal("items.changed", publisher.EventName);
        var payload = Assert.IsType<Dictionary<string, object>>(publisher.Payload);
        Assert.Empty(Assert.IsType<string[]>(payload["keys"]));
        Assert.Equal("ada", payload["actorId"]);
        Assert.Equal(["keys", "actorId"], payload.Keys);
    }

    private sealed class RecordingPublisher : IRealtimePublisher
    {
        public Guid ProjectId { get; private set; }
        public string? EventName { get; private set; }
        public object? Payload { get; private set; }

        public Task PublishAsync(Guid projectId, string eventName, object payload, CancellationToken cancellationToken = default)
        {
            ProjectId = projectId;
            EventName = eventName;
            Payload = payload.GetType().GetProperties().ToDictionary(property => property.Name,
                property => property.GetValue(payload)!);
            return Task.CompletedTask;
        }
    }

    private sealed class HubAccess(ProjectRef? project) : IProjectAccess
    {
        public Task<OrgRole?> GetOrgRoleAsync(string userId, Guid organizationId, CancellationToken cancellationToken = default) => Task.FromResult<OrgRole?>(null);
        public Task<ProjectRef?> FindProjectAsync(Guid organizationId, string projectKey, CancellationToken cancellationToken = default) => Task.FromResult<ProjectRef?>(null);
        public Task<ProjectRef?> FindVisibleProjectAsync(string userId, string projectKey, Guid? organizationId = null, string? organizationSlug = null, CancellationToken cancellationToken = default) => Task.FromResult(project);
        public Task<ProjectRole?> GetProjectRoleAsync(string userId, Guid projectId, CancellationToken cancellationToken = default) => Task.FromResult<ProjectRole?>(null);
        public Task<IReadOnlyList<string>> ListProjectMemberIdsAsync(Guid projectId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<Guid>> ListVisibleProjectIdsAsync(string userId, Guid organizationId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    private sealed class NoPresence : INotificationPresence
    {
        public Task SeenAsync(string userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> IsActiveAsync(string userId, TimeSpan window, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class RecordingGroups : IGroupManager
    {
        public List<(string ConnectionId, string Group)> Added { get; } = [];
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        { Added.Add((connectionId, groupName)); return Task.CompletedTask; }
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestHubContext(string userId) : HubCallerContext
    {
        public override string ConnectionId => "connection-1";
        public override string? UserIdentifier => userId;
        public override System.Security.Claims.ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }
}
