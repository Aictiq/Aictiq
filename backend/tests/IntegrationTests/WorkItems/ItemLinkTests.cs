using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// Adding a URL over REST builds a page preview. The preview client is stubbed, so these
/// tests reach no network; the URL is a public IP literal, which the public-host check
/// accepts without DNS.
/// </summary>
[Trait("Category", "WorkItems")]
public sealed class ItemLinkTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Page = "https://93.184.215.14/docs/spec";

    protected override Action<IServiceCollection>? ConfigureServices => services =>
        services.AddHttpClient("aictiq-link-preview").ConfigurePrimaryHttpMessageHandler(() => new StubPage());

    [Fact]
    public async Task a_url_is_linked_with_its_page_title_and_favicon()
    {
        var item = await CreateAsync(WorkItemType.Story, "Linked story");

        var created = await Client.PostAsJsonAsync(ItemPath(item.Key, "links"), new CreateItemLinkRequest(Page), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var link = (await created.Content.ReadFromJsonAsync<ItemLinkView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(Page, link.Url);
        Assert.Equal("Spec & notes", link.Title);
        Assert.Equal("https://93.184.215.14/static/icon.png", link.FaviconUrl);
        Assert.Equal($"/api/v1/orgs/{Organization.Slug}/items/{item.Key}/links/{link.Id}", created.Headers.Location?.OriginalString);

        var again = await Client.PostAsJsonAsync(ItemPath(item.Key, "links"), new CreateItemLinkRequest(Page), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);

        var links = await Client.GetFromJsonAsync<List<ItemLinkView>>(ItemPath(item.Key, "links"), ApiTestContext.Json, CancellationToken);
        Assert.Equal(link.Id, Assert.Single(links!).Id);
    }

    [Fact]
    public async Task a_private_address_is_refused()
    {
        var item = await CreateAsync(WorkItemType.Story, "Not a metadata service");

        var refused = await Client.PostAsJsonAsync(ItemPath(item.Key, "links"),
            new CreateItemLinkRequest("http://169.254.169.254/latest/meta-data"), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Theory]
    [InlineData("<link rel=\"shortcut icon\" href=\"/favicon.ico\">", "https://example.com/favicon.ico")]
    [InlineData("<link href='img/i.svg' type='image/svg+xml' rel='icon'>", "https://example.com/a/img/i.svg")]
    [InlineData("<link rel=\"stylesheet\" href=\"/site.css\">", null)]
    public void the_favicon_is_found_with_rel_before_or_after_href(string head, string? favicon)
    {
        var preview = LinkPreviewFetcher.Parse(new Uri("https://example.com/a/page"), $"<html><head><title> Page </title>{head}</head></html>");
        Assert.Equal("Page", preview.Title);
        Assert.Equal(favicon, preview.FaviconUrl);
    }

    private sealed class StubPage : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "<html><head><title>Spec &amp; notes</title><link rel=\"icon\" href=\"/static/icon.png\"></head><body></body></html>",
                    Encoding.UTF8, "text/html"),
            });
    }
}
