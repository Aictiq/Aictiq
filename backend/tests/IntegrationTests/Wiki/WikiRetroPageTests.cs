using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.IntegrationTests.WorkItems;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.Wiki;
using Aictiq.Modules.Wiki.Endpoints;
using Aictiq.Modules.Wiki.Events;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Aictiq.IntegrationTests.WorkItems.RetroSummaryScenario;

namespace Aictiq.IntegrationTests.Wiki;

/// <summary>
/// A done retro's page in the project's Retros section: one per retro, rewritten (never
/// duplicated) when the retro changes after closing, untouched by a replay, and naming no
/// card's author. The handler runs here as the outbox processor would run it in Workers.
/// </summary>
[Trait("Category", "Wiki")]
public sealed class WikiRetroPageTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    /// <summary>Requests and the handler run as the RLS-bound app role.</summary>
    protected override bool AppRole => true;

    [Fact]
    public async Task closing_publishes_one_page_under_the_retros_section_and_a_replay_adds_nothing()
    {
        var s = await ScenarioAsync(anonymous: false, new DateOnly(2040, 1, 1));
        var action = await AddActionAsync(Client, Org, s.RetroId, new CreateRetroActionRequest(null, s.GroupId, "Fix the pipeline"), CancellationToken);
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);
        var closed = Assert.Single(await EventsAsync(Context, s.RetroId, CancellationToken)).Event;

        await HandleAsync<RetroSummaryWikiHandler>(Context, closed, CancellationToken);
        await HandleAsync<RetroSummaryWikiHandler>(Context, closed, CancellationToken);

        var found = await RetroPageAsync(Client, s.RetroId);
        var page = await PageAsync(found.Id);
        Assert.Equal(1, page.RevisionNumber);
        Assert.StartsWith("# Retro: ", page.ContentMarkdown, StringComparison.Ordinal);
        Assert.Contains(GroupTitle, page.ContentMarkdown, StringComparison.Ordinal);
        Assert.Contains(s.Marker, page.ContentMarkdown, StringComparison.Ordinal);
        Assert.Contains(action.ItemKey, page.ContentMarkdown, StringComparison.Ordinal);
        Assert.StartsWith("Retro: ", page.Title, StringComparison.Ordinal);
        Assert.Single(await RevisionsAsync(page.Id));

        var tree = await TreeAsync();
        var section = Assert.Single(tree, x => x.Id == page.ParentId);
        Assert.Equal("Retros", section.Title);
        Assert.Null(section.ParentId);
        Assert.Single(tree, x => x.ParentId == section.Id);
        // The action's item points back at the page.
        var backlinks = (await Client.GetFromJsonAsync<List<WikiItemBacklinkView>>($"{Org}/items/{action.ItemKey}/wiki-backlinks",
            ApiTestContext.Json, CancellationToken))!;
        Assert.Contains(backlinks, x => x.PageId == page.Id);
    }

    [Fact]
    public async Task re_closing_after_an_edit_updates_the_same_page_and_an_unchanged_update_adds_no_revision()
    {
        var s = await ScenarioAsync(anonymous: false, new DateOnly(2040, 2, 1));
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);
        await HandleAsync<RetroSummaryWikiHandler>(Context, (await EventsAsync(Context, s.RetroId, CancellationToken))[0].Event, CancellationToken);
        var first = await RetroPageAsync(Client, s.RetroId);
        Assert.Contains("No actions.", (await PageAsync(first.Id)).ContentMarkdown, StringComparison.Ordinal);

        // An action added once done: the same page, a second revision that lists it.
        var action = await AddActionAsync(Client, Org, s.RetroId, new CreateRetroActionRequest(s.LoneCardId, null, "Stabilise deploys"), CancellationToken);
        var added = (await EventsAsync(Context, s.RetroId, CancellationToken))[^1].Event;
        Assert.False(added.PostToChat);
        await HandleAsync<RetroSummaryWikiHandler>(Context, added, CancellationToken);
        await HandleAsync<RetroSummaryWikiHandler>(Context, added, CancellationToken);
        var page = await PageAsync(first.Id);
        Assert.Equal(first.Id, (await RetroPageAsync(Client, s.RetroId)).Id);
        Assert.Equal(2, page.RevisionNumber);
        Assert.Contains($"- {action.ItemKey} Stabilise deploys (", page.ContentMarkdown, StringComparison.Ordinal);
        Assert.Equal(first.Slug, page.Slug);

        // "Update summary" with nothing changed: no third revision.
        (await Client.PostAsync($"{Org}/retros/{s.RetroId}/summary", null, CancellationToken)).EnsureSuccessStatusCode();
        await HandleAsync<RetroSummaryWikiHandler>(Context, (await EventsAsync(Context, s.RetroId, CancellationToken))[^1].Event, CancellationToken);
        Assert.Equal(2, (await PageAsync(first.Id)).RevisionNumber);
        Assert.Equal(2, (await RevisionsAsync(first.Id)).Count);

        // A page edited by hand is the retro's again on the next update.
        var edited = await Client.PatchAsJsonAsync($"{Org}/wiki/pages/{first.Id}",
            new UpdateWikiPageRequest(null, "Hand-written notes", page.Version, null), ApiTestContext.Json, CancellationToken);
        edited.EnsureSuccessStatusCode();
        (await Client.PostAsync($"{Org}/retros/{s.RetroId}/summary", null, CancellationToken)).EnsureSuccessStatusCode();
        await HandleAsync<RetroSummaryWikiHandler>(Context, (await EventsAsync(Context, s.RetroId, CancellationToken))[^1].Event, CancellationToken);
        Assert.Equal(page.ContentMarkdown, (await PageAsync(first.Id)).ContentMarkdown);
        Assert.Single(await TreeAsync(), x => x.ParentId == first.ParentId);
    }

    [Fact]
    public async Task concurrent_first_publications_end_with_one_section_and_one_page_per_retro()
    {
        var a = await ScenarioAsync(anonymous: false, new DateOnly(2040, 3, 1));
        await CompleteSprintAsync(Client, Org, a.SprintId, CancellationToken);
        var b = await ScenarioAsync(anonymous: true, new DateOnly(2040, 4, 1));
        await MoveAsync(Client, Org, a.RetroId, RetroPhase.Done, CancellationToken);
        await MoveAsync(Client, Org, b.RetroId, RetroPhase.Done, CancellationToken);
        var closedA = (await EventsAsync(Context, a.RetroId, CancellationToken))[0].Event;
        var closedB = (await EventsAsync(Context, b.RetroId, CancellationToken))[0].Event;

        // The same retro twice (a replay racing the first delivery) and another retro of the
        // project, all at once: the section and each page are made once.
        await Task.WhenAll(
            HandleAsync<RetroSummaryWikiHandler>(Context, closedA, CancellationToken),
            HandleAsync<RetroSummaryWikiHandler>(Context, closedA, CancellationToken),
            HandleAsync<RetroSummaryWikiHandler>(Context, closedB, CancellationToken),
            HandleAsync<RetroSummaryWikiHandler>(Context, closedB, CancellationToken));

        var tree = await TreeAsync();
        var section = Assert.Single(tree, x => x.Title == "Retros" && x.ParentId is null);
        Assert.Equal(2, tree.Count(x => x.ParentId == section.Id));
        foreach (var retroId in new[] { a.RetroId, b.RetroId })
        {
            var page = await RetroPageAsync(Client, retroId);
            Assert.Equal(section.Id, page.ParentId);
            Assert.Equal(1, (await PageAsync(page.Id)).RevisionNumber);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_page_names_no_card_author_and_is_there_only_for_people_who_see_the_project(bool anonymous)
    {
        var s = await ScenarioAsync(anonymous, new DateOnly(2040, 5, 1));
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);
        await HandleAsync<RetroSummaryWikiHandler>(Context, (await EventsAsync(Context, s.RetroId, CancellationToken))[0].Event, CancellationToken);

        // Alice wrote a card and sees the page; it does not say she wrote anything.
        var page = await RetroPageAsync(s.Alice.Client, s.RetroId);
        var content = (await PageAsync(page.Id)).ContentMarkdown;
        Assert.Contains(s.Marker, content, StringComparison.Ordinal);
        AssertNotNamed(s.Alice, content);
        Assert.DoesNotContain("by ", content, StringComparison.Ordinal);

        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Org}/projects/{Project.Key}/wiki/retros/{s.RetroId}", CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"{Org}/projects/{Project.Key}/wiki/retros/{Guid.NewGuid()}", CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task a_retro_that_is_not_done_or_is_gone_publishes_nothing()
    {
        var s = await ScenarioAsync(anonymous: false, new DateOnly(2040, 6, 1));
        var early = new RetroSummaryRequested(Organization.Id, Project.Id, s.RetroId, s.TeamId, s.SprintId, UserId, PostToChat: true);
        await HandleAsync<RetroSummaryWikiHandler>(Context, early, CancellationToken);
        await HandleAsync<RetroSummaryWikiHandler>(Context, early with { RetroId = Guid.NewGuid() }, CancellationToken);
        // A request naming another project than the retro's is not believed either.
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);
        await HandleAsync<RetroSummaryWikiHandler>(Context, early with { ProjectId = Guid.NewGuid() }, CancellationToken);

        Assert.DoesNotContain(await TreeAsync(), x => x.Title == "Retros" || x.Title.StartsWith("Retro: ", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"{Org}/projects/{Project.Key}/wiki/retros/{s.RetroId}", CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task an_archive_carries_the_section_and_restores_the_retro_page_as_an_ordinary_page()
    {
        var s = await ScenarioAsync(anonymous: false, new DateOnly(2040, 7, 1));
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, CancellationToken);
        await HandleAsync<RetroSummaryWikiHandler>(Context, (await EventsAsync(Context, s.RetroId, CancellationToken))[0].Event, CancellationToken);
        var retroPage = await RetroPageAsync(Client, s.RetroId);
        var copy = Parse<ProjectView>(await BodyAsync(Client.PostAsJsonAsync($"{Org}/projects",
            new CreateProjectRequest("Copy", "CPY", null, ProjectVisibility.Organization, null, null), ApiTestContext.Json, CancellationToken), CancellationToken));

        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        var archive = scope.ServiceProvider.GetRequiredService<IWikiArchive>();
        var exported = await archive.ExportAsync(Project.Id, UserId, CancellationToken);
        Assert.True(Assert.Single(exported, x => x.Title == "Retros").IsRetrosSection);
        Assert.False(Assert.Single(exported, x => x.Id == retroPage.Id).IsRetrosSection);

        var map = await archive.ImportAsync(Organization.Id, copy.Id, UserId, exported, CancellationToken);
        var db = scope.ServiceProvider.GetRequiredService<WikiDbContext>();
        var restored = await db.Pages.AsNoTracking().Where(x => x.ProjectId == copy.Id).ToListAsync(CancellationToken);
        Assert.True(Assert.Single(restored, x => x.Title == "Retros").IsRetrosSection);
        var restoredPage = Assert.Single(restored, x => x.Id == map[retroPage.Id]);
        Assert.Null(restoredPage.SourceRetroId);
        Assert.False(restoredPage.IsRetrosSection);
    }

    private Task<RetroScenario> ScenarioAsync(bool anonymous, DateOnly startsOn) =>
        DiscussAsync(Context, Client, Org, Project.Key, Organization.Id, anonymous, startsOn, CancellationToken);

    private async Task<WikiTreePageView> RetroPageAsync(HttpClient client, Guid retroId) =>
        Parse<WikiTreePageView>(await BodyAsync(client.GetAsync($"{Org}/projects/{Project.Key}/wiki/retros/{retroId}", CancellationToken), CancellationToken));

    private async Task<WikiPageView> PageAsync(Guid pageId) =>
        (await Client.GetFromJsonAsync<WikiPageView>($"{Org}/wiki/pages/{pageId}", ApiTestContext.Json, CancellationToken))!;

    private async Task<List<WikiRevisionView>> RevisionsAsync(Guid pageId) =>
        (await Client.GetFromJsonAsync<List<WikiRevisionView>>($"{Org}/wiki/pages/{pageId}/revisions", ApiTestContext.Json, CancellationToken))!;

    private async Task<List<WikiTreePageView>> TreeAsync() =>
        (await Client.GetFromJsonAsync<List<WikiTreePageView>>($"{Org}/projects/{Project.Key}/wiki/tree", ApiTestContext.Json, CancellationToken))!;
}
