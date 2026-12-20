using System.Net.Http.Json;
using System.Text.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Persistence;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// What the database itself holds for retro templates, the mood check and the discussion,
/// whoever writes the rows: raw SQL as the application role gets past none of it. The endpoints
/// built on these tables are tested in their own classes; this one needs none of them.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroSchemaTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    protected override bool AppRole => true;

    [Fact]
    public async Task a_template_holds_the_rules_of_a_retros_columns_and_limits_and_a_name_once_per_scope()
    {
        var team = await DefaultTeamAsync();
        const string insert = """
            INSERT INTO work.retro_templates (id, organization_id, project_id, team_id, name, columns, votes_per_person, max_votes_per_target, created_by, created_at, updated_at)
            VALUES (gen_random_uuid(), @org, @id, @team::uuid, @name, @columns, @perPerson, @perTarget, 'someone', now(), now())
            """;
        Task Insert(Guid? teamId, string name, string?[] columns, short perPerson = 5, short perTarget = 3) => AsAppRoleAsync(insert, Project.Id,
            ("org", Organization.Id), ("team", (object?)teamId ?? DBNull.Value), ("name", name), ("columns", columns),
            ("perPerson", perPerson), ("perTarget", perTarget));

        await Insert(null, "Our format", ["Keep", "Drop", "Try"]);
        await Insert(team.Id, "Our format", ["Keep", "Drop"], 8, 8);

        foreach (var columns in new[]
        {
            new string?[] { "Alone" },
            ["1", "2", "3", "4", "5", "6", "7"],
            ["Same", "same "],
            ["Fine", "   "],
            ["Fine", new string('x', 61)],
            ["Fine", null],
        })
            await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Insert(null, $"Columns {Guid.NewGuid():N}", columns));
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Insert(null, "Too many votes", ["A", "B"], 21, 3));
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Insert(null, "Over the total", ["A", "B"], 3, 4));
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Insert(null, "  ", ["A", "B"]));

        // One name per scope ignoring case: the project's, and each team's, apart.
        await AssertViolationAsync(PostgresErrorCodes.UniqueViolation, Insert(null, "OUR FORMAT", ["A", "B"]));
        await AssertViolationAsync(PostgresErrorCodes.UniqueViolation, Insert(team.Id, "our format", ["A", "B"]));
        Assert.Equal(2L, await CountAsync("SELECT count(*) FROM work.retro_templates WHERE project_id = @id", Project.Id));
    }

    [Fact]
    public async Task a_mood_score_is_taken_only_while_the_mood_check_is_on_and_writing_has_not_ended()
    {
        var retro = await StartRetroAsync((await FinishedSprintAsync((await DefaultTeamAsync()).Id)).Id);
        Assert.False(await ScalarAsync<bool>("SELECT mood_check FROM work.retros WHERE id = @id", retro.Id));
        const string upsert = """
            INSERT INTO work.retro_moods (id, organization_id, retro_id, voter_id, score)
            VALUES (gen_random_uuid(), @org, @id, @voter, @score)
            ON CONFLICT (organization_id, retro_id, voter_id) DO UPDATE SET score = EXCLUDED.score
            """;
        Task Score(string voter, short score) => AsAppRoleAsync(upsert, retro.Id, ("org", Organization.Id), ("voter", voter), ("score", score));

        // Off by default: no score at all.
        await AssertSignalAsync(DatabaseSignals.RetroMoodClosed, Score("alice", 4));
        await ExecuteAsync("UPDATE work.retros SET mood_check = true WHERE id = @id", retro.Id);

        // Open in Setup and Write: one row per person, changed in place, 1 to 5.
        await Score("alice", 4);
        await MoveAsync(retro.Id, RetroPhase.Write);
        await Score("alice", 2);
        await Score("bob", 5);
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Score("carol", 6));
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Score("carol", 0));
        Assert.Equal(7L, await CountAsync("SELECT sum(score) FROM work.retro_moods WHERE retro_id = @id", retro.Id));
        await AssertViolationAsync(PostgresErrorCodes.UniqueViolation, AsAppRoleAsync(
            "INSERT INTO work.retro_moods (id, organization_id, retro_id, voter_id, score) VALUES (gen_random_uuid(), @org, @id, 'alice', 3)",
            retro.Id, ("org", Organization.Id)));

        // Closed once grouping starts, for new scores and changed ones.
        await MoveAsync(retro.Id, RetroPhase.Group);
        await AssertSignalAsync(DatabaseSignals.RetroMoodClosed, Score("carol", 3));
        await AssertSignalAsync(DatabaseSignals.RetroMoodClosed, Score("alice", 5));
        await AssertSignalAsync(DatabaseSignals.RetroMoodClosed, AsAppRoleAsync("UPDATE work.retro_moods SET score = 1 WHERE retro_id = @id", retro.Id));
        Assert.Equal(7L, await CountAsync("SELECT sum(score) FROM work.retro_moods WHERE retro_id = @id", retro.Id));

        // A retro this organization cannot see (here: none at all) takes no score.
        await AssertSignalAsync(DatabaseSignals.RetroMoodClosed, AsAppRoleAsync(
            "INSERT INTO work.retro_moods (id, organization_id, retro_id, voter_id, score) VALUES (gen_random_uuid(), @org, @id, 'dave', 3)",
            Guid.NewGuid(), ("org", Organization.Id)));
    }

    [Fact]
    public async Task comments_and_reactions_are_written_only_while_discussing_and_only_on_a_group_or_an_ungrouped_card()
    {
        var (retroId, group, grouped, lone) = await DiscussableRetroAsync();
        const string comment = """
            INSERT INTO work.retro_comments (id, organization_id, retro_id, card_id, group_id, author_id, text, created_at)
            VALUES (gen_random_uuid(), @org, @id, @card::uuid, @group::uuid, 'alice', @text, now())
            """;
        const string reaction = """
            INSERT INTO work.retro_reactions (id, organization_id, retro_id, card_id, group_id, user_id, emoji)
            VALUES (gen_random_uuid(), @org, @id, @card::uuid, @group::uuid, @user, @emoji)
            """;
        Task Comment(Guid? card, Guid? target, string text = "A thought") => AsAppRoleAsync(comment, retroId,
            ("org", Organization.Id), ("card", (object?)card ?? DBNull.Value), ("group", (object?)target ?? DBNull.Value), ("text", text));
        Task React(Guid? card, Guid? target, string emoji, string user = "alice") => AsAppRoleAsync(reaction, retroId,
            ("org", Organization.Id), ("card", (object?)card ?? DBNull.Value), ("group", (object?)target ?? DBNull.Value), ("emoji", emoji), ("user", user));

        // Voting: nothing to discuss yet.
        await AssertSignalAsync(DatabaseSignals.RetroPhase, Comment(lone, null));
        await AssertSignalAsync(DatabaseSignals.RetroPhase, React(null, group, "👍"));

        await MoveAsync(retroId, RetroPhase.Discuss);
        await Comment(lone, null);
        await Comment(null, group);
        await React(lone, null, "👍");
        await React(lone, null, "🎉");
        await React(lone, null, "👍", "bob");
        await React(null, group, "❤️");

        // A grouped card is discussed through its group; exactly one target; the item comments' emoji only.
        await AssertSignalAsync(DatabaseSignals.RetroDiscussionTarget, Comment(grouped, null));
        await AssertSignalAsync(DatabaseSignals.RetroDiscussionTarget, React(grouped, null, "👍"));
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Comment(lone, group));
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Comment(null, null));
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, React(lone, null, "🦄"));
        await AssertViolationAsync(PostgresErrorCodes.CheckViolation, Comment(lone, null, "   "));
        // varchar(1000) refuses an overlong text before the trigger or the check runs.
        await AssertViolationAsync(PostgresErrorCodes.StringDataRightTruncation, Comment(lone, null, new string('x', 1001)));
        // One reaction per person, target and emoji.
        await AssertViolationAsync(PostgresErrorCodes.UniqueViolation, React(lone, null, "👍"));

        // A target of another retro is not this retro's.
        var other = await DiscussableRetroAsync();
        await AssertSignalAsync(DatabaseSignals.RetroDiscussionTarget, Comment(other.Lone, null));

        // Taking a reaction back is a discussion write too.
        await AsAppRoleAsync("DELETE FROM work.retro_reactions WHERE retro_id = @id AND emoji = '🎉'", retroId);
        Assert.Equal((2L, 3L), (await CountAsync("SELECT count(*) FROM work.retro_comments WHERE retro_id = @id", retroId),
            await CountAsync("SELECT count(*) FROM work.retro_reactions WHERE retro_id = @id", retroId)));

        // Done keeps what was said: no new row, no change, no delete.
        await MoveAsync(retroId, RetroPhase.Done);
        await AssertSignalAsync(DatabaseSignals.RetroPhase, Comment(lone, null));
        await AssertSignalAsync(DatabaseSignals.RetroPhase, React(lone, null, "👀"));
        await AssertSignalAsync(DatabaseSignals.RetroPhase, AsAppRoleAsync("UPDATE work.retro_comments SET text = 'Changed' WHERE retro_id = @id", retroId));
        await AssertSignalAsync(DatabaseSignals.RetroPhase, AsAppRoleAsync("DELETE FROM work.retro_comments WHERE retro_id = @id", retroId));
        await AssertSignalAsync(DatabaseSignals.RetroPhase, AsAppRoleAsync("DELETE FROM work.retro_reactions WHERE retro_id = @id", retroId));

        // The retro going takes its discussion with it.
        await ExecuteAsync("DELETE FROM work.retros WHERE id = @id", retroId);
        Assert.Equal(0L, await CountAsync(
            "SELECT (SELECT count(*) FROM work.retro_comments WHERE retro_id = @id) + (SELECT count(*) FROM work.retro_reactions WHERE retro_id = @id)", retroId));
    }

    // ---- the scenario ----

    /// <summary>
    /// A retro in Vote whose first column holds a group of two cards and whose second holds one
    /// lone card, in a sprint of its own.
    /// </summary>
    private async Task<(Guid RetroId, Guid Group, Guid Grouped, Guid Lone)> DiscussableRetroAsync()
    {
        var retro = await StartRetroAsync((await FinishedSprintAsync((await DefaultTeamAsync()).Id)).Id);
        retro = await MoveAsync(retro.Id, RetroPhase.Write);
        foreach (var (column, text) in new[] { (0, "first"), (0, "second"), (1, "lone") })
            await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards", new AddRetroCardRequest(retro.Columns[column].Id, text),
                ApiTestContext.Json, CancellationToken));
        retro = await MoveAsync(retro.Id, RetroPhase.Group);
        var (first, second) = (retro.Columns[0].Cards.Single(x => x.Text == "first"), retro.Columns[0].Cards.Single(x => x.Text == "second"));
        retro = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards/{second.Id}/group",
            new GroupRetroCardRequest(first.Id, null, null), ApiTestContext.Json, CancellationToken)));
        retro = await MoveAsync(retro.Id, RetroPhase.Vote);
        return (retro.Id, Assert.Single(retro.Groups).Id, first.Id, retro.Columns[1].Cards.Single().Id);
    }

    private async Task<RetroBoardView> MoveAsync(Guid retroId, RetroPhase phase)
    {
        var current = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retroId}", ApiTestContext.Json, CancellationToken))!;
        return Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retroId}/phase",
            new MoveRetroPhaseRequest(phase, current.Version), ApiTestContext.Json, CancellationToken)));
    }

    private async Task<RetroBoardView> StartRetroAsync(Guid sprintId) =>
        Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/sprints/{sprintId}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken)));

    private async Task<TeamView> DefaultTeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);

    private int _sprints;

    /// <summary>A finished sprint of the team, after any this test made before: a team's sprints do not overlap.</summary>
    private async Task<SprintView> FinishedSprintAsync(Guid teamId)
    {
        var startsOn = new DateOnly(2040, 1, 1).AddDays(20 * _sprints++);
        var sprint = Parse<SprintView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest($"Sprint {_sprints}", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken)));
        // Completed directly: a team has one active sprint at a time, these tests need several retros,
        // and a completed sprint's report is not what they are about.
        await ExecuteAsync("UPDATE work.sprints SET state = 2, started_at = now(), completed_at = now() WHERE id = @id", sprint.Id);
        return sprint;
    }

    private async Task<string> BodyAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {body}");
        return body;
    }

    private static T Parse<T>(string body) => JsonSerializer.Deserialize<T>(body, ApiTestContext.Json)!;

    private static async Task AssertSignalAsync(string signal, Task write)
    {
        var refused = await Assert.ThrowsAsync<PostgresException>(() => write);
        Assert.Equal((PostgresErrorCodes.RaiseException, signal), (refused.SqlState, refused.MessageText));
    }

    private static async Task AssertViolationAsync(string sqlState, Task write) =>
        Assert.Equal(sqlState, (await Assert.ThrowsAsync<PostgresException>(() => write)).SqlState);

    /// <summary>Runs SQL on the admin connection: <c>@id</c> is the given id.</summary>
    private async Task ExecuteAsync(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    private async Task<long> CountAsync(string sql, Guid id) =>
        Convert.ToInt64(await ScalarAsync<object>(sql, id), System.Globalization.CultureInfo.InvariantCulture);

    private async Task<T> ScalarAsync<T>(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync(CancellationToken))!;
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
}
