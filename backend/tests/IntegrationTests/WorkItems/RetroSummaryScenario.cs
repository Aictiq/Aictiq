using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Domain;
using Aictiq.SharedKernel.Events;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>Someone who joined the organization for a test, with the details a leak would show.</summary>
public sealed record RetroPerson(string Id, string Email, string LastName, HttpClient Client);

/// <summary>A retro run to Discuss by <see cref="RetroSummaryScenario.DiscussAsync"/>.</summary>
/// <param name="Marker">The text of Alice's card: unique, so a page or message that holds it holds her card.</param>
public sealed record RetroScenario(Guid RetroId, Guid TeamId, Guid SprintId, Guid GroupId, Guid LoneCardId, string Marker, RetroPerson Alice);

/// <summary>
/// The retro the summary tests share. The facilitator (the client given) starts a retro on the
/// project's default team; in Write, Alice writes <see cref="RetroScenario.Marker"/> and the
/// facilitator a card beside it and one on its own in the second column. They group the first
/// two as <see cref="GroupTitle"/>, Alice puts 2 votes on the group and the facilitator 1 on the
/// lone card, and the retro moves on to Discuss. With a mood check, three people score 4, 5 and 3
/// while writing.
/// </summary>
public static class RetroSummaryScenario
{
    public const string GroupTitle = "Build pipeline";
    public const string LoneCard = "Flaky deploys";
    public const string FacilitatorCard = "Facilitator's grouped card";

    public static async Task<RetroScenario> DiscussAsync(ApiTestContext context, HttpClient facilitator, string org, string projectKey,
        Guid organizationId, bool anonymous, DateOnly startsOn, CancellationToken ct, bool mood = false)
    {
        var team = (await facilitator.GetFromJsonAsync<List<TeamView>>($"{org}/projects/{projectKey}/teams/", ApiTestContext.Json, ct))!.Single(x => x.IsDefault);
        var sprint = Parse<SprintView>(await BodyAsync(facilitator.PostAsJsonAsync($"{org}/teams/{team.Id}/sprints",
            new CreateSprintRequest($"Sprint {startsOn:MMdd}", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, ct), ct));
        (await facilitator.PostAsync($"{org}/sprints/{sprint.Id}/start", null, ct)).EnsureSuccessStatusCode();
        var retro = Parse<RetroBoardView>(await BodyAsync(facilitator.PostAsJsonAsync($"{org}/sprints/{sprint.Id}/retro", new StartRetroRequest(),
            ApiTestContext.Json, ct), ct));
        if (anonymous || mood)
            retro = Parse<RetroBoardView>(await BodyAsync(facilitator.PatchAsJsonAsync($"{org}/retros/{retro.Id}",
                new UpdateRetroSettingsRequest(anonymous, null, null, null, retro.Version, MoodCheck: mood), ApiTestContext.Json, ct), ct));
        await MoveAsync(facilitator, org, retro.Id, RetroPhase.Write, ct);

        var alice = await JoinAsync(context, organizationId, "Alice", ct);
        if (mood)
        {
            // Three scores, the fewest whose result shows: 4, 5 and 3 average 4.0.
            var bob = await JoinAsync(context, organizationId, "Bob", ct);
            foreach (var (client, score) in new[] { (facilitator, 4), (alice.Client, 5), (bob.Client, 3) })
                await BodyAsync(client.PutAsJsonAsync($"{org}/retros/{retro.Id}/mood", new SetRetroMoodRequest(score), ApiTestContext.Json, ct), ct);
        }
        var marker = $"alice-point-{Guid.NewGuid():N}";
        var aliceCard = await AddCardAsync(alice.Client, org, retro.Id, retro.Columns[0].Id, marker, ct);
        var ownCard = await AddCardAsync(facilitator, org, retro.Id, retro.Columns[0].Id, FacilitatorCard, ct);
        var loneCard = await AddCardAsync(facilitator, org, retro.Id, retro.Columns[1].Id, LoneCard, ct);

        await MoveAsync(facilitator, org, retro.Id, RetroPhase.Group, ct);
        var grouped = Parse<RetroBoardView>(await BodyAsync(facilitator.PostAsJsonAsync($"{org}/retros/{retro.Id}/cards/{ownCard}/group",
            new GroupRetroCardRequest(aliceCard, null, null), ApiTestContext.Json, ct), ct));
        var group = Assert.Single(grouped.Groups);
        await BodyAsync(facilitator.PatchAsJsonAsync($"{org}/retros/{retro.Id}/groups/{group.Id}", new RenameRetroGroupRequest(GroupTitle, group.Version),
            ApiTestContext.Json, ct), ct);
        await MoveAsync(facilitator, org, retro.Id, RetroPhase.Vote, ct);
        await BodyAsync(alice.Client.PutAsJsonAsync($"{org}/retros/{retro.Id}/votes", new SetRetroVoteRequest(null, group.Id, 2), ApiTestContext.Json, ct), ct);
        await BodyAsync(facilitator.PutAsJsonAsync($"{org}/retros/{retro.Id}/votes", new SetRetroVoteRequest(loneCard, null, 1), ApiTestContext.Json, ct), ct);
        await MoveAsync(facilitator, org, retro.Id, RetroPhase.Discuss, ct);
        return new RetroScenario(retro.Id, team.Id, sprint.Id, group.Id, loneCard, marker, alice);
    }

    /// <summary>Completes the scenario's sprint, so the team can start another: a team runs one sprint at a time.</summary>
    public static async Task CompleteSprintAsync(HttpClient client, string org, Guid sprintId, CancellationToken ct) =>
        await BodyAsync(client.PostAsJsonAsync($"{org}/sprints/{sprintId}/complete", new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true),
            ApiTestContext.Json, ct), ct);

    public static async Task<HttpResponseMessage> MoveAsync(HttpClient client, string org, Guid retroId, RetroPhase phase, CancellationToken ct)
    {
        var current = (await client.GetFromJsonAsync<RetroBoardView>($"{org}/retros/{retroId}", ApiTestContext.Json, ct))!;
        var response = await client.PostAsJsonAsync($"{org}/retros/{retroId}/phase", new MoveRetroPhaseRequest(phase, current.Version), ApiTestContext.Json, ct);
        Assert.True(response.IsSuccessStatusCode, $"{phase}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}");
        return response;
    }

    public static async Task<RetroActionView> AddActionAsync(HttpClient client, string org, Guid retroId, CreateRetroActionRequest request, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync($"{org}/retros/{retroId}/actions", request, ApiTestContext.Json, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode} {body}");
        return Parse<RetroActionView>(body);
    }

    /// <summary>The retro's summary requests in the outbox, oldest first, with each raw payload.</summary>
    public static async Task<List<(RetroSummaryRequested Event, string Payload)>> EventsAsync(ApiTestContext context, Guid retroId, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(context.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT payload::text FROM shared.outbox_messages
            WHERE type = @type AND payload::text LIKE @retro ORDER BY occurred_at, id
            """, connection);
        command.Parameters.AddWithValue("type", typeof(RetroSummaryRequested).FullName!);
        command.Parameters.AddWithValue("retro", $"%{retroId}%");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var events = new List<(RetroSummaryRequested, string)>();
        while (await reader.ReadAsync(ct))
        {
            var payload = reader.GetString(0);
            events.Add((JsonSerializer.Deserialize<RetroSummaryRequested>(payload)!, payload));
        }
        return events;
    }

    /// <summary>Runs one handler on the event in a scope of its own, as the outbox processor would.</summary>
    public static async Task HandleAsync<THandler>(ApiTestContext context, RetroSummaryRequested domainEvent, CancellationToken ct)
        where THandler : IDomainEventHandler<RetroSummaryRequested>
    {
        await using var scope = context.Factory.Services.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<THandler>(scope.ServiceProvider).HandleAsync(domainEvent, ct);
    }

    public static async Task<RetroPerson> JoinAsync(ApiTestContext context, Guid organizationId, string firstName, CancellationToken ct,
        OrgRole role = OrgRole.Member)
    {
        var lastName = $"Q{Guid.NewGuid():N}"[..17];
        var email = $"retro-summary-{firstName}-{Guid.NewGuid():N}@test.local".ToLowerInvariant();
        var auth = await context.RegisterAsync(email, firstName, lastName);
        await using var connection = new NpgsqlConnection(context.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory) VALUES (@org, @user, @role, now(), false)", connection);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("user", auth.User.Id);
        command.Parameters.AddWithValue("role", (short)role);
        await command.ExecuteNonQueryAsync(ct);
        return new RetroPerson(auth.User.Id, email, lastName, context.ClientFor(auth));
    }

    /// <summary>Nothing in <paramref name="text"/> says the person wrote anything: not their id, name or email.</summary>
    public static void AssertNotNamed(RetroPerson person, string text)
    {
        Assert.DoesNotContain(person.Id, text, StringComparison.Ordinal);
        Assert.DoesNotContain(person.LastName, text, StringComparison.Ordinal);
        Assert.DoesNotContain(person.Email, text, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<string> BodyAsync(Task<HttpResponseMessage> request, CancellationToken ct)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {body}");
        return body;
    }

    public static T Parse<T>(string body) => JsonSerializer.Deserialize<T>(body, ApiTestContext.Json)!;

    private static async Task<Guid> AddCardAsync(HttpClient client, string org, Guid retroId, Guid columnId, string text, CancellationToken ct)
    {
        var board = Parse<RetroBoardView>(await BodyAsync(client.PostAsJsonAsync($"{org}/retros/{retroId}/cards", new AddRetroCardRequest(columnId, text),
            ApiTestContext.Json, ct), ct));
        return board.Columns.Single(x => x.Id == columnId).Cards.Single(x => x.Mine && x.Text == text).Id;
    }
}
