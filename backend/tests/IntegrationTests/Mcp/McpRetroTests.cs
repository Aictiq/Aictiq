using System.Net.Http.Json;
using System.Text.Json;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Mcp;

namespace Aictiq.IntegrationTests.Mcp;

/// <summary>
/// Retros over MCP. Ada (the token's owner) starts and runs the retro; Grace writes a card
/// carrying a marker. What the agent may know about Grace's card is asserted on the raw tool
/// text, so no field of the answer can carry her id, name or email unnoticed.
/// </summary>
public sealed partial class McpTests
{
    [Fact]
    public async Task an_agent_reads_an_anonymous_retro_without_anyone_named_on_a_card()
    {
        var project = await CreateProjectAsync("RTA");
        var retro = await RetroInWriteAsync(project, anonymous: true);
        var marker = $"card-secret-{Guid.NewGuid():N}";
        await AddCardAsRestAsync(_colleague, retro.Id, retro.Columns[0], marker);
        await using var client = await ConnectAsync();

        // Writing, with cards hidden: Grace's card is a count, and the agent may add its own.
        var writing = Text(await CallAsync(client, "get_retro", new() { ["id"] = retro.Id }));
        AssertNothingOfGrace(writing, marker);
        var board = JsonDocument.Parse(writing).RootElement;
        Assert.Equal(McpContentBoundary.Begin, board.GetProperty("contentStart").GetString());
        Assert.True(board.GetProperty("canAddCards").GetBoolean());
        var first = board.GetProperty("columns")[0];
        Assert.Equal(1, first.GetProperty("cardCount").GetInt32());
        Assert.Equal(0, first.GetProperty("cards").GetArrayLength());

        var columnName = board.GetProperty("columns")[1].GetProperty("name").GetString()!;
        var added = Text(await CallAsync(client, "add_retro_card", new()
        {
            ["id"] = retro.Id, ["column"] = columnName.ToUpperInvariant(), ["text"] = "Pairing helped",
        }));
        Assert.Contains("Pairing helped", added, StringComparison.Ordinal);
        AssertNothingOfGrace(added, marker);
        // Not even that the caller wrote it: an anonymous retro names nobody, and the agent
        // gets no "mine" either.
        Assert.DoesNotContain(_ownerId, added, StringComparison.Ordinal);
        Assert.DoesNotContain("\"mine\"", added, StringComparison.Ordinal);

        // From grouping on every card shows, still without an author; by sprint as by id.
        await MoveRetroAsync(retro.Id, RetroPhase.Group);
        var grouped = Text(await CallAsync(client, "get_retro", new() { ["sprint"] = retro.SprintId }));
        Assert.Contains(marker, grouped, StringComparison.Ordinal);
        AssertNoAuthorOfGrace(grouped);
        Assert.DoesNotContain(_ownerId, grouped, StringComparison.Ordinal);
        Assert.Equal(retro.Id, JsonDocument.Parse(grouped).RootElement.GetProperty("id").GetGuid());

        // Discuss: totals and the ranking, with the card's text and still no author.
        await MoveRetroAsync(retro.Id, RetroPhase.Discuss);
        var discussing = Text(await CallAsync(client, "get_retro", new() { ["id"] = retro.Id }));
        AssertNoAuthorOfGrace(discussing);
        Assert.DoesNotContain(_ownerId, discussing, StringComparison.Ordinal);
        var ranking = JsonDocument.Parse(discussing).RootElement.GetProperty("ranking");
        Assert.Equal(2, ranking.GetArrayLength());
        Assert.Contains(ranking.EnumerateArray(), x => x.GetProperty("text").GetString() == marker);
        var gracesCard = JsonDocument.Parse(discussing).RootElement.GetProperty("columns")[0].GetProperty("cards")[0];
        Assert.Equal(marker, gracesCard.GetProperty("text").GetString());

        // Its action is an item the agent can work on.
        var action = await _owner.PostAsJsonAsync($"/api/v1/orgs/mcp-org/retros/{retro.Id}/actions",
            new { cardId = gracesCard.GetProperty("id").GetGuid(), title = "Pair on the next spike" }, ApiTestContext.Json, TestContext.Current.CancellationToken);
        Assert.True(action.IsSuccessStatusCode, await action.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var actions = Text(await CallAsync(client, "list_retro_actions", new() { ["id"] = retro.Id }));
        AssertNothingOfGrace(actions, marker);
        var listed = JsonDocument.Parse(actions).RootElement;
        Assert.Equal(McpContentBoundary.End, listed.GetProperty("contentEnd").GetString());
        var only = Assert.Single(listed.GetProperty("actions").EnumerateArray());
        Assert.Equal("Pair on the next spike", only.GetProperty("title").GetString());
        var key = only.GetProperty("key").GetString()!;

        var item = await GetItemAsync(key);
        var closed = await CallAsync(client, "transition_item", new() { ["key"] = key, ["version"] = item.Version, ["toState"] = "Closed" });
        Assert.NotEqual(true, closed.IsError);
        Assert.Contains("\"Closed\"", Text(await CallAsync(client, "list_retro_actions", new() { ["id"] = retro.Id })), StringComparison.Ordinal);
        Assert.Equal(0, Json(await CallAsync(client, "list_retro_actions", new() { ["id"] = retro.Id, ["openOnly"] = true }))
            .GetProperty("actions").GetArrayLength());
        Assert.Single(Json(await CallAsync(client, "list_retro_actions", new() { ["id"] = retro.Id })).GetProperty("actions").EnumerateArray());
    }

    [Fact]
    public async Task an_agent_sees_who_wrote_a_card_only_when_the_retro_names_authors()
    {
        var project = await CreateProjectAsync("RTN");
        var retro = await RetroInWriteAsync(project, anonymous: false);
        var marker = $"card-named-{Guid.NewGuid():N}";
        await AddCardAsRestAsync(_colleague, retro.Id, retro.Columns[0], marker);
        await using var client = await ConnectAsync();

        // Hidden while writing, named or not.
        AssertNothingOfGrace(Text(await CallAsync(client, "get_retro", new() { ["id"] = retro.Id })), marker);

        await MoveRetroAsync(retro.Id, RetroPhase.Group);
        var card = Json(await CallAsync(client, "get_retro", new() { ["id"] = retro.Id })).GetProperty("columns")[0].GetProperty("cards")[0];
        Assert.Equal(marker, card.GetProperty("text").GetString());
        // The check the anonymous test relies on would have found her here.
        Assert.Equal(_colleagueId, card.GetProperty("authorId").GetString());
        Assert.Equal("Grace Hopper", card.GetProperty("author").GetString());
    }

    [Fact]
    public async Task an_agent_adds_cards_only_in_the_write_phase_and_only_with_the_write_scope()
    {
        var project = await CreateProjectAsync("RTW");
        var retro = await RetroStartedAsync(project, anonymous: false);
        await using var client = await ConnectAsync();
        Dictionary<string, object?> Card(string text) => new() { ["id"] = retro.Id, ["column"] = retro.Columns[0].ToString(), ["text"] = text };

        var early = await CallAsync(client, "add_retro_card", Card("Too early"));
        Assert.NotEqual(true, early.IsError);
        Assert.Contains("conflict", Text(early), StringComparison.Ordinal);
        Assert.Contains("Write phase", Text(early), StringComparison.Ordinal);

        await MoveRetroAsync(retro.Id, RetroPhase.Write);
        await using (var reader = await ConnectAsync(await CreateTokenAsync([Scopes.Mcp, Scopes.Read])))
        {
            var readOnly = await CallAsync(reader, "add_retro_card", Card("Read-only token"));
            Assert.True(readOnly.IsError);
            Assert.Contains("requires the 'write'", Text(readOnly), StringComparison.Ordinal);
            // Reading is what that token is for.
            Assert.NotEqual(true, (await CallAsync(reader, "get_retro", new() { ["id"] = retro.Id })).IsError);
        }
        var unknown = await CallAsync(client, "add_retro_card", new() { ["id"] = retro.Id, ["column"] = "No such column", ["text"] = "Lost" });
        Assert.True(unknown.IsError);
        Assert.Contains("one of this retro's columns", Text(unknown), StringComparison.Ordinal);
        var blank = await CallAsync(client, "add_retro_card", Card("   "));
        Assert.True(blank.IsError);

        var written = Json(await CallAsync(client, "add_retro_card", Card("Written in time")));
        Assert.Equal("Written in time", written.GetProperty("columns")[0].GetProperty("cards")[0].GetProperty("text").GetString());

        await MoveRetroAsync(retro.Id, RetroPhase.Group);
        Assert.Contains("Write phase", Text(await CallAsync(client, "add_retro_card", Card("Too late"))), StringComparison.Ordinal);
        await MoveRetroAsync(retro.Id, RetroPhase.Done);
        Assert.Contains("is done", Text(await CallAsync(client, "add_retro_card", Card("Far too late"))), StringComparison.Ordinal);
        Assert.Equal(1, await CardCountAsync(retro.Id));

        // Nothing to find answers in words; asking for neither or both is an error.
        Assert.Contains("not found or no access", Text(await CallAsync(client, "get_retro", new() { ["id"] = Guid.NewGuid() })), StringComparison.Ordinal);
        Assert.Contains("has no retro", Text(await CallAsync(client, "get_retro", new() { ["sprint"] = Guid.NewGuid() })), StringComparison.Ordinal);
        Assert.True((await CallAsync(client, "get_retro", [])).IsError);
        Assert.True((await CallAsync(client, "get_retro", new() { ["id"] = retro.Id, ["sprint"] = retro.SprintId })).IsError);
        Assert.Contains("not found or no access", Text(await CallAsync(client, "add_retro_card",
            new() { ["id"] = Guid.NewGuid(), ["column"] = "Anything", ["text"] = "Nowhere" })), StringComparison.Ordinal);
    }

    private sealed record McpRetro(Guid Id, Guid SprintId, Guid[] Columns);

    /// <summary>Ada starts a retro on a started sprint of the project's default team, hiding cards while writing.</summary>
    private async Task<McpRetro> RetroStartedAsync(ProjectView project, bool anonymous)
    {
        var ct = TestContext.Current.CancellationToken;
        var team = (await _owner.GetFromJsonAsync<List<TeamView>>($"/api/v1/orgs/mcp-org/projects/{project.Key}/teams/", ApiTestContext.Json, ct))!
            .Single(x => x.IsDefault);
        var startsOn = new DateOnly(2040, 1, 2);
        var created = await _owner.PostAsJsonAsync($"/api/v1/orgs/mcp-org/teams/{team.Id}/sprints",
            new { name = "Retro sprint", startsOn, endsOn = startsOn.AddDays(14) }, ApiTestContext.Json, ct);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(ct));
        var sprintId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetGuid();
        (await _owner.PostAsync($"/api/v1/orgs/mcp-org/sprints/{sprintId}/start", null, ct)).EnsureSuccessStatusCode();

        var started = await _owner.PostAsJsonAsync($"/api/v1/orgs/mcp-org/sprints/{sprintId}/retro", new { }, ApiTestContext.Json, ct);
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync(ct));
        var board = JsonDocument.Parse(await started.Content.ReadAsStringAsync(ct)).RootElement;
        var retroId = board.GetProperty("id").GetGuid();
        var settings = await _owner.PatchAsJsonAsync($"/api/v1/orgs/mcp-org/retros/{retroId}",
            new { isAnonymous = anonymous, hideCardsWhileWriting = true, version = board.GetProperty("version").GetUInt32() }, ApiTestContext.Json, ct);
        Assert.True(settings.IsSuccessStatusCode, await settings.Content.ReadAsStringAsync(ct));
        return new McpRetro(retroId, sprintId, [.. board.GetProperty("columns").EnumerateArray().Select(x => x.GetProperty("id").GetGuid())]);
    }

    private async Task<McpRetro> RetroInWriteAsync(ProjectView project, bool anonymous)
    {
        var retro = await RetroStartedAsync(project, anonymous);
        await MoveRetroAsync(retro.Id, RetroPhase.Write);
        return retro;
    }

    private async Task MoveRetroAsync(Guid retroId, RetroPhase phase)
    {
        var ct = TestContext.Current.CancellationToken;
        var current = JsonDocument.Parse(await _owner.GetStringAsync($"/api/v1/orgs/mcp-org/retros/{retroId}", ct)).RootElement;
        var moved = await _owner.PostAsJsonAsync($"/api/v1/orgs/mcp-org/retros/{retroId}/phase",
            new { phase, version = current.GetProperty("version").GetUInt32() }, ApiTestContext.Json, ct);
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync(ct));
    }

    private static async Task AddCardAsRestAsync(HttpClient client, Guid retroId, Guid columnId, string text)
    {
        var ct = TestContext.Current.CancellationToken;
        var response = await client.PostAsJsonAsync($"/api/v1/orgs/mcp-org/retros/{retroId}/cards", new { columnId, text }, ApiTestContext.Json, ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<long> CardCountAsync(Guid retroId) =>
        (long)(await ScalarAsync($"SELECT count(*) FROM work.retro_cards WHERE retro_id = '{retroId}'"))!;

    private void AssertNothingOfGrace(string text, string marker)
    {
        Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
        AssertNoAuthorOfGrace(text);
    }

    private void AssertNoAuthorOfGrace(string text)
    {
        Assert.DoesNotContain(_colleagueId, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Grace", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hopper", text, StringComparison.Ordinal);
        Assert.DoesNotContain("grace@", text, StringComparison.OrdinalIgnoreCase);
    }
}
