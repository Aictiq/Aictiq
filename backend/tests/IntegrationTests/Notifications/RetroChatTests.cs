using Aictiq.IntegrationTests.Storage;
using Aictiq.IntegrationTests.WorkItems;
using Aictiq.Modules.Notifications;
using Aictiq.Modules.Notifications.Delivery;
using Aictiq.Modules.Notifications.Domain;
using Aictiq.Modules.Notifications.Events;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Email;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Aictiq.IntegrationTests.WorkItems.RetroSummaryScenario;

namespace Aictiq.IntegrationTests.Notifications;

/// <summary>
/// A closed retro's message to the organization's shared chat channels: only where an admin
/// turned <see cref="NotificationKind.RetroCompleted"/> on (it is off by default), once per
/// close however often the event is delivered, never for a later update, and saying counts,
/// the mood and a link, never what anyone wrote or who wrote it.
/// </summary>
[Trait("Category", "Notifications")]
public sealed class RetroChatTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    protected override bool AppRole => true;

    protected override Action<IServiceCollection>? ConfigureServices => services =>
    {
        services.PostConfigure<EmailOptions>(options => options.BaseUrl = "https://aictiq.test/");
        services.AddOptions<NotificationEmailOptions>();
    };

    [Fact]
    public void a_done_retro_is_a_shared_channel_kind_added_last_and_off_by_default()
    {
        // Kinds are stored as their numbers, in rows and in each channel's modes: a new one goes last.
        Assert.Equal(NotificationKind.RetroCompleted, Enum.GetValues<NotificationKind>().Max());
        Assert.Contains(NotificationKind.RetroCompleted, OrgChatChannel.OrgWideKinds);
        Assert.Equal(EmailNotificationMode.Off, OrgChatChannel.DefaultModes()[NotificationKind.RetroCompleted]);
    }

    [Fact]
    public async Task closing_posts_counts_and_a_link_once_to_channels_that_listen_and_nothing_anyone_wrote()
    {
        var ct = CancellationToken;
        var listening = await ChannelAsync("#retros", ChatChannelType.Slack, EmailNotificationMode.Immediate);
        var digest = await ChannelAsync("#digest", ChatChannelType.Discord, EmailNotificationMode.Digest);
        var defaults = await ChannelAsync("#dev", ChatChannelType.Slack, null);
        var s = await DiscussAsync(Context, Client, Org, Project.Key, Organization.Id, anonymous: false, new DateOnly(2040, 1, 1), ct, mood: true);
        var action = await AddActionAsync(Client, Org, s.RetroId, new CreateRetroActionRequest(null, s.GroupId, "Fix the pipeline", AssigneeId: s.Alice.Id), ct);
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, ct);
        var closed = Assert.Single(await EventsAsync(Context, s.RetroId, ct)).Event;

        await HandleAsync<RetroSummaryChatHandler>(Context, closed, ct);
        await HandleAsync<RetroSummaryChatHandler>(Context, closed, ct);

        await using var scope = Context.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        var message = Assert.Single(await db.ChatOutbox.AsNoTracking().ToListAsync(ct));
        Assert.Equal(listening, message.ChannelId);
        var line = Assert.Single(await db.ChatDigestEntries.AsNoTracking().ToListAsync(ct));
        Assert.Equal(digest, line.ChannelId);
        Assert.DoesNotContain(defaults, new[] { message.ChannelId, line.ChannelId });

        Assert.Contains("retro is done*", message.Text, StringComparison.Ordinal);
        Assert.Contains("3 cards, 2 topics, 1 action (1 open). Mood 4.0 of 5, from 3 people.", message.Text, StringComparison.Ordinal);
        Assert.Contains($"<https://aictiq.test/o/work-items/p/{Project.Key}/teams/{s.TeamId}/retros/{s.RetroId}|Open the retro>", message.Text,
            StringComparison.Ordinal);
        foreach (var text in new[] { message.Text, line.Line })
        {
            foreach (var written in new[] { s.Marker, GroupTitle, LoneCard, FacilitatorCard, "Fix the pipeline", action.ItemKey })
                Assert.DoesNotContain(written, text, StringComparison.Ordinal);
            AssertNotNamed(s.Alice, text);
        }
    }

    [Fact]
    public async Task an_update_after_closing_posts_nothing_and_neither_does_a_retro_that_is_not_done()
    {
        var ct = CancellationToken;
        await ChannelAsync("#retros", ChatChannelType.Slack, EmailNotificationMode.Immediate);
        var s = await DiscussAsync(Context, Client, Org, Project.Key, Organization.Id, anonymous: true, new DateOnly(2040, 2, 1), ct);

        // Not done yet: an early or forged request finds no summary.
        await HandleAsync<RetroSummaryChatHandler>(Context,
            new(Organization.Id, Project.Id, s.RetroId, s.TeamId, s.SprintId, UserId, PostToChat: true), ct);
        await MoveAsync(Client, Org, s.RetroId, RetroPhase.Done, ct);
        (await Client.PostAsync($"{Org}/retros/{s.RetroId}/summary", null, ct)).EnsureSuccessStatusCode();
        var update = (await EventsAsync(Context, s.RetroId, ct))[^1].Event;
        Assert.False(update.PostToChat);
        await HandleAsync<RetroSummaryChatHandler>(Context, update, ct);

        await using var scope = Context.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        Assert.Empty(await db.ChatOutbox.AsNoTracking().ToListAsync(ct));
    }

    /// <summary>A connected shared channel; <paramref name="mode"/> null leaves the defaults a new channel gets.</summary>
    private async Task<Guid> ChannelAsync(string name, ChatChannelType type, EmailNotificationMode? mode)
    {
        await using var scope = Context.Factory.Services.CreateAsyncScope();
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(Organization.Id);
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        var modes = OrgChatChannel.DefaultModes();
        if (mode is { } chosen) modes[NotificationKind.RetroCompleted] = chosen;
        var channel = new OrgChatChannel
        {
            OrganizationId = Organization.Id, Name = name, Type = type, Status = ChatChannelStatus.Active,
            ProtectedTarget = "protected", TargetHint = "hooks.example.com/…", Modes = modes, CreatedAt = DateTimeOffset.UtcNow,
            ConnectedAt = DateTimeOffset.UtcNow,
        };
        db.OrgChannels.Add(channel);
        await db.SaveChangesAsync(CancellationToken);
        return channel.Id;
    }
}
