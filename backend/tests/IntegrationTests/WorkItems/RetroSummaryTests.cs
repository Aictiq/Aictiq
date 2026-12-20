using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using static Aictiq.IntegrationTests.WorkItems.RetroSummaryScenario;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// A done retro's summary: when it is asked for (closing with a chat message; an action added or
/// removed afterwards, or the facilitator's "Update summary", without), what the request carries
/// (ids only) and what the summary says (no card's author, in any retro).
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroSummaryTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    /// <summary>Requests run as the RLS-bound app role.</summary>
    protected override bool AppRole => true;

    [Fact]
    public async Task closing_asks_once_for_a_summary_with_a_chat_message_and_the_request_carries_ids_only()
    {
        var s = await DiscussAsync(anonymous: false);
        Assert.Empty(await EventsAsync(Context, s.RetroId, CancellationToken));
        // An action while discussing is not a summary's business yet.
        await AddActionAsync(Client, Org, s.RetroId, new CreateRetroActionRequest(null, s.GroupId, "Fix the pipeline"), CancellationToken);
        Assert.Empty(await EventsAsync(Context, s.RetroId, CancellationToken));

        Assert.Null((await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{s.RetroId}", ApiTestContext.Json, CancellationToken))!.CompletedAt);
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);
        // The board says when, so the page knows whether the wiki summary is still on its way.
        Assert.NotNull((await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{s.RetroId}", ApiTestContext.Json, CancellationToken))!.CompletedAt);

        var (closed, payload) = Assert.Single(await EventsAsync(Context, s.RetroId, CancellationToken));
        Assert.True(closed.PostToChat);
        Assert.Equal((Organization.Id, Project.Id, s.RetroId, s.TeamId, s.SprintId, UserId),
            (closed.OrganizationId, closed.ProjectId, closed.RetroId, closed.TeamId, closed.SprintId, closed.ActorId));
        // Nothing a person wrote, and nobody but the facilitator.
        foreach (var text in new[] { s.Marker, GroupTitle, LoneCard, FacilitatorCard, "Fix the pipeline" })
            Assert.DoesNotContain(text, payload, StringComparison.Ordinal);
        AssertNotNamed(s.Alice, payload);
    }

    [Fact]
    public async Task an_action_added_or_removed_once_done_and_the_update_button_rewrite_the_page_without_a_chat_message()
    {
        var s = await DiscussAsync(anonymous: false);
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);

        var action = await AddActionAsync(Client, Org, s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "Stabilise deploys"), CancellationToken);
        (await Client.DeleteAsync($"{Org}/retros/{s.RetroId}/actions/{action.Id}", CancellationToken)).EnsureSuccessStatusCode();
        using var update = await Client.PostAsync($"{Org}/retros/{s.RetroId}/summary", null, CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, update.StatusCode);

        var events = await EventsAsync(Context, s.RetroId, CancellationToken);
        Assert.Equal([true, false, false, false], events.Select(x => x.Event.PostToChat));
        Assert.Equal(4, events.Select(x => x.Event.EventId).Distinct().Count());
    }

    [Fact]
    public async Task only_the_facilitator_updates_a_summary_and_only_once_the_retro_is_done()
    {
        var s = await DiscussAsync(anonymous: false);

        var early = await Client.PostAsync($"{Org}/retros/{s.RetroId}/summary", null, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Contains("retro-phase", await early.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);

        // Alice took part, but she is not the facilitator; a stranger does not see the retro.
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Alice.Client.PostAsync($"{Org}/retros/{s.RetroId}/summary", null, CancellationToken)).StatusCode);
        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"{Org}/retros/{s.RetroId}/summary", null, CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.PostAsync($"{Org}/retros/{Guid.NewGuid()}/summary", null, CancellationToken)).StatusCode);

        // Neither refusal asked for anything: only the close did.
        Assert.Single(await EventsAsync(Context, s.RetroId, CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_summary_lists_the_most_voted_topics_and_the_actions_and_names_no_card_author(bool anonymous)
    {
        var s = await DiscussAsync(anonymous);
        var action = await AddActionAsync(Client, Org, s.RetroId,
            new CreateRetroActionRequest(null, s.GroupId, "Fix the pipeline", AssigneeId: s.Alice.Id), CancellationToken);
        Assert.Null(await SummaryAsync(s.RetroId));
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);

        var summary = (await SummaryAsync(s.RetroId))!;
        var md = summary.Markdown;
        Assert.Equal((s.RetroId, Project.Id, s.TeamId), (summary.RetroId, summary.ProjectId, summary.TeamId));
        Assert.Equal($"p/{Project.Key}/teams/{s.TeamId}/retros/{s.RetroId}", summary.Path);
        Assert.Equal((3, 2, 1, 1), (summary.CardCount, summary.TopicCount, summary.ActionCount, summary.OpenActionCount));
        Assert.Null(summary.Mood);
        Assert.StartsWith($"Retro: {summary.SprintName} (", summary.Title, StringComparison.Ordinal);

        Assert.StartsWith($"# Retro: {summary.SprintName}\n", md, StringComparison.Ordinal);
        Assert.Contains($"- **Cards:** 3 cards{(anonymous ? ", anonymous" : "")}\n", md, StringComparison.Ordinal);
        Assert.Contains("## Sprint\n", md, StringComparison.Ordinal);
        Assert.Contains($"1. **{GroupTitle}** (Went well, group of 2 cards, 2 votes)\n", md, StringComparison.Ordinal);
        Assert.Contains($"   - {s.Marker}\n", md, StringComparison.Ordinal);
        Assert.Contains($"2. {LoneCard} (To improve, 1 vote)\n", md, StringComparison.Ordinal);
        Assert.Contains($"## Actions\n\n- {action.ItemKey} Fix the pipeline (", md, StringComparison.Ordinal);
        Assert.Contains($"[Open the retro](/o/work-items/{summary.Path})", md, StringComparison.Ordinal);
        // No card says who wrote it, not even in a named retro. Alice is named once, as the
        // action's owner: that is the item's assignee, which anyone in the project sees anyway.
        Assert.DoesNotContain("by ", md, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Alice.Id, md, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Alice.Email, md, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"owner Alice {s.Alice.LastName}", md, StringComparison.Ordinal);
        Assert.Equal(md.Split(s.Alice.LastName).Length, md.Split($"owner Alice {s.Alice.LastName}").Length);

        // A pure function of the retro: asked again, the same page.
        Assert.Equal(md, (await SummaryAsync(s.RetroId))!.Markdown);
    }

    [Fact]
    public async Task the_summary_shows_the_mood_only_as_the_retro_does()
    {
        var s = await RetroSummaryScenario.DiscussAsync(Context, Client, Org, Project.Key, Organization.Id, anonymous: false,
            new DateOnly(2041, 1, 1), CancellationToken, mood: true);
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);

        var summary = (await SummaryAsync(s.RetroId))!;
        Assert.Equal(new RetroSummaryMood(3, 4.0m), summary.Mood);
        Assert.Contains("- **Mood:** 4.0 of 5, from 3 people\n", summary.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task the_sprint_report_reads_as_before_after_its_builder_was_split_out()
    {
        var s = await DiscussAsync(anonymous: false);
        using var response = await Client.GetAsync($"{Org}/sprints/{s.SprintId}/report", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var report = (await response.Content.ReadFromJsonAsync<SprintReportView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(s.SprintId, report.SprintId);
        Assert.Equal(SprintState.Active, report.State);
        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Org}/sprints/{s.SprintId}/report", CancellationToken)).StatusCode);
        using var guest = (await JoinAsync(Context, Organization.Id, "Guest", CancellationToken, OrgRole.Guest)).Client;
        Assert.Equal(HttpStatusCode.OK, (await guest.GetAsync($"{Org}/sprints/{s.SprintId}/report", CancellationToken)).StatusCode);
    }

    private Task<RetroScenario> DiscussAsync(bool anonymous) =>
        RetroSummaryScenario.DiscussAsync(Context, Client, Org, Project.Key, Organization.Id, anonymous, new DateOnly(2040, 1, 1), CancellationToken);

    /// <summary>The summary as Workers read it: in the retro's tenant, for no person.</summary>
    private async Task<RetroSummary?> SummaryAsync(Guid retroId)
    {
        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        return await scope.ServiceProvider.GetRequiredService<IRetroSummarySource>().GetAsync(retroId, CancellationToken);
    }
}
