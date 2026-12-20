using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// Exporting a retro as Markdown or CSV. The file is the caller's own board on paper, so every
/// privacy rule of the board holds in it: no author in an anonymous retro (not even to the
/// author), no hidden card, no totals before Discuss. Assertions about what must not be there
/// are made on the raw file.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroExportTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";
    private const string Formula = "=HYPERLINK(\"http://evil.example\",\"x\")";

    /// <summary>Requests run as the RLS-bound app role.</summary>
    protected override bool AppRole => true;

    [Fact]
    public async Task csv_has_one_row_per_card_with_its_group_totals_rank_actions_and_author()
    {
        var s = await ScenarioAsync(anonymous: false, RetroPhase.Discuss);
        var action = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(null, s.GroupId, "Fix the pipeline", AssigneeId: s.Bob.Id));
        var fay = (await BoardAsync(Client, s.RetroId)).Columns[0].Cards.Single(x => x.Id == s.FayCardId).Author!.DisplayName;
        var alice = (await BoardAsync(Client, s.RetroId)).Columns[0].Cards.Single(x => x.Id == s.AliceCardId).Author!.DisplayName;

        using var response = await ExportAsync(s.Bob.Client, s.RetroId, "csv");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.StartsWith("retro-", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"'),
            StringComparison.Ordinal);
        Assert.EndsWith(".csv", response.Content.Headers.ContentDisposition?.FileNameStar, StringComparison.Ordinal);
        Assert.True(response.Headers.CacheControl?.NoStore, response.Headers.CacheControl?.ToString());
        // A byte order mark first, so a spreadsheet reads the file as UTF-8.
        var bytes = await response.Content.ReadAsByteArrayAsync(CancellationToken);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var csv = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        // Board order: the group where its first card (Alice's) is, then the card on its own.
        // The formula keeps its text and opens as text: a leading apostrophe, quotes doubled.
        Assert.Equal(string.Concat(new[]
        {
            "\"column\",\"group\",\"card\",\"card_votes\",\"group_votes\",\"rank\",\"card_actions\",\"group_actions\",\"author\"",
            $"\"Went well\",\"Build pipeline\",\"{s.AliceMarker}\",\"0\",\"2\",\"1\",\"\",\"{action.ItemKey}\",\"{alice}\"",
            $"\"Went well\",\"Build pipeline\",\"Fay's grouped card\",\"0\",\"2\",\"1\",\"\",\"{action.ItemKey}\",\"{fay}\"",
            $"\"To improve\",\"\",\"'=HYPERLINK(\"\"http://evil.example\"\",\"\"x\"\")\",\"1\",\"\",\"2\",\"\",\"\",\"{fay}\"",
        }.Select(row => row + "\r\n")), csv);
    }

    [Fact]
    public async Task markdown_lists_the_discussion_by_votes_with_actions_and_keeps_card_text_literal()
    {
        var s = await ScenarioAsync(anonymous: false, RetroPhase.Discuss);
        var action = await AddActionAsync(s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "Guard the [links]"));

        using var response = await ExportAsync(s.Bob.Client, s.RetroId, "md");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/markdown", response.Content.Headers.ContentType?.MediaType);
        Assert.EndsWith(".md", response.Content.Headers.ContentDisposition?.FileNameStar, StringComparison.Ordinal);
        var md = await response.Content.ReadAsStringAsync(CancellationToken);

        Assert.StartsWith("# Retro: Sprint 0101\n", md, StringComparison.Ordinal);
        Assert.Contains("- **Phase:** Discuss\n", md, StringComparison.Ordinal);
        Assert.Contains("- **Cards:** named\n", md, StringComparison.Ordinal);
        Assert.Contains("## Discussion, most votes first", md, StringComparison.Ordinal);
        Assert.Contains("1. **Build pipeline** (Went well, group of 2 cards, 2 votes)\n", md, StringComparison.Ordinal);
        Assert.Contains($"   - {s.AliceMarker} (by Alice ", md, StringComparison.Ordinal);
        Assert.Contains($"2. \\=HYPERLINK(\"http://evil.example\",\"x\") (To improve, 1 vote, by ", md, StringComparison.Ordinal);
        Assert.Contains($"   - Action: {action.ItemKey} Guard the \\[links\\] (", md, StringComparison.Ordinal);
        Assert.Contains($"## Actions\n\n- {action.ItemKey} Guard the \\[links\\] (", md, StringComparison.Ordinal);
        Assert.True(md.IndexOf("1. **Build", StringComparison.Ordinal) < md.IndexOf("2. \\=HYPERLINK", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("md")]
    public async Task an_anonymous_retro_s_export_names_nobody_not_even_to_the_author(string format)
    {
        var s = await ScenarioAsync(anonymous: true, RetroPhase.Discuss);
        await AddActionAsync(s.RetroId, new CreateRetroActionRequest(null, s.GroupId, "Fix the pipeline"));

        foreach (var client in new[] { s.Alice.Client, s.Bob.Client, Client })
        {
            var body = await BodyAsync(ExportAsync(client, s.RetroId, format));
            Assert.Contains(s.AliceMarker, body, StringComparison.Ordinal);
            AssertNoAlice(s, body);
            Assert.DoesNotContain("author", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("by ", body, StringComparison.Ordinal);
        }
        var csv = await BodyAsync(ExportAsync(s.Bob.Client, s.RetroId, "csv"));
        Assert.All(Rows(csv), row => Assert.Equal(8, row.Length));
    }

    [Fact]
    public async Task before_discuss_the_export_holds_only_what_the_board_shows_hidden_cards_and_totals_left_out()
    {
        // Writing with cards hidden: Bob's file has his own card and a count, never Alice's text.
        var s = await ScenarioAsync(anonymous: false, RetroPhase.Write);
        var bobCsv = await BodyAsync(ExportAsync(s.Bob.Client, s.RetroId, "csv"));
        var bobMd = await BodyAsync(ExportAsync(s.Bob.Client, s.RetroId, "md"));
        foreach (var body in new[] { bobCsv, bobMd }) Assert.DoesNotContain(s.AliceMarker, body, StringComparison.Ordinal);
        foreach (var body in new[] { bobCsv, bobMd }) AssertNoAlice(s, body);
        Assert.Equal("Bob's card", Assert.Single(Rows(bobCsv).Skip(1))[2]);
        Assert.Contains("## Board\n\n### Went well\n\n- Bob's card (by Bob ", bobMd, StringComparison.Ordinal);
        Assert.Contains(")\n\n2 more cards hidden until the cards are revealed.\n", bobMd, StringComparison.Ordinal);
        Assert.Contains("### To improve\n\n1 card hidden until the cards are revealed.\n", bobMd, StringComparison.Ordinal);
        Assert.Contains("### Actions\n\nNo cards.\n", bobMd, StringComparison.Ordinal);
        Assert.Contains("- **Phase:** Write\n", bobMd, StringComparison.Ordinal);
        Assert.DoesNotContain("\n## Actions\n", bobMd, StringComparison.Ordinal);

        // Voting: every card shows, but no total, rank or vote count reaches anyone's file.
        await MoveAsync(s.RetroId, RetroPhase.Group);
        await MoveAsync(s.RetroId, RetroPhase.Vote);
        (await s.Alice.Client.PutAsJsonAsync($"{Org}/retros/{s.RetroId}/votes", new SetRetroVoteRequest(s.LoneCardId, null, 2),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        foreach (var client in new[] { s.Alice.Client, s.Bob.Client, Client })
        {
            var csv = await BodyAsync(ExportAsync(client, s.RetroId, "csv"));
            var cards = Rows(csv).Skip(1).ToList();
            Assert.Equal(4, cards.Count);
            Assert.All(cards, cells => Assert.Equal(["", "", ""], cells[3..6]));
            var md = await BodyAsync(ExportAsync(client, s.RetroId, "md"));
            Assert.DoesNotContain(" vote)", md, StringComparison.Ordinal);
            Assert.DoesNotContain(" votes)", md, StringComparison.Ordinal);
            Assert.DoesNotContain("## Discussion", md, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task only_people_who_see_the_project_export_its_retros_and_the_format_is_checked()
    {
        var s = await ScenarioAsync(anonymous: false, RetroPhase.Discuss);

        // An organization Guest reads the retro, so exports it.
        using var guest = await JoinClientAsync(OrgRole.Guest);
        Assert.Equal(HttpStatusCode.OK, (await ExportAsync(guest, s.RetroId, "csv")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await guest.GetAsync($"{Org}/retros/{s.RetroId}/export", CancellationToken)).StatusCode);
        var unknown = await ExportAsync(guest, s.RetroId, "xlsx");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);

        // A private project's retro is not there for an organization Member who was not added,
        // nor for someone outside the organization; neither learns the format is wrong.
        (await Client.PostAsJsonAsync($"{Org}/projects",
            new CreateProjectRequest("Secret project", "SEC", null, ProjectVisibility.Private, null, null), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var secretTeam = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/SEC/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var secretSprint = await SprintAsync(secretTeam.Id, new DateOnly(2040, 3, 1));
        (await Client.PostAsync($"{Org}/sprints/{secretSprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var secret = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/sprints/{secretSprint.Id}/retro", new StartRetroRequest(),
            ApiTestContext.Json, CancellationToken)));
        Assert.Equal(HttpStatusCode.OK, (await ExportAsync(Client, secret.Id, "md")).StatusCode);
        using var outsider = await JoinClientAsync(OrgRole.Member);
        Assert.Equal(HttpStatusCode.NotFound, (await ExportAsync(outsider, secret.Id, "md")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ExportAsync(outsider, secret.Id, "xlsx")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ExportAsync(outsider, Guid.NewGuid(), "md")).StatusCode);
        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        Assert.Equal(HttpStatusCode.NotFound, (await ExportAsync(stranger, secret.Id, "csv")).StatusCode);
    }

    [Fact]
    public async Task a_card_with_a_line_break_is_one_row_and_no_cell_opens_as_a_formula()
    {
        var s = await ScenarioAsync(anonymous: false, RetroPhase.Write);
        string[] texts = ["line one\nline two", "+1 for pairing", "-2 points", "@SUM(A1:A2)"];
        var column = (await BoardAsync(s.Bob.Client, s.RetroId)).Columns[1].Id;
        foreach (var text in texts) await AddCardAsync(s.Bob.Client, s.RetroId, column, text);

        var rows = Rows(await BodyAsync(ExportAsync(s.Bob.Client, s.RetroId, "csv")));
        Assert.Equal(6, rows.Count);
        Assert.All(rows, row => Assert.Equal(9, row.Length));
        Assert.Equal(["Bob's card", "line one\nline two", "'+1 for pairing", "'-2 points", "'@SUM(A1:A2)"], rows.Skip(1).Select(x => x[2]));

        var md = await BodyAsync(ExportAsync(s.Bob.Client, s.RetroId, "md"));
        Assert.Contains("- line one\\\n  line two (by Bob ", md, StringComparison.Ordinal);
        Assert.Contains("- \\+1 for pairing (by Bob ", md, StringComparison.Ordinal);
        Assert.Contains("- \\-2 points (by Bob ", md, StringComparison.Ordinal);
    }

    [Fact]
    public async Task the_file_is_named_after_the_sprint_in_any_script_with_nothing_that_breaks_the_header()
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var startsOn = new DateOnly(2040, 1, 1);
        var sprint = Parse<SprintView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/teams/{team.Id}/sprints",
            new CreateSprintRequest("Sprint \"Ćevapi\";\r\nŽ/1", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken)));
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var retro = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(),
            ApiTestContext.Json, CancellationToken)));

        foreach (var format in new[] { "csv", "md" })
        {
            using var response = await ExportAsync(Client, retro.Id, format);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var disposition = response.Content.Headers.ContentDisposition!;
            Assert.Equal($"retro-{Project.Key}-sprint-ćevapi-ž-1.{format}", disposition.FileNameStar);
            Assert.DoesNotContain('\n', disposition.ToString());
            Assert.DoesNotContain('\r', disposition.ToString());
            Assert.DoesNotContain(';', disposition.FileName ?? "");
            Assert.DoesNotContain('/', disposition.FileName ?? "");
        }

        // The line break in the name becomes a space where one line is all there is.
        var md = await BodyAsync(ExportAsync(Client, retro.Id, "md"));
        Assert.StartsWith("# Retro: Sprint \"Ćevapi\"; Ž/1\n\n", md, StringComparison.Ordinal);
        Assert.Contains("- **Sprint:** Sprint \"Ćevapi\"; Ž/1\n", md, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("# Not a heading", "\\# Not a heading")]
    [InlineData("[click](http://evil.example)", "\\[click\\](http://evil.example)")]
    [InlineData("<script>alert(1)</script>", "\\<script\\>alert(1)\\</script\\>")]
    [InlineData("**bold** _it_ `code` ~strike~ a|b &amp;", "\\*\\*bold\\*\\* \\_it\\_ \\`code\\` \\~strike\\~ a\\|b \\&amp;")]
    [InlineData("- not a list", "\\- not a list")]
    [InlineData("+ not a list", "\\+ not a list")]
    [InlineData("1. not a list", "1\\. not a list")]
    [InlineData("12) not a list", "12\\) not a list")]
    [InlineData("> not a quote", "\\> not a quote")]
    [InlineData("=== not an underline", "\\=\\=\\= not an underline")]
    [InlineData("costs $5, not $10", "costs \\$5, not \\$10")]
    [InlineData("x^2^ and a footnote[^1]", "x\\^2\\^ and a footnote\\[\\^1\\]")]
    [InlineData("++inserted++ ==marked== but a+b=c", "\\+\\+inserted\\+\\+ \\=\\=marked\\=\\= but a+b=c")]
    [InlineData("::: not a container", "\\::: not a container")]
    [InlineData(": not a definition, but a:b stays", "\\: not a definition, but a:b stays")]
    [InlineData("see https://example.com/?a=b+c", "see https://example.com/?a=b+c")]
    [InlineData("back\\slash", "back\\\\slash")]
    [InlineData("first\n\n  - second\r\n", "first\\\n  \\- second")]
    [InlineData("plain words, 3.5 and well-known", "plain words, 3.5 and well-known")]
    public void markdown_escaping_keeps_what_people_wrote_as_text(string text, string expected) =>
        Assert.Equal(expected, RetroMarkdown.Escape(text, indent: 2));

    // ---- the scenario ----

    private sealed record Person(string Id, string Email, string LastName, HttpClient Client);

    private sealed record Scenario(Guid RetroId, Guid AliceCardId, Guid FayCardId, Guid LoneCardId, Guid GroupId, string AliceMarker,
        Person Alice, Person Bob);

    /// <summary>
    /// Fay starts a retro (anonymous if asked) on the default team's sprint. In Write, Alice
    /// writes a card in the first column and Fay one beside it and a formula on its own in the
    /// second; Bob writes one in the first. Stopped at Write, that is the scenario. Otherwise
    /// Fay groups her card with Alice's as "Build pipeline" (Bob's stays on its own), Alice puts
    /// 2 votes on the group, Bob 1 on the formula, and the retro moves on to <paramref name="phase"/>.
    /// </summary>
    private async Task<Scenario> ScenarioAsync(bool anonymous, RetroPhase phase)
    {
        var team = (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);
        var sprint = await SprintAsync(team.Id, new DateOnly(2040, 1, 1));
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        var retro = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest(), ApiTestContext.Json, CancellationToken)));
        if (anonymous)
            retro = Parse<RetroBoardView>(await BodyAsync(Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}",
                new UpdateRetroSettingsRequest(true, null, null, null, retro.Version), ApiTestContext.Json, CancellationToken)));
        await MoveAsync(retro.Id, RetroPhase.Write);

        var alice = await JoinAsync("Alice");
        var bob = await JoinAsync("Bob");
        var marker = $"alice-point-{Guid.NewGuid():N}";
        var aliceCard = await AddCardAsync(alice.Client, retro.Id, retro.Columns[0].Id, marker);
        var fayCard = await AddCardAsync(Client, retro.Id, retro.Columns[0].Id, "Fay's grouped card");
        var loneCard = await AddCardAsync(Client, retro.Id, retro.Columns[1].Id, Formula);
        if (phase == RetroPhase.Write)
        {
            await AddCardAsync(bob.Client, retro.Id, retro.Columns[0].Id, "Bob's card");
            return new Scenario(retro.Id, aliceCard, fayCard, loneCard, Guid.Empty, marker, alice, bob);
        }

        await MoveAsync(retro.Id, RetroPhase.Group);
        var grouped = Parse<RetroBoardView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retro.Id}/cards/{fayCard}/group",
            new GroupRetroCardRequest(aliceCard, null, null), ApiTestContext.Json, CancellationToken)));
        var group = Assert.Single(grouped.Groups);
        await BodyAsync(Client.PatchAsJsonAsync($"{Org}/retros/{retro.Id}/groups/{group.Id}", new RenameRetroGroupRequest("Build pipeline", group.Version),
            ApiTestContext.Json, CancellationToken));
        await MoveAsync(retro.Id, RetroPhase.Vote);
        await BodyAsync(alice.Client.PutAsJsonAsync($"{Org}/retros/{retro.Id}/votes", new SetRetroVoteRequest(null, group.Id, 2), ApiTestContext.Json, CancellationToken));
        await BodyAsync(bob.Client.PutAsJsonAsync($"{Org}/retros/{retro.Id}/votes", new SetRetroVoteRequest(loneCard, null, 1), ApiTestContext.Json, CancellationToken));
        for (var next = RetroPhase.Discuss; next <= phase; next++) await MoveAsync(retro.Id, next);
        return new Scenario(retro.Id, aliceCard, fayCard, loneCard, group.Id, marker, alice, bob);
    }

    private static void AssertNoAlice(Scenario s, string body)
    {
        Assert.DoesNotContain(s.Alice.Id, body, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Alice.LastName, body, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Alice.Email, body, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The file's records, each its cells unquoted, read as RFC 4180 says: a quoted cell may
    /// hold commas, doubled quotes and line breaks, and only a line break outside quotes ends
    /// a record.
    /// </summary>
    private static List<string[]> Rows(string csv)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < csv.Length && csv[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
            {
                row.Add(cell.ToString()); cell.Clear();
                rows.Add([.. row]); row.Clear();
                i++;
            }
            else cell.Append(c);
        }
        Assert.False(quoted, "The file ends inside a quoted cell.");
        Assert.True(cell.Length == 0 && row.Count == 0, "The last record has no line break.");
        return rows;
    }

    private Task<HttpResponseMessage> ExportAsync(HttpClient client, Guid retroId, string format) =>
        client.GetAsync($"{Org}/retros/{retroId}/export?format={format}", CancellationToken);

    private async Task<RetroActionView> AddActionAsync(Guid retroId, CreateRetroActionRequest request)
    {
        using var response = await Client.PostAsJsonAsync($"{Org}/retros/{retroId}/actions", request, ApiTestContext.Json, CancellationToken);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode} {body}");
        return Parse<RetroActionView>(body);
    }

    private async Task<Guid> AddCardAsync(HttpClient client, Guid retroId, Guid columnId, string text)
    {
        var board = Parse<RetroBoardView>(await BodyAsync(client.PostAsJsonAsync($"{Org}/retros/{retroId}/cards", new AddRetroCardRequest(columnId, text),
            ApiTestContext.Json, CancellationToken)));
        return board.Columns.Single(x => x.Id == columnId).Cards.Single(x => x.Mine && x.Text == text).Id;
    }

    private async Task MoveAsync(Guid retroId, RetroPhase phase)
    {
        var current = await BoardAsync(Client, retroId);
        await BodyAsync(Client.PostAsJsonAsync($"{Org}/retros/{retroId}/phase", new MoveRetroPhaseRequest(phase, current.Version), ApiTestContext.Json, CancellationToken));
    }

    private async Task<RetroBoardView> BoardAsync(HttpClient client, Guid retroId) =>
        (await client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retroId}", ApiTestContext.Json, CancellationToken))!;

    private async Task<SprintView> SprintAsync(Guid teamId, DateOnly startsOn) =>
        Parse<SprintView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest($"Sprint {startsOn:MMdd}", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken)));

    private async Task<Person> JoinAsync(string firstName)
    {
        var lastName = $"Q{Guid.NewGuid():N}"[..17];
        var email = $"retro-export-{firstName}-{Guid.NewGuid():N}@test.local".ToLowerInvariant();
        var auth = await Context.RegisterAsync(email, firstName, lastName);
        await AddMemberAsync(auth.User.Id, OrgRole.Member);
        return new Person(auth.User.Id, email, lastName, Context.ClientFor(auth));
    }

    private async Task<HttpClient> JoinClientAsync(OrgRole role)
    {
        var auth = await Context.RegisterAsync($"retro-export-{role}-{Guid.NewGuid():N}@test.local".ToLowerInvariant());
        await AddMemberAsync(auth.User.Id, role);
        return Context.ClientFor(auth);
    }

    private async Task AddMemberAsync(string userId, OrgRole role)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory) VALUES (@org, @user, @role, now(), false)", connection);
        command.Parameters.AddWithValue("org", Organization.Id);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("role", (short)role);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    private async Task<string> BodyAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {body}");
        return body;
    }

    private static T Parse<T>(string body) => JsonSerializer.Deserialize<T>(body, ApiTestContext.Json)!;
}
