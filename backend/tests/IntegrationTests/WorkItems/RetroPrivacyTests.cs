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
/// Retro cards and who sees them. Three people take part: Alice writes, Bob reads, and Fay
/// (the organization's owner, who started the retro) facilitates, so neither Alice's id nor her
/// text can turn up in Bob's responses for being the creator's or the facilitator's. Every
/// assertion about what Bob sees is made on the raw response body, not on a parsed view, so a
/// field nobody thought of cannot carry it either.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroPrivacyTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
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
    public async Task while_cards_are_hidden_nobody_else_sees_a_card_until_grouping_starts(bool anonymous)
    {
        var s = await ScenarioAsync(anonymous, hideWhileWriting: true);

        // Bob: every read and every one of his own writes.
        var bodies = new List<string>
        {
            await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken)),
            await BodyAsync(s.Bob.Client.GetAsync($"{Org}/teams/{s.TeamId}/retros", CancellationToken)),
            await BodyAsync(s.Bob.Client.GetAsync($"{Org}/sprints/{s.SprintId}", CancellationToken)),
            await BodyAsync(s.Bob.Client.GetAsync($"{Org}/sprints/{s.SprintId}/report", CancellationToken)),
            await BodyAsync(s.Bob.Client.GetAsync($"{Org}/search?q={s.Marker}", CancellationToken)),
            await BodyAsync(s.Bob.Client.GetAsync($"{Org}/projects/{Project.Key}/search?q={s.Marker}", CancellationToken)),
        };
        var added = await AddCardAsync(s.Bob.Client, s.RetroId, s.Columns[1], "Bob's second thought");
        bodies.Add(added.Body);
        var edited = await BodyAsync(s.Bob.Client.PatchAsJsonAsync($"{Org}/retros/{s.RetroId}/cards/{added.Card.Id}",
            new EditRetroCardRequest("Bob's thought, edited", added.Card.Version), ApiTestContext.Json, CancellationToken));
        bodies.Add(edited);
        bodies.Add(await BodyAsync(s.Bob.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/cards/{added.Card.Id}", CancellationToken)));
        foreach (var body in bodies) AssertNothingOfAlice(s, body);

        // Bob sees his own card and only a count of Alice's.
        var bobs = Parse<RetroBoardView>(bodies[0]);
        Assert.True(bobs.HideCardsWhileWriting);
        Assert.Equal((1, 0), (bobs.Columns[0].CardCount, bobs.Columns[0].Cards.Count));
        var own = Assert.Single(bobs.Columns[1].Cards);
        Assert.Equal((true, true), (own.Mine, own.CanEdit));
        Assert.Equal(2, Assert.Single(Parse<List<RetroSummaryView>>(bodies[1])).CardCount);

        // The facilitator, here also the organization's owner, sees no more than Bob.
        var fays = await BodyAsync(Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken));
        AssertNothingOfAlice(s, fays);
        Assert.All(Parse<RetroBoardView>(fays).Columns, x => Assert.Empty(x.Cards));

        // Alice sees her own card, and in an anonymous retro without her name even to her.
        var alices = await BoardAsync(s.Alice.Client, s.RetroId);
        var card = Assert.Single(alices.Columns[0].Cards);
        Assert.Equal((s.Marker, true, true), (card.Text, card.Mine, card.CanEdit));
        Assert.Equal(anonymous ? null : s.Alice.Id, card.Author?.Id);
        Assert.Empty(alices.Columns[1].Cards);

        // Grouping reveals every card; an anonymous retro still names no author.
        await MoveAsync(s.RetroId, RetroPhase.Group);
        var revealed = await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken));
        Assert.Contains(s.Marker, revealed, StringComparison.Ordinal);
        var revealedBoard = Parse<RetroBoardView>(revealed);
        var alicesCard = Assert.Single(revealedBoard.Columns[0].Cards);
        Assert.Equal((false, false), (alicesCard.Mine, alicesCard.CanEdit));
        // Bob's own card keeps its version; in an anonymous retro nobody else's has one, since
        // versions grow over time and would give the writing order back.
        Assert.NotEqual(0u, Assert.Single(revealedBoard.Columns[1].Cards).Version);
        Assert.Equal(anonymous, alicesCard.Version == 0);
        if (anonymous)
        {
            AssertNoAuthor(s, revealed);
            AssertNoAuthor(s, await BodyAsync(Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken)));
            AssertNoAuthor(s, await BodyAsync(s.Bob.Client.GetAsync($"{Org}/teams/{s.TeamId}/retros", CancellationToken)));
            var hers = Assert.Single((await BoardAsync(s.Alice.Client, s.RetroId)).Columns[0].Cards);
            Assert.Equal((true, false), (hers.Mine, hers.CanEdit));
            Assert.Null(hers.Author);
            Assert.NotEqual(0u, hers.Version);
        }
        else
        {
            // The check above would find the author if it were there.
            Assert.Contains(s.Alice.Id, revealed, StringComparison.Ordinal);
            Assert.Equal(s.Alice.Id, alicesCard.Author?.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task with_cards_shown_while_writing_everyone_sees_them_as_they_are_written(bool anonymous)
    {
        var s = await ScenarioAsync(anonymous, hideWhileWriting: false);

        var board = await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken));
        var added = await AddCardAsync(s.Bob.Client, s.RetroId, s.Columns[1], "Bob's second thought");
        var fays = await BodyAsync(Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken));
        foreach (var body in new[] { board, added.Body, fays })
        {
            Assert.Contains(s.Marker, body, StringComparison.Ordinal);
            if (anonymous) AssertNoAuthor(s, body);
            else Assert.Contains(s.Alice.Id, body, StringComparison.Ordinal);
        }

        var view = Parse<RetroBoardView>(board);
        Assert.False(view.HideCardsWhileWriting);
        var alicesCard = Assert.Single(view.Columns[0].Cards);
        Assert.Equal((s.Marker, false, false), (alicesCard.Text, alicesCard.Mine, alicesCard.CanEdit));
        Assert.Equal(anonymous ? null : s.Alice.Id, alicesCard.Author?.Id);
        Assert.Equal(anonymous, alicesCard.Version == 0);
        Assert.NotEqual(0u, Assert.Single(view.Columns[1].Cards).Version);
        Assert.Equal(1, view.Columns[0].CardCount);

        // Shown is not editable: Alice's card is still hers alone.
        Assert.Equal(HttpStatusCode.NotFound, (await s.Bob.Client.PatchAsJsonAsync($"{Org}/retros/{s.RetroId}/cards/{alicesCard.Id}",
            new EditRetroCardRequest("Not yours", alicesCard.Version), ApiTestContext.Json, CancellationToken)).StatusCode);
        if (anonymous)
        {
            await MoveAsync(s.RetroId, RetroPhase.Group);
            AssertNoAuthor(s, await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken)));
        }
    }

    [Fact]
    public async Task only_the_author_edits_or_deletes_a_card_and_only_while_writing()
    {
        var s = await ScenarioAsync(anonymous: false, hideWhileWriting: false);
        var card = Assert.Single((await BoardAsync(s.Alice.Client, s.RetroId)).Columns[0].Cards);
        var second = (await AddCardAsync(s.Alice.Client, s.RetroId, s.Columns[1], "Second")).Card;

        // Someone else, the facilitator included, cannot tell a card from no card.
        foreach (var other in new[] { s.Bob.Client, Client })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await EditAsync(other, s.RetroId, card.Id, "Not yours", card.Version)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"{Org}/retros/{s.RetroId}/cards/{card.Id}", CancellationToken)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await EditAsync(s.Alice.Client, s.RetroId, Guid.NewGuid(), "Nothing", card.Version)).StatusCode);

        // The author edits (a compare-and-swap on the card) and deletes.
        Assert.Equal(HttpStatusCode.Conflict, (await EditAsync(s.Alice.Client, s.RetroId, card.Id, "Stale", card.Version - 1)).StatusCode);
        var edited = await EditAsync(s.Alice.Client, s.RetroId, card.Id, "  Edited  ", card.Version);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        card = Assert.Single(Parse<RetroBoardView>(await edited.Content.ReadAsStringAsync(CancellationToken)).Columns[0].Cards);
        Assert.Equal("Edited", card.Text);
        var deleted = await s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/cards/{second.Id}", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.DoesNotContain(Parse<RetroBoardView>(await deleted.Content.ReadAsStringAsync(CancellationToken)).Columns[1].Cards, x => x.Id == second.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/cards/{second.Id}", CancellationToken)).StatusCode);

        // From Group on, the card stands as written; nobody adds one either.
        await MoveAsync(s.RetroId, RetroPhase.Group);
        foreach (var late in new[]
        {
            await EditAsync(s.Alice.Client, s.RetroId, card.Id, "Too late", card.Version),
            await s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/cards/{card.Id}", CancellationToken),
            await s.Alice.Client.PostAsJsonAsync($"{Org}/retros/{s.RetroId}/cards", new AddRetroCardRequest(s.Columns[0], "Late"), ApiTestContext.Json, CancellationToken),
        })
        {
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            Assert.Contains("retro-phase", await late.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await EditAsync(s.Bob.Client, s.RetroId, card.Id, "Not yours", card.Version)).StatusCode);
        Assert.Equal("Edited", Assert.Single((await BoardAsync(s.Bob.Client, s.RetroId)).Columns[0].Cards).Text);

        await MoveAsync(s.RetroId, RetroPhase.Done);
        var done = await EditAsync(s.Alice.Client, s.RetroId, card.Id, "Done", card.Version);
        Assert.Equal(HttpStatusCode.Conflict, done.StatusCode);
        Assert.Contains("retro-done", await done.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task the_facilitator_alone_chooses_anonymity_and_hiding_and_only_before_writing()
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id);
        var retro = await StartRetroAsync(sprint.Id);
        Assert.Equal((false, true), (retro.IsAnonymous, retro.HideCardsWhileWriting));
        var bob = await JoinAsync(OrgRole.Member, "Bob");

        Assert.Equal(HttpStatusCode.Forbidden, (await SettingsAsync(bob.Client, retro.Id, new(true, null, null, null, retro.Version))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SettingsAsync(Client, retro.Id, new(true, null, null, null, retro.Version - 1))).StatusCode);

        var anonymous = await SettingsAsync(Client, retro.Id, new(true, null, null, null, retro.Version));
        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
        retro = Parse<RetroBoardView>(await anonymous.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((true, true), (retro.IsAnonymous, retro.HideCardsWhileWriting));
        var shown = await SettingsAsync(Client, retro.Id, new(null, false, null, null, retro.Version));
        retro = Parse<RetroBoardView>(await shown.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((true, false), (retro.IsAnonymous, retro.HideCardsWhileWriting));
        Assert.Equal((true, false), ((bool)(await ScalarAsync("SELECT is_anonymous FROM work.retros WHERE id = @id", retro.Id))!,
            (bool)(await ScalarAsync("SELECT hide_cards_while_writing FROM work.retros WHERE id = @id", retro.Id))!));

        retro = await MoveAsync(retro.Id, RetroPhase.Write);
        foreach (var change in new UpdateRetroSettingsRequest[] { new(false, null, null, null, retro.Version), new(null, true, null, null, retro.Version) })
        {
            var late = await SettingsAsync(Client, retro.Id, change);
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            Assert.Contains("retro-phase", await late.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        }
        // Sending the settings as they are changes nothing and is no conflict.
        Assert.Equal(HttpStatusCode.OK, (await SettingsAsync(Client, retro.Id, new(true, false, null, null, retro.Version))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SettingsAsync(bob.Client, retro.Id, new(true, false, null, null, retro.Version))).StatusCode);
    }

    [Fact]
    public async Task a_card_has_text_a_column_of_its_own_retro_and_a_random_id()
    {
        var s = await ScenarioAsync(anonymous: false, hideWhileWriting: true);

        foreach (var text in new[] { "", "   ", new string('x', 501) })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await s.Alice.Client.PostAsJsonAsync($"{Org}/retros/{s.RetroId}/cards",
                new AddRetroCardRequest(s.Columns[0], text), ApiTestContext.Json, CancellationToken)).StatusCode);
        var longest = await AddCardAsync(s.Alice.Client, s.RetroId, s.Columns[0], $"  {new string('y', 500)}  ");
        Assert.Equal(500, longest.Card.Text.Length);

        // Every card id is a random (v4) UUID: a v7 id would say when it was written.
        var ids = (await BoardAsync(s.Alice.Client, s.RetroId)).Columns.SelectMany(x => x.Cards).Select(x => x.Id).ToList();
        Assert.Equal(2, ids.Count);
        Assert.All(ids, id => Assert.Equal(4, id.Version));

        // A column of another retro is not this retro's, in the API or in the database.
        var other = await StartRetroAsync((await StartedSprintAsync((await CreateTeamAsync()).Id)).Id);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await s.Alice.Client.PostAsJsonAsync($"{Org}/retros/{s.RetroId}/cards",
            new AddRetroCardRequest(other.Columns[0].Id, "Wrong board"), ApiTestContext.Json, CancellationToken)).StatusCode);
        var crossed = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync($"""
            INSERT INTO work.retro_cards (id, organization_id, retro_id, column_id, author_id, text, created_at, updated_at)
            SELECT gen_random_uuid(), organization_id, id, '{other.Columns[0].Id}', 'someone', 'Wrong board', now(), now() FROM work.retros WHERE id = @id
            """, s.RetroId));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, crossed.SqlState);

        // An organization Guest reads the board and writes nothing.
        var guest = await JoinAsync(OrgRole.Guest, "Gina");
        Assert.Equal(HttpStatusCode.OK, (await guest.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await guest.Client.PostAsJsonAsync($"{Org}/retros/{s.RetroId}/cards",
            new AddRetroCardRequest(s.Columns[0], "Guest"), ApiTestContext.Json, CancellationToken)).StatusCode);

        // Someone outside the organization finds nothing, through their organization or this one.
        var strangerAuth = await Context.RegisterAsync($"retro-stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        (await stranger.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Elsewhere", "elsewhere", null, null), ApiTestContext.Json, CancellationToken))
            .EnsureSuccessStatusCode();
        var card = longest.Card;
        foreach (var org in new[] { Org, "/api/v1/orgs/elsewhere" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"{org}/retros/{s.RetroId}/cards",
                new AddRetroCardRequest(s.Columns[0], "Stranger"), ApiTestContext.Json, CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PatchAsJsonAsync($"{org}/retros/{s.RetroId}/cards/{card.Id}",
                new EditRetroCardRequest("Stranger", card.Version), ApiTestContext.Json, CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"{org}/retros/{s.RetroId}/cards/{card.Id}", CancellationToken)).StatusCode);
        }
    }

    [Fact]
    public async Task card_pushes_name_no_text_or_author_and_go_out_once_the_card_is_committed()
    {
        var s = await ScenarioAsync(anonymous: true, hideWhileWriting: true);
        var cardsAtPush = new ConcurrentQueue<long>();
        _realtime.OnPush = async retroId =>
            cardsAtPush.Enqueue((long)(await ScalarAsync("SELECT count(*) FROM work.retro_cards WHERE retro_id = @id", retroId))!);
        _realtime.Clear();

        var added = await AddCardAsync(s.Alice.Client, s.RetroId, s.Columns[1], s.Marker + " again");
        AssertPushed(s);
        Assert.Equal([3L], cardsAtPush);
        (await EditAsync(s.Alice.Client, s.RetroId, added.Card.Id, s.Marker + " edited", added.Card.Version)).EnsureSuccessStatusCode();
        AssertPushed(s);
        (await s.Alice.Client.DeleteAsync($"{Org}/retros/{s.RetroId}/cards/{added.Card.Id}", CancellationToken)).EnsureSuccessStatusCode();
        AssertPushed(s);
        Assert.Equal([3L, 3L, 2L], cardsAtPush);

        // A refused write changes nothing and pushes nothing.
        Assert.Equal(HttpStatusCode.NotFound, (await EditAsync(s.Bob.Client, s.RetroId, added.Card.Id, "No", added.Card.Version)).StatusCode);
        Assert.Empty(_realtime.Drain());
    }

    [Fact]
    public async Task no_card_reaches_the_audit_log_or_the_outbox()
    {
        var s = await ScenarioAsync(anonymous: true, hideWhileWriting: true);
        var card = Assert.Single((await BoardAsync(s.Alice.Client, s.RetroId)).Columns[0].Cards);
        (await EditAsync(s.Alice.Client, s.RetroId, card.Id, s.Marker + " edited", card.Version)).EnsureSuccessStatusCode();
        await MoveAsync(s.RetroId, RetroPhase.Group);

        Assert.Equal(0L, (long)(await ScalarAsync("""
            SELECT count(*) FROM audit.audit_log
            WHERE entity_type LIKE 'Retro%' OR entity_id = @id::text OR old_value LIKE '%' || @marker || '%' OR new_value LIKE '%' || @marker || '%'
            """, s.RetroId, ("marker", s.Marker)))!);
        Assert.Equal(0L, (long)(await ScalarAsync("""
            SELECT count(*) FROM shared.outbox_messages WHERE type LIKE '%Retro%' OR payload::text LIKE '%' || @marker || '%' OR payload::text LIKE '%' || @id::text || '%'
            """, s.RetroId, ("marker", s.Marker)))!);
    }

    [Fact]
    public async Task a_person_writes_at_most_fifty_cards_and_a_retro_holds_at_most_five_hundred()
    {
        var s = await ScenarioAsync(anonymous: false, hideWhileWriting: true);
        await FillAsync(s, s.Alice.Id, RetroCard.MaxPerAuthor - 2);

        await AddCardAsync(s.Alice.Client, s.RetroId, s.Columns[0], "Fiftieth");
        var mine = await s.Alice.Client.PostAsJsonAsync($"{Org}/retros/{s.RetroId}/cards", new AddRetroCardRequest(s.Columns[0], "Fifty-first"),
            ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mine.StatusCode);
        Assert.Contains("50 cards", await mine.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);

        // Alice's 50 and Bob's 1, then filled to one short of the retro's limit.
        await FillAsync(s, "someone-else", RetroCard.MaxPerRetro - 52);
        await AddCardAsync(s.Bob.Client, s.RetroId, s.Columns[1], "The last one");
        var full = await s.Bob.Client.PostAsJsonAsync($"{Org}/retros/{s.RetroId}/cards", new AddRetroCardRequest(s.Columns[1], "One too many"),
            ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, full.StatusCode);
        Assert.Contains("500 cards", await full.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal((long)RetroCard.MaxPerRetro, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_cards WHERE retro_id = @id", s.RetroId))!);
    }

    [Fact]
    public async Task a_phase_move_waits_for_a_card_write_in_flight_so_the_card_lands_before_it()
    {
        var s = await ScenarioAsync(anonymous: false, hideWhileWriting: true);
        var version = (await BoardAsync(Client, s.RetroId)).Version;

        // A card write holds the share lock its endpoint takes, and has not committed yet.
        await using var writer = new NpgsqlConnection(Context.ConnectionString);
        await writer.OpenAsync(CancellationToken);
        await using var transaction = await writer.BeginTransactionAsync(CancellationToken);
        await ExecuteAsync(writer, "SELECT 1 FROM work.retros WHERE id = @id FOR SHARE", s.RetroId);
        var move = Client.PostAsJsonAsync($"{Org}/retros/{s.RetroId}/phase", new MoveRetroPhaseRequest(RetroPhase.Group, version),
            ApiTestContext.Json, CancellationToken);
        await WaitForALockWaitAsync();
        Assert.False(move.IsCompleted);

        await ExecuteAsync(writer, """
            INSERT INTO work.retro_cards (id, organization_id, retro_id, column_id, author_id, text, created_at, updated_at)
            SELECT gen_random_uuid(), organization_id, id, @column, @author, 'In flight', now(), now() FROM work.retros WHERE id = @id
            """, s.RetroId, ("column", s.Columns[0]), ("author", s.Alice.Id));
        await transaction.CommitAsync(CancellationToken);

        using var moved = await move;
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Contains("In flight", await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task a_card_write_waits_for_a_phase_move_in_flight_and_is_refused_after_it()
    {
        var s = await ScenarioAsync(anonymous: false, hideWhileWriting: true);

        // The move to Group has updated the retro row and not committed yet.
        await using var mover = new NpgsqlConnection(Context.ConnectionString);
        await mover.OpenAsync(CancellationToken);
        await using var transaction = await mover.BeginTransactionAsync(CancellationToken);
        await ExecuteAsync(mover, "UPDATE work.retros SET phase = 2, phase_changed_at = now() WHERE id = @id", s.RetroId);
        var add = s.Alice.Client.PostAsJsonAsync($"{Org}/retros/{s.RetroId}/cards", new AddRetroCardRequest(s.Columns[0], "Just too late"),
            ApiTestContext.Json, CancellationToken);
        await WaitForALockWaitAsync();
        Assert.False(add.IsCompleted);
        await transaction.CommitAsync(CancellationToken);

        // Without the lock the add would have read Write and landed in Group.
        using var refused = await add;
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("retro-phase", await refused.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal(2L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_cards WHERE retro_id = @id", s.RetroId))!);
    }

    [Fact]
    public async Task retro_cards_are_under_forced_row_level_security() =>
        Assert.True((bool)(await ScalarAsync("SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid = 'work.retro_cards'::regclass", Guid.Empty))!);

    // ---- the scenario ----

    private sealed record Person(string Id, string Email, string LastName, HttpClient Client);

    private sealed record Scenario(Guid RetroId, Guid TeamId, Guid SprintId, Guid[] Columns, Person Alice, Person Bob, string Marker);

    /// <summary>
    /// Fay (the test's owner) starts a retro with these settings and opens writing; Alice writes
    /// one card in the first column carrying a marker no other response has a reason to
    /// contain, and Bob one in the second.
    /// </summary>
    private async Task<Scenario> ScenarioAsync(bool anonymous, bool hideWhileWriting)
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id);
        var retro = await StartRetroAsync(sprint.Id);
        var settings = await SettingsAsync(Client, retro.Id, new(anonymous, hideWhileWriting, null, null, retro.Version));
        Assert.True(settings.IsSuccessStatusCode, await settings.Content.ReadAsStringAsync(CancellationToken));
        retro = Parse<RetroBoardView>(await settings.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((anonymous, hideWhileWriting), (retro.IsAnonymous, retro.HideCardsWhileWriting));
        await MoveAsync(retro.Id, RetroPhase.Write);

        var alice = await JoinAsync(OrgRole.Member, "Alice");
        var bob = await JoinAsync(OrgRole.Member, "Bob");
        var columns = retro.Columns.Select(x => x.Id).ToArray();
        var marker = $"alice-secret-{Guid.NewGuid():N}";
        await AddCardAsync(alice.Client, retro.Id, columns[0], marker);
        await AddCardAsync(bob.Client, retro.Id, columns[1], "Bob's thought");
        return new Scenario(retro.Id, team.Id, sprint.Id, columns, alice, bob, marker);
    }

    private static void AssertNothingOfAlice(Scenario s, string body)
    {
        Assert.DoesNotContain(s.Marker, body, StringComparison.Ordinal);
        AssertNoAuthor(s, body);
    }

    private static void AssertNoAuthor(Scenario s, string body)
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
        AssertNoAuthor(s, json);
    }

    private async Task<(string Body, RetroCardView Card)> AddCardAsync(HttpClient client, Guid retroId, Guid columnId, string text)
    {
        var response = await client.PostAsJsonAsync($"{Org}/retros/{retroId}/cards", new AddRetroCardRequest(columnId, text), ApiTestContext.Json, CancellationToken);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.Created, body);
        var card = Parse<RetroBoardView>(body).Columns.Single(x => x.Id == columnId).Cards.Last(x => x.Mine && x.Text == text.Trim());
        return (body, card);
    }

    private Task<HttpResponseMessage> EditAsync(HttpClient client, Guid retroId, Guid cardId, string text, uint version) =>
        client.PatchAsJsonAsync($"{Org}/retros/{retroId}/cards/{cardId}", new EditRetroCardRequest(text, version), ApiTestContext.Json, CancellationToken);

    private Task<HttpResponseMessage> SettingsAsync(HttpClient client, Guid retroId, UpdateRetroSettingsRequest request) =>
        client.PatchAsJsonAsync($"{Org}/retros/{retroId}", request, ApiTestContext.Json, CancellationToken);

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

    private async Task<TeamView> CreateTeamAsync()
    {
        var response = await Client.PostAsJsonAsync($"{Org}/projects/{Project.Key}/teams/", new CreateTeamRequest("Other team", null), ApiTestContext.Json, CancellationToken);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, body);
        return Parse<TeamView>(body);
    }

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

    private async Task<Person> JoinAsync(OrgRole role, string firstName)
    {
        var lastName = $"Q{Guid.NewGuid():N}"[..17];
        var email = $"retro-{firstName}-{Guid.NewGuid():N}@test.local".ToLowerInvariant();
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

    /// <summary>Adds this many cards by this author to the first column, straight into the table.</summary>
    private Task FillAsync(Scenario s, string authorId, int count) => ScalarAsync("""
        INSERT INTO work.retro_cards (id, organization_id, retro_id, column_id, author_id, text, created_at, updated_at)
        SELECT gen_random_uuid(), organization_id, id, @column, @author, 'Filler ' || n, now(), now()
        FROM work.retros, generate_series(1, @count) AS n WHERE id = @id
        """, s.RetroId, ("column", s.Columns[0]), ("author", authorId), ("count", count));

    private async Task ExecuteAsync(NpgsqlConnection connection, string sql, Guid id, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    /// <summary>Until some session of this database waits on a lock: the request under test has reached it.</summary>
    private async Task WaitForALockWaitAsync()
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if ((long)(await ScalarAsync(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", Guid.Empty))! > 0) return;
            await Task.Delay(50, CancellationToken);
        }
        Assert.Fail("No request ever waited for the lock.");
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
