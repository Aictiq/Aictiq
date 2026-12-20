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
/// Grouping a retro's cards: dropping a card on another of its column makes a group or joins
/// one, taking a card out of a group of two dissolves it, and a group's title is a
/// compare-and-swap. Two people dropping cards at the same moment lose none, and the database
/// itself keeps every group within one column.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroGroupingTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";
    private readonly RecordingPublisher _realtime = new();

    /// <summary>
    /// Requests run as the row-level-security bound role, as in production, so the locks and
    /// the bulk updates of a drop run under RLS. Raw SQL runs on the admin connection unless it
    /// says otherwise.
    /// </summary>
    protected override bool AppRole => true;

    protected override Action<IServiceCollection>? ConfigureServices =>
        services => services.Replace(ServiceDescriptor.Singleton<IRealtimePublisher>(_realtime));

    [Fact]
    public async Task dropping_a_card_on_another_groups_them_and_taking_one_out_of_two_dissolves_the_group()
    {
        var s = await ScenarioAsync(("Went well", 4), ("To improve", 1));
        var (a, b, c, e) = (s.Cards[0][0], s.Cards[0][1], s.Cards[0][2], s.Cards[0][3]);

        // a on b: a new, untitled group of the two, in their column.
        var board = await GroupAsync(s.RetroId, a, b);
        var group = Assert.Single(board.Groups);
        Assert.Equal((s.Columns[0], "", (int?)null, 0), (group.ColumnId, group.Title, group.Votes, group.MyVotes));
        Assert.Equal([group.Id, group.Id, null, null], Members(board, a, b, c, e));

        // c on a, who is grouped: c joins that group.
        board = await GroupAsync(s.RetroId, Card(board, c), Card(board, a));
        Assert.Equal(group.Id, Assert.Single(board.Groups).Id);
        Assert.Equal([group.Id, group.Id, group.Id, null], Members(board, a, b, c, e));

        // Dropping a card on one of its own group changes nothing.
        var again = await GroupAsync(s.RetroId, Card(board, c), Card(board, b));
        Assert.Equal(Members(board, a, b, c, e), Members(again, a, b, c, e));
        Assert.Equal(board.Groups, again.Groups);

        // Out of three, c leaves and the group stays; out of two, a leaves and it dissolves.
        board = await UngroupAsync(s.RetroId, Card(board, c));
        Assert.Equal([group.Id, group.Id, null, null], Members(board, a, b, c, e));
        board = await UngroupAsync(s.RetroId, Card(board, a));
        Assert.Empty(board.Groups);
        Assert.Equal([null, null, null, null], Members(board, a, b, c, e));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.retro_groups WHERE retro_id = @id", s.RetroId));

        // A card moving from one group to another dissolves the group it leaves with one card.
        board = await GroupAsync(s.RetroId, Card(board, a), Card(board, b));
        board = await GroupAsync(s.RetroId, Card(board, c), Card(board, e));
        var second = Card(board, c).GroupId!.Value;
        board = await GroupAsync(s.RetroId, Card(board, a), Card(board, c));
        Assert.Equal(second, Assert.Single(board.Groups).Id);
        Assert.Equal([second, null, second, second], Members(board, a, b, c, e));
        Assert.Equal(5, board.Columns.Sum(x => x.Cards.Count));

        // Ungrouping a card in no group changes nothing.
        var unchanged = await UngroupAsync(s.RetroId, Card(board, b));
        Assert.Equal(Members(board, a, b, c, e), Members(unchanged, a, b, c, e));
        Assert.Equal(board.Groups, unchanged.Groups);
    }

    [Fact]
    public async Task two_cards_dropped_on_a_third_at_the_same_moment_lose_none_and_end_in_one_group_of_three()
    {
        // Three cards in each column, and two drops per column racing: A on B and C on B, both
        // made from the board as it was before either, where no card is grouped. Columns do not
        // wait for each other.
        var s = await ScenarioAsync(("Went well", 3), ("To improve", 3), ("Actions", 3));
        var drops = s.Cards.SelectMany(column => new[] { (Card: column[0], Target: column[1]), (Card: column[2], Target: column[1]) }).ToList();

        var responses = await Task.WhenAll(drops.Select((drop, n) =>
            GroupRequestAsync(n % 2 == 0 ? Client : s.Bob.Client, s.RetroId, drop.Card.Id, drop.Target.Id, null, null)));

        // In each column one drop makes the group and the other finds B grouped since it looked: a
        // 409, never a second group, a card in two groups or a lost card.
        var refused = new List<(RetroCardView Card, RetroCardView Target)>();
        for (var column = 0; column < s.Cards.Length; column++)
        {
            var statuses = new[] { responses[2 * column].StatusCode, responses[2 * column + 1].StatusCode };
            Assert.True(statuses.Order().SequenceEqual([HttpStatusCode.OK, HttpStatusCode.Conflict]), string.Join(", ", statuses));
            refused.Add(drops[statuses[0] == HttpStatusCode.Conflict ? 2 * column : 2 * column + 1]);
        }
        var raced = await BoardAsync(Client, s.RetroId);
        Assert.Equal(3, raced.Groups.Count);
        foreach (var (column, cards) in s.Columns.Zip(s.Cards))
        {
            var group = Assert.Single(raced.Groups, x => x.ColumnId == column);
            Assert.Equal(2, Members(raced, cards).Count(x => x == group.Id));
            Assert.Equal(1, Members(raced, cards).Count(x => x is null));
        }
        AssertEveryCardOnce(raced);

        // Each refused caller refetches and drops again: one group of three per column.
        foreach (var (card, target) in refused)
            await GroupAsync(s.RetroId, Card(raced, card), Card(raced, target));
        var after = await BoardAsync(Client, s.RetroId);
        Assert.Equal(raced.Groups, after.Groups);
        foreach (var (column, cards) in s.Columns.Zip(s.Cards))
        {
            var group = Assert.Single(after.Groups, x => x.ColumnId == column);
            Assert.Equal([group.Id, group.Id, group.Id], Members(after, cards));
        }
        AssertEveryCardOnce(after);
        Assert.Equal(9L, await CountAsync("SELECT count(*) FROM work.retro_cards WHERE retro_id = @id AND group_id IS NOT NULL", s.RetroId));

        void AssertEveryCardOnce(RetroBoardView board) =>
            Assert.Equal(s.Cards.SelectMany(x => x).Select(x => x.Id).Order(), board.Columns.SelectMany(x => x.Cards).Select(x => x.Id).Order());
    }

    [Fact]
    public async Task four_cards_dropped_on_one_at_the_same_moment_make_one_group_and_three_conflicts()
    {
        var s = await ScenarioAsync(("Went well", 5));
        var target = s.Cards[0][0];
        var dropped = s.Cards[0][1..];

        var responses = await Task.WhenAll(dropped.Select((card, n) =>
            GroupRequestAsync(n % 2 == 0 ? Client : s.Bob.Client, s.RetroId, card.Id, target.Id, null, null)));

        // The drops queue on the column: the first groups two cards, the rest find the target grouped.
        Assert.Equal(1, responses.Count(x => x.StatusCode == HttpStatusCode.OK));
        Assert.Equal(3, responses.Count(x => x.StatusCode == HttpStatusCode.Conflict));
        var raced = await BoardAsync(Client, s.RetroId);
        var group = Assert.Single(raced.Groups);
        Assert.Equal(2, Members(raced, s.Cards[0]).Count(x => x == group.Id));

        // Each refused caller refetches and drops again: one group of all five, every card once.
        foreach (var (card, response) in dropped.Zip(responses).Where(x => x.Second.StatusCode == HttpStatusCode.Conflict))
        {
            var current = await BoardAsync(Client, s.RetroId);
            await GroupAsync(s.RetroId, Card(current, card), Card(current, target));
        }
        var after = await BoardAsync(Client, s.RetroId);
        Assert.Equal(group, Assert.Single(after.Groups));
        Assert.All(Members(after, s.Cards[0]), x => Assert.Equal(group.Id, x));
        Assert.Equal(s.Cards[0].Select(x => x.Id).Order(), after.Columns.SelectMany(x => x.Cards).Select(x => x.Id).Order());
    }

    [Fact]
    public async Task an_organization_member_who_is_only_a_guest_of_the_project_cannot_group()
    {
        var s = await ScenarioAsync(("Went well", 3));
        var (a, b, c) = (s.Cards[0][0], s.Cards[0][1], s.Cards[0][2]);
        var group = Assert.Single((await GroupAsync(s.RetroId, a, b)).Groups);
        var guest = await JoinAsync(OrgRole.Member, "Grace");
        (await Client.PutAsJsonAsync($"{Org}/projects/{Project.Key}/members/{guest.Id}", new UpdateProjectMemberRequest(ProjectRole.Guest),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        // Private, so the explicit Guest role is Grace's effective one: in a project the whole
        // organization sees, an organization Member stays a project Member whatever role is set.
        var project = (await Client.GetFromJsonAsync<ProjectView>($"{Org}/projects/{Project.Key}", ApiTestContext.Json, CancellationToken))!;
        (await Client.PatchAsJsonAsync($"{Org}/projects/{Project.Key}", new UpdateProjectRequest(null, null, ProjectVisibility.Private, null, null, project.Version),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        // The organization role passes the route; the project role is what refuses.
        Assert.Equal(HttpStatusCode.OK, (await guest.Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken)).StatusCode);
        foreach (var (write, response) in new[]
        {
            ("group", await GroupRequestAsync(guest.Client, s.RetroId, c.Id, a.Id, null, group.Id)),
            ("ungroup", await UngroupRequestAsync(guest.Client, s.RetroId, a.Id, group.Id)),
            ("title", await RenameAsync(guest.Client, s.RetroId, group.Id, "Guest", group.Version)),
        })
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{write}: {response.StatusCode}");
        Assert.Equal(group, Assert.Single((await BoardAsync(Client, s.RetroId)).Groups));
    }

    [Fact]
    public async Task a_drop_made_on_groups_that_have_changed_since_is_a_conflict()
    {
        var s = await ScenarioAsync(("Went well", 3));
        var (a, b, c) = (s.Cards[0][0], s.Cards[0][1], s.Cards[0][2]);
        var group = Assert.Single((await GroupAsync(s.RetroId, a, b)).Groups);

        // Each made from the board before a and b were grouped, or naming a group a is not in.
        Assert.Equal(HttpStatusCode.Conflict, (await GroupRequestAsync(Client, s.RetroId, a.Id, c.Id, null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await GroupRequestAsync(Client, s.RetroId, c.Id, a.Id, null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await UngroupRequestAsync(Client, s.RetroId, a.Id, Guid.NewGuid())).StatusCode);
        var board = await BoardAsync(Client, s.RetroId);
        Assert.Equal([group.Id, group.Id, null], Members(board, a, b, c));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM work.retro_groups WHERE retro_id = @id", s.RetroId));
    }

    [Fact]
    public async Task groups_stay_within_one_column_in_the_api_and_in_the_database()
    {
        var s = await ScenarioAsync(("Went well", 2), ("To improve", 1));
        var (a, b, d) = (s.Cards[0][0], s.Cards[0][1], s.Cards[1][0]);

        var across = await GroupRequestAsync(Client, s.RetroId, a.Id, d.Id, null, null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, across.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GroupRequestAsync(Client, s.RetroId, a.Id, a.Id, null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GroupRequestAsync(Client, s.RetroId, a.Id, Guid.NewGuid(), null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GroupRequestAsync(Client, s.RetroId, Guid.NewGuid(), a.Id, null, null)).StatusCode);
        Assert.Empty((await BoardAsync(Client, s.RetroId)).Groups);

        var board = await GroupAsync(s.RetroId, a, b);
        var group = Assert.Single(board.Groups);

        // Not even raw SQL, as the application role, puts a card of another column in the group.
        var crossed = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppRoleAsync("UPDATE work.retro_cards SET group_id = @group WHERE id = @id", d.Id, ("group", group.Id)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, crossed.SqlState);
        // Nor makes a group in a column of another retro.
        var other = await StartRetroAsync((await StartedSprintAsync((await CreateTeamAsync()).Id)).Id);
        var foreign = await Assert.ThrowsAsync<PostgresException>(() => AsAppRoleAsync("""
            INSERT INTO work.retro_groups (id, organization_id, retro_id, column_id)
            SELECT gen_random_uuid(), organization_id, id, @column FROM work.retros WHERE id = @id
            """, s.RetroId, ("column", other.Columns[0].Id)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, foreign.SqlState);

        // Deleting a group frees its cards and deletes none of them.
        await AsAppRoleAsync("DELETE FROM work.retro_groups WHERE id = @id", group.Id);
        board = await BoardAsync(Client, s.RetroId);
        Assert.Equal([null, null], Members(board, a, b));
        Assert.Equal([s.Columns[0], s.Columns[0]], new[] { Card(board, a).ColumnId, Card(board, b).ColumnId });
        Assert.Equal(3L, await CountAsync("SELECT count(*) FROM work.retro_cards WHERE retro_id = @id", s.RetroId));
    }

    [Fact]
    public async Task a_group_title_is_a_compare_and_swap_that_records_nobody()
    {
        var s = await ScenarioAsync(("Went well", 2));
        var group = Assert.Single((await GroupAsync(s.RetroId, s.Cards[0][0], s.Cards[0][1])).Groups);

        // Anyone taking part titles a group; the title is trimmed.
        var renamed = await RenameAsync(s.Bob.Client, s.RetroId, group.Id, "  Deploys  ", group.Version);
        var body = await renamed.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(renamed.StatusCode == HttpStatusCode.OK, body);
        var titled = Assert.Single(Parse<RetroBoardView>(body).Groups);
        Assert.Equal("Deploys", titled.Title);
        Assert.NotEqual(group.Version, titled.Version);

        // A second edit from the same starting point is a conflict, not an overwrite.
        Assert.Equal(HttpStatusCode.Conflict, (await RenameAsync(Client, s.RetroId, group.Id, "Releases", group.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await RenameAsync(Client, s.RetroId, group.Id, new string('t', 121), titled.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await RenameAsync(Client, s.RetroId, Guid.NewGuid(), "Nothing", titled.Version)).StatusCode);
        var longest = await RenameAsync(Client, s.RetroId, group.Id, new string('t', 120), titled.Version);
        Assert.Equal(HttpStatusCode.OK, longest.StatusCode);
        var cleared = await RenameAsync(Client, s.RetroId, group.Id, "   ",
            Assert.Single(Parse<RetroBoardView>(await longest.Content.ReadAsStringAsync(CancellationToken)).Groups).Version);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal("", Assert.Single(Parse<RetroBoardView>(await cleared.Content.ReadAsStringAsync(CancellationToken)).Groups).Title);

        // Nothing names who grouped or titled: not the board, not the table, not the audit log.
        var fays = await BodyAsync(Client.GetAsync($"{Org}/retros/{s.RetroId}", CancellationToken));
        Assert.DoesNotContain(s.Bob.Id, fays, StringComparison.Ordinal);
        Assert.Equal(["column_id", "id", "organization_id", "retro_id", "title"], await ColumnsAsync("retro_groups"));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM audit.audit_log WHERE entity_type LIKE 'Retro%' OR entity_id = @id::text", group.Id));
    }

    [Fact]
    public async Task grouping_happens_only_in_the_group_phase_and_only_for_members()
    {
        var s = await ScenarioAsync(("Went well", 3));
        var (a, b, c) = (s.Cards[0][0], s.Cards[0][1], s.Cards[0][2]);
        var board = await GroupAsync(s.RetroId, a, b);
        var group = Assert.Single(board.Groups);

        var guest = await JoinAsync(OrgRole.Guest, "Gina");
        Assert.Equal(HttpStatusCode.Forbidden, (await GroupRequestAsync(guest.Client, s.RetroId, c.Id, a.Id, null, group.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await UngroupRequestAsync(guest.Client, s.RetroId, a.Id, group.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RenameAsync(guest.Client, s.RetroId, group.Id, "Guest", group.Version)).StatusCode);

        // From Vote on the groups are what people vote on: they no longer change.
        await MoveAsync(s.RetroId, RetroPhase.Vote);
        await AssertRefusedAsync("retro-phase");
        await MoveAsync(s.RetroId, RetroPhase.Done);
        await AssertRefusedAsync("retro-done");
        var after = await BoardAsync(Client, s.RetroId);
        // The group as it was; only its total now shows (nobody voted), as it does from Discuss on.
        var kept = Assert.Single(after.Groups);
        Assert.Equal(group with { Votes = 0 }, kept);
        Assert.Equal([group.Id, group.Id, null], Members(after, a, b, c));

        async Task AssertRefusedAsync(string problem)
        {
            foreach (var (write, response) in new[]
            {
                ("group", await GroupRequestAsync(Client, s.RetroId, c.Id, a.Id, null, group.Id)),
                ("ungroup", await UngroupRequestAsync(Client, s.RetroId, a.Id, group.Id)),
                ("title", await RenameAsync(Client, s.RetroId, group.Id, "Late", group.Version)),
            })
            {
                Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{write}: {response.StatusCode}");
                Assert.Contains(problem, await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task cards_are_not_grouped_while_writing()
    {
        var s = await ScenarioAsync(RetroPhase.Write, ("Went well", 2));
        var response = await GroupRequestAsync(Client, s.RetroId, s.Cards[0][0].Id, s.Cards[0][1].Id, null, null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("retro-phase", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM work.retro_groups WHERE retro_id = @id", s.RetroId));
    }

    [Fact]
    public async Task someone_outside_the_organization_finds_no_card_or_group()
    {
        var s = await ScenarioAsync(("Went well", 2));
        var (a, b) = (s.Cards[0][0], s.Cards[0][1]);
        var group = Assert.Single((await GroupAsync(s.RetroId, a, b)).Groups);
        var strangerAuth = await Context.RegisterAsync($"retro-group-stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        (await stranger.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Grouping elsewhere", "grouping-elsewhere", null, null),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();

        foreach (var org in new[] { Org, "/api/v1/orgs/grouping-elsewhere" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"{org}/retros/{s.RetroId}/cards/{a.Id}/ungroup",
                new UngroupRetroCardRequest(group.Id), ApiTestContext.Json, CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"{org}/retros/{s.RetroId}/cards/{a.Id}/group",
                new GroupRetroCardRequest(b.Id, group.Id, group.Id), ApiTestContext.Json, CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PatchAsJsonAsync($"{org}/retros/{s.RetroId}/groups/{group.Id}",
                new RenameRetroGroupRequest("Stranger", group.Version), ApiTestContext.Json, CancellationToken)).StatusCode);
        }
        Assert.Equal(group, Assert.Single((await BoardAsync(Client, s.RetroId)).Groups));
    }

    [Fact]
    public async Task grouping_pushes_once_the_change_is_committed()
    {
        var s = await ScenarioAsync(("Went well", 2));
        var groupsAtPush = new ConcurrentQueue<long>();
        _realtime.OnPush = async retroId =>
            groupsAtPush.Enqueue(await CountAsync("SELECT count(*) FROM work.retro_cards WHERE retro_id = @id AND group_id IS NOT NULL", retroId));
        _realtime.Clear();

        var board = await GroupAsync(s.RetroId, s.Cards[0][0], s.Cards[0][1]);
        AssertPushed(s);
        var group = Assert.Single(board.Groups);
        board = Parse<RetroBoardView>(await BodyAsync(RenameAsync(Client, s.RetroId, group.Id, "Named", group.Version)));
        AssertPushed(s);
        await UngroupAsync(s.RetroId, Card(board, s.Cards[0][0]));
        AssertPushed(s);
        Assert.Equal([2L, 2L, 0L], groupsAtPush);

        // A refused write changes nothing and pushes nothing.
        Assert.Equal(HttpStatusCode.NotFound, (await RenameAsync(Client, s.RetroId, group.Id, "Gone", group.Version)).StatusCode);
        Assert.Empty(_realtime.Drain());
    }

    [Fact]
    public async Task retro_groups_are_under_forced_row_level_security() =>
        Assert.Equal(1L, await CountAsync(
            "SELECT count(*) FROM pg_class WHERE oid = 'work.retro_groups'::regclass AND relrowsecurity AND relforcerowsecurity", Guid.Empty));

    // ---- the scenario ----

    private sealed record Person(string Id, HttpClient Client);

    /// <param name="Cards">Per column, in column order, the cards written there, in the order they were written.</param>
    private sealed record Scenario(Guid RetroId, Guid[] Columns, RetroCardView[][] Cards, Person Bob);

    /// <summary>
    /// The test's owner starts a retro with these columns (named as the default template's) and
    /// writes the given number of cards in each, then moves the retro on to grouping. Bob is a
    /// member who takes part.
    /// </summary>
    private Task<Scenario> ScenarioAsync(params (string Column, int Cards)[] columns) => ScenarioAsync(RetroPhase.Group, columns);

    private async Task<Scenario> ScenarioAsync(RetroPhase phase, params (string Column, int Cards)[] columns)
    {
        var retro = await StartRetroAsync((await StartedSprintAsync((await DefaultTeamAsync()).Id)).Id);
        retro = await MoveAsync(retro.Id, RetroPhase.Write);
        var ids = new List<Guid[]>();
        foreach (var (name, count) in columns)
        {
            var columnId = retro.Columns.Single(x => x.Name == name).Id;
            var written = new List<Guid>();
            for (var n = 0; n < count; n++)
            {
                var body = await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards", new AddRetroCardRequest(columnId, $"{name} {n}"),
                    ApiTestContext.Json, CancellationToken));
                written.Add(Parse<RetroBoardView>(body).Columns.Single(x => x.Id == columnId).Cards
                    .Single(x => x.Text == $"{name} {n}").Id);
            }
            ids.Add([.. written]);
        }
        retro = phase == RetroPhase.Write ? await BoardAsync(Client, retro.Id) : await MoveAsync(retro.Id, phase);
        var cards = ids.Select(column => column.Select(id => Card(retro, id)).ToArray()).ToArray();
        var bob = await JoinAsync(OrgRole.Member, "Bob");
        return new Scenario(retro.Id, [.. columns.Select(x => retro.Columns.Single(column => column.Name == x.Column).Id)], cards, bob);
    }

    private static RetroCardView Card(RetroBoardView board, Guid id) => board.Columns.SelectMany(x => x.Cards).Single(x => x.Id == id);

    private static RetroCardView Card(RetroBoardView board, RetroCardView card) => Card(board, card.Id);

    private static Guid?[] Members(RetroBoardView board, params RetroCardView[] cards) => [.. cards.Select(x => Card(board, x).GroupId)];

    private async Task<RetroBoardView> GroupAsync(Guid retroId, RetroCardView card, RetroCardView target) =>
        Parse<RetroBoardView>(await BodyAsync(GroupRequestAsync(Client, retroId, card.Id, target.Id, card.GroupId, target.GroupId)));

    private async Task<RetroBoardView> UngroupAsync(Guid retroId, RetroCardView card) =>
        Parse<RetroBoardView>(await BodyAsync(UngroupRequestAsync(Client, retroId, card.Id, card.GroupId)));

    /// <summary>A drop of one card on another, made on a board where they were in these groups.</summary>
    private Task<HttpResponseMessage> GroupRequestAsync(HttpClient client, Guid retroId, Guid cardId, Guid targetId, Guid? expected, Guid? expectedTarget) =>
        client.PostAsJsonAsync($"{Org}/retros/{retroId}/cards/{cardId}/group", new GroupRetroCardRequest(targetId, expected, expectedTarget),
            ApiTestContext.Json, CancellationToken);

    private Task<HttpResponseMessage> UngroupRequestAsync(HttpClient client, Guid retroId, Guid cardId, Guid? expected) =>
        client.PostAsJsonAsync($"{Org}/retros/{retroId}/cards/{cardId}/ungroup", new UngroupRetroCardRequest(expected), ApiTestContext.Json, CancellationToken);

    private Task<HttpResponseMessage> RenameAsync(HttpClient client, Guid retroId, Guid groupId, string title, uint version) =>
        client.PatchAsJsonAsync($"{Org}/retros/{retroId}/groups/{groupId}", new RenameRetroGroupRequest(title, version), ApiTestContext.Json, CancellationToken);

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

    private async Task<TeamView> CreateTeamAsync() =>
        Parse<TeamView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/projects/{Project.Key}/teams/", new CreateTeamRequest("Grouping team", null),
            ApiTestContext.Json, CancellationToken)));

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
        var auth = await Context.RegisterAsync($"retro-group-{firstName}-{Guid.NewGuid():N}@test.local".ToLowerInvariant(), firstName, "Grouper");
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

    /// <summary>The table's columns by name, in order, from the catalog.</summary>
    private async Task<List<string>> ColumnsAsync(string table)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT column_name FROM information_schema.columns WHERE table_schema = 'work' AND table_name = @table ORDER BY column_name", connection);
        command.Parameters.AddWithValue("table", table);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken)) names.Add(reader.GetString(0));
        return names;
    }

    private async Task<long> CountAsync(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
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
