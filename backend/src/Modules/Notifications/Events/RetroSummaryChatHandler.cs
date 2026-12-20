using System.Globalization;
using Aictiq.Modules.Notifications.Delivery;
using Aictiq.Modules.Notifications.Domain;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.Notifications.Events;

/// <summary>
/// A retro was closed: the organization's shared channels that listen for
/// <see cref="NotificationKind.RetroCompleted"/> (off by default) get one short message. It
/// carries counts, the mood average when the retro shows one, and a link, never a card's text
/// or a group's title: a channel's readers are not necessarily the retro's. Only the close posts
/// (<see cref="RetroSummaryRequested.PostToChat"/>); updating the summary afterwards does not.
/// The message ids derive from the event, so a replay posts nothing twice.
/// </summary>
public sealed class RetroSummaryChatHandler(IRetroSummarySource summaries, ChatNotificationService chat, AmbientCurrentTenant tenant)
    : IDomainEventHandler<RetroSummaryRequested>
{
    public async Task HandleAsync(RetroSummaryRequested e, CancellationToken cancellationToken)
    {
        if (!e.PostToChat) return;
        using var scope = tenant.Use(e.OrganizationId);
        if (await summaries.GetAsync(e.RetroId, cancellationToken) is not { } summary) return;
        var url = await chat.OrganizationUrlAsync(e.OrganizationId, summary.Path, cancellationToken);
        await chat.PublishToOrganizationAsync(e.OrganizationId, e.EventId, NotificationKind.RetroCompleted,
            RetroChatText.Message(summary, url), cancellationToken);
    }
}

/// <summary>What the chat message about a closed retro says. Counts only, besides the sprint's and team's names.</summary>
public static class RetroChatText
{
    public static ChatMessage Message(RetroSummary summary, string? url)
    {
        var counts = new List<string>
        {
            Count(summary.CardCount, "card", "cards"),
            Count(summary.TopicCount, "topic", "topics"),
            summary.ActionCount == 0 ? "no actions" : $"{Count(summary.ActionCount, "action", "actions")} ({summary.OpenActionCount.ToString(CultureInfo.InvariantCulture)} open)",
        };
        var text = string.Join(", ", counts) + ".";
        if (summary.Mood is { } mood)
            text += $" Mood {mood.Average.ToString("0.0", CultureInfo.InvariantCulture)} of 5, from {Count(mood.Voters, "person", "people")}.";
        if (!string.IsNullOrWhiteSpace(summary.TeamName)) text = $"{OneLine(summary.TeamName)}: {text}";
        return new ChatMessage($"{SprintText.Called(OneLine(summary.SprintName))} retro is done", text, url, "Open the retro");
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    private static string Count(int count, string one, string many) =>
        $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? one : many)}";
}
