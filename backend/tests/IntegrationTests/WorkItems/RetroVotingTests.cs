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
using Aictiq.SharedKernel.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// Dot voting: each person has a number of votes, at most so many on one card or group, set
/// per retro before voting starts. The database holds the limits however many votes arrive at
/// once and whoever writes them. Totals stay hidden from everyone until Discuss, which ranks
/// the groups and ungrouped cards by them, and nobody ever learns who voted for what.
/// </summary>
/// <remarks>
/// Fay, the organization's owner, starts and facilitates every retro and writes its cards;
/// Alice and Bob are members who vote.
/// </remarks>
[Trait("Category", "Planning")]
public sealed class RetroVotingTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";
    private readonly RecordingPublisher _realtime = new();

    /// <summary>
    /// Requests run as the row-level-security bound role, as in production, so the lock and the
    /// trigger run under RLS. Raw SQL runs on the admin connection unless it says otherwise.
    /// </summary>
    protected override bool AppRole => true;

    protected override Action<IServiceCollection>? ConfigureServices =>
        services => services.Replace(ServiceDescriptor.Singleton<IRealtimePublisher>(_realtime));

    [Fact]
    public async Task each_person_has_five_votes_and_three_per_target_until_the_facilitator_changes_that_before_voting()
    {
        var retro = await StartRetroAsync((await StartedSprintAsync((await DefaultTeamAsync()).Id)).Id);
        Assert.Equal(new RetroVotingView(5, 3, 5, false), retro.Voting);
        Assert.Equal((5L, 3L), (await CountAsync("SELECT votes_per_person FROM work.retros WHERE id = @id", retro.Id),
            await CountAsync("SELECT max_votes_per_target FROM work.retros WHERE id = @id", retro.Id)));
        var bob = await JoinAsync(OrgRole.Member, "Bob");

        // In Prepare, Write and Group the facilitator sets them; the per-target limit may equal the total.
        retro = await LimitsAsync(retro, 8, 4);
        Assert.Equal(new RetroVotingView(8, 4, 8, false), retro.Voting);
        retro = await MoveAsync(retro.Id, RetroPhase.Write);
        retro = await LimitsAsync(retro, 6, null);
        Assert.Equal((6, 4), (retro.Voting.VotesPerPerson, retro.Voting.MaxPerTarget));
        retro = await MoveAsync(retro.Id, RetroPhase.Group);
        retro = await LimitsAsync(retro, 4, 4);
        Assert.Equal((4, 4), (retro.Voting.VotesPerPerson, retro.Voting.MaxPerTarget));

        foreach (var (perPerson, perTarget) in new (int?, int?)[] { (0, null), (21, null), (null, 5), (null, 0), (2, 3) })
        {
            var invalid = await SettingsAsync(Client, retro.Id, perPerson, perTarget, retro.Version);
            Assert.True(invalid.StatusCode == HttpStatusCode.UnprocessableEntity, $"{perPerson}/{perTarget}: {invalid.StatusCode}");
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await SettingsAsync(bob.Client, retro.Id, 3, 1, retro.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SettingsAsync(Client, retro.Id, 3, 1, retro.Version - 1)).StatusCode);

        // Once voting has started the limits are what every vote was cast under: they stay.
        retro = await MoveAsync(retro.Id, RetroPhase.Vote);
        await AssertProblemAsync(SettingsAsync(Client, retro.Id, 5, null, retro.Version), HttpStatusCode.Conflict, "retro-phase");
        await AssertProblemAsync(SettingsAsync(Client, retro.Id, null, 2, retro.Version), HttpStatusCode.Conflict, "retro-phase");
        // Sending the values it has is no change.
        Assert.Equal(HttpStatusCode.OK, (await SettingsAsync(Client, retro.Id, 4, 4, retro.Version)).StatusCode);
        retro = await MoveAsync(retro.Id, RetroPhase.Discuss);
        await AssertProblemAsync(SettingsAsync(Client, retro.Id, 5, null, retro.Version), HttpStatusCode.Conflict, "retro-phase");
        retro = await MoveAsync(retro.Id, RetroPhase.Done);
        await AssertProblemAsync(SettingsAsync(Client, retro.Id, 5, null, retro.Version), HttpStatusCode.Conflict, "retro-done");
        var done = await BoardAsync(Client, retro.Id);
        Assert.Equal((4, 4), (done.Voting.VotesPerPerson, done.Voting.MaxPerTarget));
    }

    [Fact]
    public async Task ten_votes_at_once_on_different_cards_spend_exactly_the_votes_a_person_has()
    {
        var s = await ScenarioAsync([10]);
        var cards = s.Cards[0];

        // Fay and Bob each put one vote on every card at the same moment: five each get through.
        var voters = cards.SelectMany(_ => new[] { (Id: UserId, Client), (Id: s.Bob.Id, s.Bob.Client) }).ToList();
        var all = await Task.WhenAll(voters.Select((voter, n) => VoteAsync(voter.Client, s.RetroId, cards[n / 2], null, 1)));

        foreach (var voter in new[] { UserId, s.Bob.Id })
        {
            var responses = all.Where((_, n) => voters[n].Id == voter).ToList();
            Assert.Equal(5, responses.Count(x => x.StatusCode == HttpStatusCode.OK));
            var refused = responses.Where(x => x.StatusCode != HttpStatusCode.OK).ToList();
            Assert.Equal(5, refused.Count);
            foreach (var response in refused)
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("retro-vote-limit", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
            }
            Assert.Equal(5L, await CountAsync("SELECT coalesce(sum(count), 0) FROM work.retro_votes WHERE retro_id = @id AND voter_id = @voter",
                s.RetroId, ("voter", voter)));
            Assert.Equal(5L, await CountAsync("SELECT count(*) FROM work.retro_votes WHERE retro_id = @id AND voter_id = @voter",
                s.RetroId, ("voter", voter)));
        }

        var board = await BoardAsync(s.Bob.Client, s.RetroId);
        Assert.Equal(0, board.Voting.Remaining);
        Assert.Equal(5, board.Columns[0].Cards.Sum(x => x.MyVotes));
    }

    [Fact]
    public async Task counts_sent_at_once_for_one_target_leave_one_row_within_the_per_target_limit_and_a_count_replaces_the_one_before()
    {
        var s = await ScenarioAsync([3], groups: [(0, [1, 2])]);
        var (lone, group) = (s.Cards[0][0], Assert.Single(s.Board.Groups).Id);

        // Ten requests at once for one card, each setting a count of 1 to 5 (a count replaces the
        // last, it is not added): those over 3 are refused, and the rest leave a single row
        // holding one of the counts asked for, never a second row for the same card.
        var counts = Enumerable.Range(0, 10).Select(n => n % 5 + 1).ToList();
        var responses = await Task.WhenAll(counts.Select(count => VoteAsync(Client, s.RetroId, lone, null, count)));
        foreach (var (count, response) in counts.Zip(responses))
            Assert.True(response.StatusCode == (count > 3 ? HttpStatusCode.Conflict : HttpStatusCode.OK), $"{count}: {response.StatusCode}");
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM work.retro_votes WHERE retro_id = @id", s.RetroId));
        Assert.InRange(await CountAsync("SELECT count FROM work.retro_votes WHERE retro_id = @id", s.RetroId), 1L, 3L);

        // The same holds on a group.
        await AssertProblemAsync(VoteAsync(Client, s.RetroId, null, group, 4), HttpStatusCode.Conflict, "retro-vote-limit");

        // A count replaces the one before, and is held against what the voter has in all.
        var board = await VotedAsync(Client, s.RetroId, lone, null, 3);
        Assert.Equal((3, 2), (Card(board, lone).MyVotes, board.Voting.Remaining));
        board = await VotedAsync(Client, s.RetroId, null, group, 2);
        Assert.Equal((2, 0), (Assert.Single(board.Groups).MyVotes, board.Voting.Remaining));
        await AssertProblemAsync(VoteAsync(Client, s.RetroId, null, group, 3), HttpStatusCode.Conflict, "retro-vote-limit");
        board = await VotedAsync(Client, s.RetroId, lone, null, 1);
        board = await VotedAsync(Client, s.RetroId, null, group, 3);
        Assert.Equal((1, 3, 1), (Card(board, lone).MyVotes, Assert.Single(board.Groups).MyVotes, board.Voting.Remaining));

        // 0 takes the votes back and leaves no row.
        board = await VotedAsync(Client, s.RetroId, lone, null, 0);
        Assert.Equal((0, 2), (Card(board, lone).MyVotes, board.Voting.Remaining));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.retro_votes WHERE retro_id = @id AND card_id IS NOT NULL", s.RetroId));
        Assert.Equal(HttpStatusCode.OK, (await VoteAsync(Client, s.RetroId, lone, null, 0)).StatusCode);
    }

    [Fact]
    public async Task the_database_refuses_votes_over_the_limits_whoever_writes_them()
    {
        var s = await ScenarioAsync([3], groups: [(0, [1, 2])]);
        var (lone, grouped, group) = (s.Cards[0][0], s.Cards[0][1], Assert.Single(s.Board.Groups).Id);
        const string insert = """
            INSERT INTO work.retro_votes (id, organization_id, retro_id, voter_id, card_id, group_id, count)
            SELECT gen_random_uuid(), organization_id, id, @voter, @card::uuid, @group::uuid, @count::smallint FROM work.retros WHERE id = @id
            """;
        Task Insert(string voter, Guid? card, Guid? group, int count) => AsAppRoleAsync(insert, s.RetroId,
            ("voter", voter), ("card", (object?)card ?? DBNull.Value), ("group", (object?)group ?? DBNull.Value), ("count", (short)count));

        // Not even raw SQL, as the application role, gets past a limit.
        await AssertSignalAsync(DatabaseSignals.RetroVoteLimit, Insert("raw-voter", lone, null, 4));
        await Insert("raw-voter", lone, null, 3);
        await Insert("raw-voter", null, group, 2);
        await AssertSignalAsync(DatabaseSignals.RetroVoteLimit, AsAppRoleAsync(
            "UPDATE work.retro_votes SET count = 3 WHERE retro_id = @id AND group_id IS NOT NULL", s.RetroId));
        await AssertSignalAsync(DatabaseSignals.RetroVoteLimit, AsAppRoleAsync(
            "UPDATE work.retro_votes SET count = 4 WHERE retro_id = @id AND card_id IS NOT NULL", s.RetroId));
        // Somebody else's votes are their own.
        await Insert("other-voter", lone, null, 3);
        // A grouped card takes no votes of its own; the shape of a vote is the table's.
        await AssertSignalAsync(DatabaseSignals.RetroVoteTarget, Insert("other-voter", grouped, null, 1));
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Insert("other-voter", lone, group, 1))).SqlState);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() => Insert("other-voter", lone, null, 1))).SqlState);

        // Nor is a vote cast once voting is over.
        await MoveAsync(s.RetroId, RetroPhase.Discuss);
        await AssertSignalAsync(DatabaseSignals.RetroPhase, Insert("late-voter", lone, null, 1));
        Assert.Equal(8L, await CountAsync("SELECT coalesce(sum(count), 0) FROM work.retro_votes WHERE retro_id = @id", s.RetroId));
    }

    [Fact]
    public async Task totals_stay_hidden_from_everyone_until_discuss_and_nobody_learns_who_voted_for_what()
    {
        var s = await ScenarioAsync([2, 1], groups: [(0, [0, 1])], anonymous: true);
        var (card, group) = (s.Cards[1][0], Assert.Single(s.Board.Groups).Id);
        await VotedAsync(s.Alice.Client, s.RetroId, card, null, 2);
        await VotedAsync(s.Alice.Client, s.RetroId, null, group, 1);
        await VotedAsync(Client, s.RetroId, card, null, 1);

        // In Vote each person sees their own votes and what they have left; nobody sees a total,
        // not even the facilitator.
        var (fays, alices, bobs) = (await BoardAsync(Client, s.RetroId), await BoardAsync(s.Alice.Client, s.RetroId), await BoardAsync(s.Bob.Client, s.RetroId));
        foreach (var (board, mine, remaining) in new[] { (fays, (1, 0), 4), (alices, (2, 1), 2), (bobs, (0, 0), 5) })
        {
            Assert.Equal(new RetroVotingView(5, 3, remaining, false), board.Voting);
            Assert.Null(board.Ranking);
            Assert.All(board.Columns.SelectMany(x => x.Cards), x => Assert.Null(x.Votes));
            Assert.All(board.Groups, x => Assert.Null(x.Votes));
            Assert.Equal(mine, (Card(board, card).MyVotes, Assert.Single(board.Groups).MyVotes));
        }
        AssertNothingOfAlice(s, await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken)));
        AssertNothingOfAlice(s, await BodyAsync(VoteAsync(s.Bob.Client, s.RetroId, card, null, 1)));

        // From Discuss on, everyone sees the same totals, and still only their own votes.
        await MoveAsync(s.RetroId, RetroPhase.Discuss);
        (fays, alices, bobs) = (await BoardAsync(Client, s.RetroId), await BoardAsync(s.Alice.Client, s.RetroId), await BoardAsync(s.Bob.Client, s.RetroId));
        foreach (var board in new[] { fays, alices, bobs })
        {
            Assert.True(board.Voting.TotalsVisible);
            Assert.Equal(((int?)4, (int?)1), (Card(board, card).Votes, Assert.Single(board.Groups).Votes));
            Assert.Equal((int?)0, board.Columns[0].Cards.Sum(x => x.Votes));
            Assert.Equal([(group, 1), (card, 4)], board.Ranking!.Select(x => ((x.GroupId ?? x.CardId)!.Value, x.Votes)).OrderBy(x => x.Votes));
        }
        Assert.Equal((2, 1, 1), (Card(alices, card).MyVotes, Card(bobs, card).MyVotes, Card(fays, card).MyVotes));
        AssertNothingOfAlice(s, await BodyAsync(s.Bob.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken)));

        // Votes are cast only while voting.
        await AssertProblemAsync(VoteAsync(s.Alice.Client, s.RetroId, card, null, 3), HttpStatusCode.Conflict, "retro-phase");
        await MoveAsync(s.RetroId, RetroPhase.Done);
        await AssertProblemAsync(VoteAsync(s.Alice.Client, s.RetroId, card, null, 3), HttpStatusCode.Conflict, "retro-done");
        Assert.Equal((int?)4, Card(await BoardAsync(s.Bob.Client, s.RetroId), card).Votes);
    }

    [Fact]
    public async Task discuss_ranks_groups_and_cards_by_votes_with_ties_in_board_order()
    {
        // Went well: w0, w1, w2, w3 (w1 and w2 grouped); To improve: t0, t1, t2; Actions: x0.
        var s = await ScenarioAsync([4, 3, 1], groups: [(0, [1, 2])]);
        var (w0, w3, t0, t1, t2, x0) = (s.Cards[0][0], s.Cards[0][3], s.Cards[1][0], s.Cards[1][1], s.Cards[1][2], s.Cards[2][0]);
        var group = Assert.Single(s.Board.Groups).Id;
        await VotedAsync(Client, s.RetroId, t1, null, 2);
        await VotedAsync(Client, s.RetroId, w0, null, 1);
        await VotedAsync(Client, s.RetroId, null, group, 1);
        await VotedAsync(Client, s.RetroId, w3, null, 1);
        await VotedAsync(s.Bob.Client, s.RetroId, t1, null, 3);
        await VotedAsync(s.Bob.Client, s.RetroId, x0, null, 1);
        await VotedAsync(s.Bob.Client, s.RetroId, t0, null, 1);
        Assert.Null((await BoardAsync(Client, s.RetroId)).Ranking);

        var board = await MoveAsync(s.RetroId, RetroPhase.Discuss);
        // t1 has most; then the ones at 1 by column, and within Went well in board order, the
        // group standing where its first card is (between w0 and w3); t2 has none.
        Assert.Equal([(t1, 5), (w0, 1), (group, 1), (w3, 1), (t0, 1), (x0, 1), (t2, 0)],
            board.Ranking!.Select(x => ((x.GroupId ?? x.CardId)!.Value, x.Votes)));
        Assert.All(board.Ranking!, x => Assert.True((x.GroupId is null) != (x.CardId is null)));
        Assert.Equal(board.Ranking, (await BoardAsync(s.Bob.Client, s.RetroId)).Ranking);
    }

    [Fact]
    public async Task an_anonymous_retro_breaks_ties_by_card_id_never_by_writing_order()
    {
        var s = await ScenarioAsync([6], anonymous: true, phase: RetroPhase.Discuss);
        var ranked = s.Board.Ranking!.Select(x => x.CardId!.Value).ToList();
        Assert.All(s.Board.Ranking!, x => Assert.Equal(0, x.Votes));
        Assert.Equal(s.Board.Columns[0].Cards.Select(x => x.Id), ranked);
        Assert.Equal(ranked.OrderBy(x => x.ToString(), StringComparer.Ordinal), ranked);
    }

    [Fact]
    public async Task a_vote_names_one_ungrouped_card_or_one_group_of_this_retro()
    {
        var s = await ScenarioAsync([3], groups: [(0, [1, 2])]);
        var (lone, grouped, group) = (s.Cards[0][0], s.Cards[0][1], Assert.Single(s.Board.Groups).Id);

        var forGroup = await AssertProblemAsync(VoteAsync(Client, s.RetroId, grouped, null, 1), HttpStatusCode.UnprocessableEntity, "validation");
        Assert.Contains("vote for the group", forGroup, StringComparison.Ordinal);
        foreach (var (card, target, count) in new (Guid?, Guid?, int)[]
        {
            (lone, group, 1), (null, null, 1), (Guid.NewGuid(), null, 1), (null, Guid.NewGuid(), 1), (lone, null, -1), (lone, null, 21),
        })
        {
            var response = await VoteAsync(Client, s.RetroId, card, target, count);
            Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{card}/{target}/{count}: {response.StatusCode}");
        }
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.retro_votes WHERE retro_id = @id", s.RetroId));
    }

    [Fact]
    public async Task votes_are_cast_only_in_the_vote_phase_and_only_by_members()
    {
        var s = await ScenarioAsync([2], phase: RetroPhase.Group);
        await AssertProblemAsync(VoteAsync(Client, s.RetroId, s.Cards[0][0], null, 1), HttpStatusCode.Conflict, "retro-phase");
        Assert.Equal(5, s.Board.Voting.Remaining);

        await MoveAsync(s.RetroId, RetroPhase.Vote);
        var guest = await JoinAsync(OrgRole.Guest, "Gina");
        Assert.Equal(HttpStatusCode.Forbidden, (await VoteAsync(guest.Client, s.RetroId, s.Cards[0][0], null, 1)).StatusCode);
        var guests = await BoardAsync(guest.Client, s.RetroId);
        Assert.Null(guests.Voting.Remaining);
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.retro_votes WHERE retro_id = @id", s.RetroId));
    }

    [Fact]
    public async Task someone_outside_the_organization_cannot_vote()
    {
        var s = await ScenarioAsync([1]);
        var strangerAuth = await Context.RegisterAsync($"retro-vote-stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        (await stranger.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Voting elsewhere", "voting-elsewhere", null, null),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        foreach (var org in new[] { Org, "/api/v1/orgs/voting-elsewhere" })
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PutAsJsonAsync($"{org}/retros/{s.RetroId}/votes",
                new SetRetroVoteRequest(s.Cards[0][0], null, 1), ApiTestContext.Json, CancellationToken)).StatusCode);
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.retro_votes WHERE retro_id = @id", s.RetroId));
    }

    [Fact]
    public async Task a_vote_pushes_nothing_and_moving_on_to_discuss_pushes_ids_only()
    {
        // Nobody else's board changes while voting: totals are hidden and what is left is each
        // person's own. A push would only tell everyone when someone voted.
        var s = await ScenarioAsync([2]);
        _realtime.Clear();

        await VotedAsync(s.Bob.Client, s.RetroId, s.Cards[0][0], null, 2);
        await VotedAsync(s.Bob.Client, s.RetroId, s.Cards[0][0], null, 0);
        await VotedAsync(s.Bob.Client, s.RetroId, s.Cards[0][1], null, 1);
        Assert.Equal(HttpStatusCode.Conflict, (await VoteAsync(s.Bob.Client, s.RetroId, s.Cards[0][0], null, 4)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await VoteAsync(s.Bob.Client, s.RetroId, s.Cards[0][0], null, 0)).StatusCode);
        Assert.Empty(_realtime.Drain());

        // The move to Discuss, which shows the totals, is what everyone refetches on.
        await MoveAsync(s.RetroId, RetroPhase.Discuss);
        AssertPushed(s);
    }

    [Fact]
    public async Task retro_votes_are_under_forced_row_level_security_and_never_audited()
    {
        Assert.Equal(1L, await CountAsync(
            "SELECT count(*) FROM pg_class WHERE oid = 'work.retro_votes'::regclass AND relrowsecurity AND relforcerowsecurity", Guid.Empty));
        var s = await ScenarioAsync([1]);
        await VotedAsync(Client, s.RetroId, s.Cards[0][0], null, 1);
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM audit.audit_log WHERE entity_type LIKE 'Retro%'", s.RetroId));
    }

    // ---- the scenario ----

    private sealed record Person(string Id, HttpClient Client);

    /// <param name="Cards">Per column, in column order, the ids of the cards written there, in writing order.</param>
    private sealed record Scenario(Guid RetroId, RetroBoardView Board, Guid[][] Cards, Person Alice, Person Bob);

    /// <summary>
    /// Fay starts a retro from the default template (anonymous if asked), writes the given number
    /// of cards in its first columns, groups the given cards (by their index in the column, the
    /// later ones dropped on the first), and moves it on to <paramref name="phase"/>.
    /// </summary>
    private async Task<Scenario> ScenarioAsync(int[] cardsPerColumn, (int Column, int[] Cards)[]? groups = null, bool anonymous = false,
        RetroPhase phase = RetroPhase.Vote)
    {
        var retro = await StartRetroAsync((await StartedSprintAsync((await DefaultTeamAsync()).Id)).Id);
        if (anonymous)
            retro = Parse<RetroBoardView>(await BodyAsync(Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
                new UpdateRetroSettingsRequest(true, null, null, null, retro.Version), ApiTestContext.Json, CancellationToken)));
        retro = await MoveAsync(retro.Id, RetroPhase.Write);
        var ids = new List<Guid[]>();
        for (var column = 0; column < cardsPerColumn.Length; column++)
        {
            var columnId = retro.Columns[column].Id;
            var written = new List<Guid>();
            for (var n = 0; n < cardsPerColumn[column]; n++)
            {
                var body = await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards", new AddRetroCardRequest(columnId, $"c{column}-{n}"),
                    ApiTestContext.Json, CancellationToken));
                written.Add(Parse<RetroBoardView>(body).Columns[column].Cards.Single(x => x.Text == $"c{column}-{n}").Id);
            }
            ids.Add([.. written]);
        }
        retro = await MoveAsync(retro.Id, RetroPhase.Group);
        foreach (var (column, members) in groups ?? [])
            foreach (var member in members.Skip(1))
            {
                var (card, target) = (Card(retro, ids[column][member]), Card(retro, ids[column][members[0]]));
                retro = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards/{card.Id}/group",
                    new GroupRetroCardRequest(target.Id, card.GroupId, target.GroupId), ApiTestContext.Json, CancellationToken)));
            }
        if (phase > RetroPhase.Group) retro = await MoveAsync(retro.Id, phase);
        var alice = await JoinAsync(OrgRole.Member, "Alice");
        var bob = await JoinAsync(OrgRole.Member, "Bob");
        return new Scenario(retro.Id, retro, [.. ids], alice, bob);
    }

    private static RetroCardView Card(RetroBoardView board, Guid id) => board.Columns.SelectMany(x => x.Cards).Single(x => x.Id == id);

    private Task<HttpResponseMessage> VoteAsync(HttpClient client, Guid retroId, Guid? cardId, Guid? groupId, int count) =>
        client.PutAsJsonAsync($"{Org}/retros/{retroId}/votes", new SetRetroVoteRequest(cardId, groupId, count), ApiTestContext.Json, CancellationToken);

    private async Task<RetroBoardView> VotedAsync(HttpClient client, Guid retroId, Guid? cardId, Guid? groupId, int count) =>
        Parse<RetroBoardView>(await BodyAsync(VoteAsync(client, retroId, cardId, groupId, count)));

    private Task<HttpResponseMessage> SettingsAsync(HttpClient client, Guid retroId, int? perPerson, int? perTarget, uint version) =>
        client.PatchAsJsonAsync($"{Org}/retros/{retroId}", new UpdateRetroSettingsRequest(null, null, perPerson, perTarget, version),
            ApiTestContext.Json, CancellationToken);

    private async Task<RetroBoardView> LimitsAsync(RetroBoardView retro, int? perPerson, int? perTarget) =>
        Parse<RetroBoardView>(await BodyAsync(SettingsAsync(Client, retro.Id, perPerson, perTarget, retro.Version)));

    private async Task<RetroBoardView> MoveAsync(Guid retroId, RetroPhase phase)
    {
        var current = await BoardAsync(Client, retroId);
        return Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retroId}/phase",
            new MoveRetroPhaseRequest(phase, current.Version), ApiTestContext.Json, CancellationToken)));
    }

    private async Task<RetroBoardView> BoardAsync(HttpClient client, Guid retroId) =>
        (await client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retroId}", ApiTestContext.Json, CancellationToken))!;

    private async Task<RetroBoardView> StartRetroAsync(Guid sprintId) =>
        Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/sprints/{sprintId}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken)));

    private async Task<TeamView> DefaultTeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);

    private async Task<SprintView> StartedSprintAsync(Guid teamId)
    {
        var startsOn = new DateOnly(2040, 1, 1);
        var sprint = Parse<SprintView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest("Sprint", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken)));
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        return sprint;
    }

    private async Task<Person> JoinAsync(OrgRole role, string firstName)
    {
        var auth = await Context.RegisterAsync($"retro-vote-{firstName}-{Guid.NewGuid():N}@test.local".ToLowerInvariant(), firstName, "Voter");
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
        return new Person(auth.User.Id, Context.ClientFor(auth));
    }

    /// <summary>Alice votes but writes nothing and runs nothing: her id in Bob's response could only come from a vote.</summary>
    private static void AssertNothingOfAlice(Scenario s, string body) => Assert.DoesNotContain(s.Alice.Id, body, StringComparison.Ordinal);

    private async Task<string> AssertProblemAsync(Task<HttpResponseMessage> request, HttpStatusCode status, string problem)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} {body}");
        Assert.Contains(problem, body, StringComparison.Ordinal);
        return body;
    }

    private static async Task AssertSignalAsync(string signal, Task write)
    {
        var refused = await Assert.ThrowsAsync<PostgresException>(() => write);
        Assert.Equal((PostgresErrorCodes.RaiseException, signal), (refused.SqlState, refused.MessageText));
    }

    private void AssertPushed(Scenario s)
    {
        var push = Assert.Single(_realtime.Drain());
        Assert.Equal(("retro.changed", Project.Id, (object?)s.RetroId), (push.EventName, push.ProjectId, push.Properties["id"]));
        Assert.Equal(["id", "sprintId", "teamId"], push.Properties.Keys.Order(StringComparer.Ordinal));
    }

    private async Task<string> BodyAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {body}");
        return body;
    }

    private static T Parse<T>(string body) => JsonSerializer.Deserialize<T>(body, ApiTestContext.Json)!;

    /// <summary>One number from the admin connection: <c>@id</c> is the given id, plus any named parameters.</summary>
    private async Task<long> CountAsync(string sql, Guid id, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Runs SQL as <c>aictiq_app</c> in this organization, the way the API's own statements run.</summary>
    private async Task AsAppRoleAsync(string sql, Guid id, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using (var role = new NpgsqlCommand("SET ROLE aictiq_app; SELECT set_config('app.org_id', @org, false);", connection))
        {
            role.Parameters.AddWithValue("org", Organization.Id.ToString());
            await role.ExecuteNonQueryAsync(CancellationToken);
        }
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(CancellationToken);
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
