using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// Comments and reactions on what a retro discusses. They follow the retro's anonymity: in an
/// anonymous retro nobody's comment or reaction names them, in a named one comments name their
/// author and reactions who reacted. Alice comments, Bob reads, and Fay (the organization's
/// owner, who started the retro) facilitates, so Alice's id cannot turn up in Bob's responses for
/// being the creator's or the facilitator's. Assertions about what must not be there are made on
/// the raw response body.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroDiscussionTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";
    private readonly RecordingPublisher _realtime = new();

    /// <summary>Requests run as the RLS-bound app role; the raw SQL here uses the admin connection.</summary>
    protected override bool AppRole => true;

    protected override Action<IServiceCollection>? ConfigureServices =>
        services => services.Replace(ServiceDescriptor.Singleton<IRealtimePublisher>(_realtime));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_discussion_follows_the_retros_anonymity(bool anonymous)
    {
        var s = await ScenarioAsync(anonymous);
        await MoveAsync(s.RetroId, RetroPhase.Discuss);

        await BodyAsync(CommentAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, s.Marker));
        await BodyAsync(ReactAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, "👍"));
        var bodies = new List<string>
        {
            await BodyAsync(ReactAsync(s.Bob.Client, s.RetroId, s.LoneCardId, null, "👍")),
            await BodyAsync(CommentAsync(s.Bob.Client, s.RetroId, null, s.GroupId, "Bob on the group")),
            await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}/discussion", CancellationToken)),
            // The facilitator, here also the organization's owner, sees no more than Bob.
            await BodyAsync(Client.GetAsync($"{Org}/retros/{s.RetroId}/discussion", CancellationToken)),
        };
        foreach (var body in bodies)
        {
            Assert.Contains(s.Marker, body, StringComparison.Ordinal);
            if (anonymous) AssertNoAlice(s, body);
            // The check above would find her if she were there.
            else Assert.Contains(s.Alice.Id, body, StringComparison.Ordinal);
        }

        var bobs = Parse<RetroDiscussionView>(bodies[2]);
        Assert.Equal((anonymous, true, RetroPhase.Discuss), (bobs.IsAnonymous, bobs.CanWrite, bobs.Phase));
        var onCard = bobs.Threads.Single(x => x.CardId == s.LoneCardId);
        Assert.Null(onCard.GroupId);
        var alicesComment = Assert.Single(onCard.Comments);
        Assert.Equal((s.Marker, false, false), (alicesComment.Text, alicesComment.Mine, alicesComment.CanDelete));
        // A random (v4) id: a v7 one would say when it was written.
        Assert.Equal(4, alicesComment.Id.Version);
        Assert.Equal(anonymous ? null : s.Alice.Id, alicesComment.Author?.Id);
        Assert.Equal(anonymous, alicesComment.CreatedAt is null);
        var thumbs = Assert.Single(onCard.Reactions);
        Assert.Equal(("👍", 2, true), (thumbs.Emoji, thumbs.Count, thumbs.ReactedByMe));
        if (anonymous) Assert.Null(thumbs.Users);
        else Assert.Equal(new[] { s.Alice.Id, s.Bob.Id }.Order(StringComparer.Ordinal), thumbs.Users!.Select(x => x.Id).Order(StringComparer.Ordinal));

        // Bob's own comment is his to delete; in an anonymous retro it has no name or time even for him.
        var own = Assert.Single(bobs.Threads.Single(x => x.GroupId == s.GroupId).Comments);
        Assert.Equal(("Bob on the group", true, true), (own.Text, own.Mine, own.CanDelete));
        Assert.Equal(anonymous ? null : s.Bob.Id, own.Author?.Id);
        Assert.Equal(anonymous, own.CreatedAt is null);

        // Alice's is marked hers, to her alone.
        var hers = Assert.Single((await DiscussionAsync(s.Alice.Client, s.RetroId)).Threads.Single(x => x.CardId == s.LoneCardId).Comments);
        Assert.Equal((true, true), (hers.Mine, hers.CanDelete));
        Assert.Equal(anonymous ? null : s.Alice.Id, hers.Author?.Id);
        var fays = Parse<RetroDiscussionView>(bodies[3]);
        Assert.All(fays.Threads.SelectMany(x => x.Comments), x => Assert.Equal((false, false), (x.Mine, x.CanDelete)));
        Assert.False(Assert.Single(fays.Threads.Single(x => x.CardId == s.LoneCardId).Reactions).ReactedByMe);

        // A thread reads oldest first, in every retro: a conversation out of order makes no sense.
        await BodyAsync(CommentAsync(Client, s.RetroId, s.LoneCardId, null, "Fay replies"));
        await BodyAsync(CommentAsync(s.Bob.Client, s.RetroId, s.LoneCardId, null, "Bob replies"));
        Assert.Equal([s.Marker, "Fay replies", "Bob replies"],
            (await DiscussionAsync(s.Bob.Client, s.RetroId)).Threads.Single(x => x.CardId == s.LoneCardId).Comments.Select(x => x.Text));
    }

    [Fact]
    public async Task members_and_agents_write_while_discussing_and_guests_read()
    {
        var s = await ScenarioAsync(anonymous: true);

        // Before Discuss there is nothing to discuss, and the database would refuse it anyway.
        var empty = await DiscussionAsync(s.Alice.Client, s.RetroId);
        Assert.Equal((false, 0), (empty.CanWrite, empty.Threads.Count));
        await AssertRefusedAsync(CommentAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, "Too early"), HttpStatusCode.Conflict, "retro-phase");
        await AssertRefusedAsync(ReactAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, "👍"), HttpStatusCode.Conflict, "retro-phase");
        await MoveAsync(s.RetroId, RetroPhase.Discuss);

        // A Guest reads and writes nothing.
        var guest = await JoinAsync(OrgRole.Guest, "Gina");
        Assert.False((await DiscussionAsync(guest.Client, s.RetroId)).CanWrite);
        Assert.Equal(HttpStatusCode.Forbidden, (await CommentAsync(guest.Client, s.RetroId, s.LoneCardId, null, "Guest")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReactAsync(guest.Client, s.RetroId, s.LoneCardId, null, "👍")).StatusCode);

        // Someone outside the organization finds nothing.
        var strangerAuth = await Context.RegisterAsync($"retro-talk-stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Org}/retros/{s.RetroId}/discussion", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CommentAsync(stranger, s.RetroId, s.LoneCardId, null, "Stranger")).StatusCode);

        // What is discussed: a group or an ungrouped card of this retro, exactly one; plain text of 1 to 1000 characters.
        // Another retro's card and group are real ones, open for discussion there, and still not this retro's.
        var other = await ScenarioAsync(anonymous: true, (await CreateTeamAsync()).Id);
        await MoveAsync(other.RetroId, RetroPhase.Discuss);
        foreach (var (cardId, groupId) in new (Guid?, Guid?)[]
        {
            (null, null), (s.LoneCardId, s.GroupId), (s.GroupedCardId, null), (Guid.NewGuid(), null), (null, Guid.NewGuid()),
            (other.LoneCardId, null), (null, other.GroupId),
        })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await CommentAsync(s.Alice.Client, s.RetroId, cardId, groupId, "Where?")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReactAsync(s.Alice.Client, s.RetroId, s.GroupedCardId, null, "👍")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReactAsync(s.Alice.Client, s.RetroId, other.LoneCardId, null, "👍")).StatusCode);
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_comments WHERE retro_id = @id", other.RetroId))!
            + (long)(await ScalarAsync("SELECT count(*) FROM work.retro_reactions WHERE retro_id = @id", other.RetroId))!);
        foreach (var text in new[] { "", "   ", new string('x', RetroComment.MaxTextLength + 1) })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await CommentAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, text)).StatusCode);
        foreach (var emoji in new[] { "", "🙂", "+1" })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReactAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, emoji)).StatusCode);
        var longest = Parse<RetroDiscussionView>(await BodyAsync(CommentAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null,
            $"  <b>{new string('y', RetroComment.MaxTextLength - 7)}</b>  ")));
        // Stored and returned as the plain text it is.
        Assert.Equal($"<b>{new string('y', RetroComment.MaxTextLength - 7)}</b>", Assert.Single(longest.Threads.Single(x => x.CardId == s.LoneCardId).Comments).Text);

        // An agent takes part as it does with cards.
        using var agent = await AgentAsync();
        using var agentComment = await CommentAsync(agent, s.RetroId, null, s.GroupId, "From the agent");
        Assert.Equal(HttpStatusCode.Created, agentComment.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReactAsync(agent, s.RetroId, null, s.GroupId, "👀")).StatusCode);

        // Done keeps what was said, read-only.
        await MoveAsync(s.RetroId, RetroPhase.Done);
        var done = await DiscussionAsync(s.Alice.Client, s.RetroId);
        Assert.False(done.CanWrite);
        var kept = Assert.Single(done.Threads.Single(x => x.CardId == s.LoneCardId).Comments);
        Assert.Equal((true, false), (kept.Mine, kept.CanDelete));
        Assert.Equal(2, done.Threads.Single(x => x.GroupId == s.GroupId).Comments.Count + done.Threads.Single(x => x.GroupId == s.GroupId).Reactions.Count);
        await AssertRefusedAsync(CommentAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, "Too late"), HttpStatusCode.Conflict, "retro-done");
        await AssertRefusedAsync(ReactAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, "👍"), HttpStatusCode.Conflict, "retro-done");
        await AssertRefusedAsync(s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/comments/{kept.Id}", CancellationToken), HttpStatusCode.Conflict, "retro-done");
    }

    [Fact]
    public async Task the_database_takes_no_comment_or_reaction_outside_discuss()
    {
        var s = await ScenarioAsync(anonymous: false);
        const string Insert = """
            INSERT INTO work.retro_comments (id, organization_id, retro_id, card_id, author_id, text, created_at)
            SELECT gen_random_uuid(), organization_id, id, @card, 'someone', 'Straight in', now() FROM work.retros WHERE id = @id
            """;
        var early = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync(Insert, s.RetroId, ("card", s.LoneCardId)));
        Assert.Equal(PostgresErrorCodes.RaiseException, early.SqlState);

        await MoveAsync(s.RetroId, RetroPhase.Discuss);
        await ScalarAsync(Insert, s.RetroId, ("card", s.LoneCardId));
        await MoveAsync(s.RetroId, RetroPhase.Done);
        Assert.Equal(PostgresErrorCodes.RaiseException,
            (await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync("DELETE FROM work.retro_comments WHERE retro_id = @id", s.RetroId))).SqlState);
        Assert.Equal(1L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_comments WHERE retro_id = @id", s.RetroId))!);
    }

    [Fact]
    public async Task only_the_author_deletes_a_comment()
    {
        var s = await ScenarioAsync(anonymous: true);
        await MoveAsync(s.RetroId, RetroPhase.Discuss);
        var view = Parse<RetroDiscussionView>(await BodyAsync(CommentAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, s.Marker)));
        var comment = Assert.Single(view.Threads.Single(x => x.CardId == s.LoneCardId).Comments);

        // Someone else, the facilitator included, cannot tell a comment from no comment.
        foreach (var other in new[] { s.Bob.Client, Client })
            Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"{Org}/retros/{s.RetroId}/comments/{comment.Id}", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/comments/{Guid.NewGuid()}", CancellationToken)).StatusCode);

        var deleted = Parse<RetroDiscussionView>(await BodyAsync(s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/comments/{comment.Id}", CancellationToken)));
        Assert.DoesNotContain(deleted.Threads, x => x.CardId == s.LoneCardId);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/comments/{comment.Id}", CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task a_reaction_is_one_per_person_and_emoji_and_pushes_only_a_change()
    {
        var s = await ScenarioAsync(anonymous: true);
        await MoveAsync(s.RetroId, RetroPhase.Discuss);
        var reactionsAtPush = new ConcurrentQueue<long>();
        _realtime.OnPush = async retroId =>
            reactionsAtPush.Enqueue((long)(await ScalarAsync("SELECT count(*) FROM work.retro_reactions WHERE retro_id = @id", retroId))!);
        _realtime.Clear();

        await BodyAsync(ReactAsync(s.Alice.Client, s.RetroId, null, s.GroupId, "🎉"));
        AssertPushed(s);
        // The same reaction again is no change and no push.
        var again = Parse<RetroDiscussionView>(await BodyAsync(ReactAsync(s.Alice.Client, s.RetroId, null, s.GroupId, "🎉")));
        Assert.Empty(_realtime.Drain());
        var once = Assert.Single(again.Threads.Single(x => x.GroupId == s.GroupId).Reactions);
        Assert.Equal(("🎉", 1, true), (once.Emoji, once.Count, once.ReactedByMe));

        await BodyAsync(ReactAsync(s.Bob.Client, s.RetroId, null, s.GroupId, "🎉"));
        AssertPushed(s);
        var taken = Parse<RetroDiscussionView>(await BodyAsync(ReactAsync(s.Alice.Client, s.RetroId, null, s.GroupId, "🎉", reacted: false)));
        AssertPushed(s);
        var left = Assert.Single(taken.Threads.Single(x => x.GroupId == s.GroupId).Reactions);
        Assert.Equal((1, false), (left.Count, left.ReactedByMe));
        await BodyAsync(ReactAsync(s.Alice.Client, s.RetroId, null, s.GroupId, "🎉", reacted: false));
        Assert.Empty(_realtime.Drain());
        // Each push went out once its change was committed.
        Assert.Equal([1L, 2L, 1L], reactionsAtPush);
        // A random (v4) id, never the time-ordered default: it would say when someone reacted.
        Assert.Equal(true, await ScalarAsync("SELECT bool_and(uuid_extract_version(id) = 4) FROM work.retro_reactions WHERE retro_id = @id", s.RetroId));

        // A comment pushes too, once committed; a refused write pushes nothing.
        var commentsAtPush = new ConcurrentQueue<long>();
        _realtime.OnPush = async retroId =>
            commentsAtPush.Enqueue((long)(await ScalarAsync("SELECT count(*) FROM work.retro_comments WHERE retro_id = @id", retroId))!);
        var added = Parse<RetroDiscussionView>(await BodyAsync(CommentAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, s.Marker)));
        AssertPushed(s);
        (await s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/comments/{added.Threads.Single(x => x.CardId == s.LoneCardId).Comments[0].Id}",
            CancellationToken)).EnsureSuccessStatusCode();
        AssertPushed(s);
        Assert.Equal([1L, 0L], commentsAtPush);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await CommentAsync(s.Alice.Client, s.RetroId, s.GroupedCardId, null, "No")).StatusCode);
        Assert.Empty(_realtime.Drain());
    }

    [Fact]
    public async Task no_comment_or_reaction_reaches_the_audit_log_or_the_outbox()
    {
        var s = await ScenarioAsync(anonymous: true);
        await MoveAsync(s.RetroId, RetroPhase.Discuss);
        await BodyAsync(CommentAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, s.Marker));
        await BodyAsync(ReactAsync(s.Alice.Client, s.RetroId, s.LoneCardId, null, "❤️"));
        await MoveAsync(s.RetroId, RetroPhase.Done);

        Assert.Equal(0L, (long)(await ScalarAsync("""
            SELECT count(*) FROM audit.audit_log
            WHERE entity_type LIKE 'Retro%' OR entity_id = @id::text OR old_value LIKE '%' || @marker || '%' OR new_value LIKE '%' || @marker || '%'
            """, s.RetroId, ("marker", s.Marker)))!);
        Assert.Equal(0L, (long)(await ScalarAsync("""
            SELECT count(*) FROM shared.outbox_messages
            WHERE payload::text LIKE '%' || @marker || '%'
               OR ((type LIKE '%Retro%' OR payload::text LIKE '%' || @id::text || '%') AND type NOT LIKE '%RetroSummaryRequested%')
            """, s.RetroId, ("marker", s.Marker)))!);
        // Closing the retro asks for its summary (ids only, see RetroSummaryTests); that is the one retro row allowed.
        // Nor is it an item comment: those reach webhooks and notifications with their author.
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.comments WHERE body_markdown LIKE '%' || @marker || '%'",
            s.RetroId, ("marker", s.Marker)))!);
    }

    // ---- the scenario ----

    private sealed record Person(string Id, string Email, string LastName, HttpClient Client);

    /// <param name="LoneCardId">Bob's card, in no group.</param>
    /// <param name="GroupedCardId">One of the two cards of the group.</param>
    private sealed record Scenario(Guid RetroId, Guid LoneCardId, Guid GroupId, Guid GroupedCardId, Person Alice, Person Bob, string Marker);

    /// <summary>
    /// Fay (the test's owner) starts a retro with cards shown while writing; Bob writes a card
    /// that stays alone and Fay two that she groups. The retro is left in Vote, with no votes.
    /// </summary>
    /// <param name="teamId">The team whose sprint it is; absent for the project's default team.</param>
    private async Task<Scenario> ScenarioAsync(bool anonymous, Guid? teamId = null)
    {
        var team = teamId ?? (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!
            .Single(x => x.IsDefault).Id;
        var startsOn = new DateOnly(2040, 1, 1);
        var sprint = Parse<SprintView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/teams/{team}/sprints",
            new CreateSprintRequest("Sprint", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken)));
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var retro = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(),
            ApiTestContext.Json, CancellationToken)));
        retro = Parse<RetroBoardView>(await BodyAsync(Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
            new UpdateRetroSettingsRequest(anonymous, false, null, null, retro.Version), ApiTestContext.Json, CancellationToken)));
        await MoveAsync(retro.Id, RetroPhase.Write);

        var alice = await JoinAsync(OrgRole.Member, "Alice");
        var bob = await JoinAsync(OrgRole.Member, "Bob");
        var lone = await AddCardAsync(bob.Client, retro.Id, retro.Columns[0].Id, "Bob's lone card");
        var first = await AddCardAsync(Client, retro.Id, retro.Columns[1].Id, "Fay's first");
        var second = await AddCardAsync(Client, retro.Id, retro.Columns[1].Id, "Fay's second");
        await MoveAsync(retro.Id, RetroPhase.Group);
        var grouped = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards/{first}/group",
            new GroupRetroCardRequest(second, null, null), ApiTestContext.Json, CancellationToken)));
        await MoveAsync(retro.Id, RetroPhase.Vote);
        return new Scenario(retro.Id, lone, Assert.Single(grouped.Groups).Id, first, alice, bob, $"alice-said-{Guid.NewGuid():N}");
    }

    private async Task<TeamView> CreateTeamAsync() =>
        Parse<TeamView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/projects/{Project.Key}/teams/", new CreateTeamRequest($"Team {Guid.NewGuid():N}"[..13], null),
            ApiTestContext.Json, CancellationToken)));

    private static void AssertNoAlice(Scenario s, string body)
    {
        Assert.DoesNotContain(s.Alice.Id, body, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Alice.LastName, body, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Alice.Email, body, StringComparison.OrdinalIgnoreCase);
    }

    private void AssertPushed(Scenario s)
    {
        var push = Assert.Single(_realtime.Drain());
        Assert.Equal(("retro.changed", Project.Id), (push.EventName, push.ProjectId));
        Assert.Equal(["id", "sprintId", "teamId"], push.Properties.Keys.Order(StringComparer.Ordinal));
        var json = JsonSerializer.Serialize(push.Properties);
        Assert.DoesNotContain(s.Marker, json, StringComparison.Ordinal);
        AssertNoAlice(s, json);
    }

    private async Task AssertRefusedAsync(Task<HttpResponseMessage> request, HttpStatusCode status, string type)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} {body}");
        Assert.Contains(type, body, StringComparison.Ordinal);
    }

    private Task<HttpResponseMessage> CommentAsync(HttpClient client, Guid retroId, Guid? cardId, Guid? groupId, string text) =>
        client.PostAsJsonAsync($"{Org}/retros/{retroId}/comments", new AddRetroCommentRequest(cardId, groupId, text), ApiTestContext.Json, CancellationToken);

    private Task<HttpResponseMessage> ReactAsync(HttpClient client, Guid retroId, Guid? cardId, Guid? groupId, string emoji, bool reacted = true) =>
        client.PutAsJsonAsync($"{Org}/retros/{retroId}/reactions", new SetRetroReactionRequest(cardId, groupId, emoji, reacted), ApiTestContext.Json, CancellationToken);

    private async Task<RetroDiscussionView> DiscussionAsync(HttpClient client, Guid retroId) =>
        Parse<RetroDiscussionView>(await BodyAsync(client.GetAsync($"{Org}/retros/{retroId}/discussion", CancellationToken)));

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

    /// <summary>An agent of the project with a read and write token: a project Member.</summary>
    private async Task<HttpClient> AgentAsync()
    {
        var created = await Client.PostAsJsonAsync($"{Org}/agents", new CreateAgentRequest("retro-talker", [Project.Id]), ApiTestContext.Json, CancellationToken);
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

    private async Task<Person> JoinAsync(OrgRole role, string firstName)
    {
        var lastName = $"Q{Guid.NewGuid():N}"[..17];
        var email = $"retro-talk-{firstName}-{Guid.NewGuid():N}@test.local".ToLowerInvariant();
        var auth = await Context.RegisterAsync(email, firstName, lastName);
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
        return new Person(auth.User.Id, email, lastName, Context.ClientFor(auth));
    }

    private async Task<string> BodyAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {body}");
        return body;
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
            return drained.Where(x => x.EventName == "retro.changed").ToList();
        }

        public void Clear() => _pushes.Clear();
    }
}
