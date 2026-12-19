using System.Globalization;
using Aictiq.Modules.Notifications.Delivery;
using Aictiq.Modules.Notifications.Domain;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aictiq.Modules.Notifications.Events;

public sealed class SprintStartedNotificationHandler(SprintNoticePublisher notices) : IDomainEventHandler<SprintStarted>
{
    public Task HandleAsync(SprintStarted e, CancellationToken cancellationToken) =>
        notices.PublishAsync(new SprintNotice(e.OrganizationId, e.EventId, NotificationKind.SprintStarted, e.SprintId, e.TeamId,
            e.ProjectId, e.Name, e.ActorId, points => SprintText.Started(e, points)), cancellationToken);
}

public sealed class SprintEndingNotificationHandler(SprintNoticePublisher notices) : IDomainEventHandler<SprintEndingSoon>
{
    public Task HandleAsync(SprintEndingSoon e, CancellationToken cancellationToken) =>
        notices.PublishAsync(new SprintNotice(e.OrganizationId, e.EventId, NotificationKind.SprintEnding, e.SprintId, e.TeamId,
            e.ProjectId, e.Name, null, points => SprintText.Ending(e, points)), cancellationToken);
}

public sealed class SprintCompletedNotificationHandler(SprintNoticePublisher notices) : IDomainEventHandler<SprintCompleted>
{
    public Task HandleAsync(SprintCompleted e, CancellationToken cancellationToken) =>
        notices.PublishAsync(new SprintNotice(e.OrganizationId, e.EventId, NotificationKind.SprintCompleted, e.SprintId, e.TeamId,
            e.ProjectId, e.Name, e.ActorId, points => SprintText.Completed(e, points)), cancellationToken);
}

/// <param name="Text">The words, given whether the team estimates in points: an hours team has none to report.</param>
public sealed record SprintNotice(Guid OrganizationId, Guid EventId, NotificationKind Kind, Guid SprintId, Guid TeamId,
    Guid? ProjectId, string? Name, string? ActorId, Func<bool, SprintText> Text);

/// <summary>
/// Sprint news for a team: it started, it is about to end, it completed. Each notice the team
/// has not turned off goes to its members - inbox, email and their own chat channels, as
/// their preferences say - except the person who started or completed the sprint, who
/// already knows. Start and completion also go to the organization's shared channels that
/// listen for them. The inbox rows and their emails commit together, and the (user, event)
/// key and the chat ids derived from the event make a replay a no-op.
/// </summary>
public sealed class SprintNoticePublisher(
    NotificationsDbContext db, ITeamDirectory teams, IProjectAccess access, IUserDirectory directory,
    IUserRealtimePublisher realtime, NotificationEmailService email, ChatNotificationService chat,
    AmbientCurrentTenant tenant, TimeProvider clock)
{
    public async Task PublishAsync(SprintNotice notice, CancellationToken cancellationToken)
    {
        using var scope = tenant.Use(notice.OrganizationId);
        var team = await teams.GetSprintNoticesAsync(notice.TeamId, cancellationToken);
        var wanted = notice.Kind switch
        {
            NotificationKind.SprintStarted => team?.StartNotice,
            NotificationKind.SprintEnding => team?.EndingReminder,
            _ => team?.CompletionSummary
        };
        if (wanted == false) return;

        var projectId = notice.ProjectId ?? team?.ProjectId;
        var project = projectId is { } id ? await access.GetProjectAsync(id, cancellationToken) : null;
        var url = project is null ? null : await chat.OrganizationUrlAsync(notice.OrganizationId,
            $"p/{Uri.EscapeDataString(project.Key)}/teams/{notice.TeamId}/sprints/{notice.SprintId}", cancellationToken);
        var text = notice.Text(team?.EstimatesInPoints ?? true);

        // The ending reminder is the team's own business; shared channels have never had a kind for it.
        if (notice.Kind != NotificationKind.SprintEnding)
            await chat.PublishToOrganizationAsync(notice.OrganizationId, notice.EventId, notice.Kind,
                new ChatMessage(text.Message, project?.Name, url, "Open the sprint"), cancellationToken);

        if (team is null || project is null) return;
        var candidates = team.MemberIds.Where(member => member != notice.ActorId).Distinct().ToArray();
        var agents = await directory.FilterAgentsAsync(candidates, cancellationToken);
        var recipients = new List<string>();
        foreach (var candidate in candidates.Where(c => !agents.Contains(c)))
            if (await access.GetProjectRoleAsync(candidate, project.Id, cancellationToken) is not null)
                recipients.Add(candidate);
        if (recipients.Count == 0) return;
        var skip = await db.Preferences.Where(p => recipients.Contains(p.UserId) && p.Kind == notice.Kind && !p.InApp)
            .Select(p => p.UserId).ToHashSetAsync(cancellationToken);
        skip.UnionWith(await db.Notifications.Where(n => n.EventId == notice.EventId && recipients.Contains(n.UserId))
            .Select(n => n.UserId).ToListAsync(cancellationToken));

        var now = clock.GetUtcNow();
        var created = recipients.Where(r => !skip.Contains(r)).Select(recipient => new Notification
        {
            OrganizationId = notice.OrganizationId, UserId = recipient, EventId = notice.EventId, Kind = notice.Kind,
            ProjectId = project.Id, SprintId = notice.SprintId, TeamId = notice.TeamId,
            Subject = Truncate(notice.Name, 500), Message = Truncate(text.Message, 500)!, CreatedAt = now
        }).ToList();
        if (created.Count > 0)
        {
            db.Notifications.AddRange(created);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await email.QueueImmediateAsync(created, cancellationToken,
                    sprint: new SprintEmail(text.Headline, string.Join("\n", text.Details), url, team.Name));
                await chat.QueueAsync(created, new ChatDetails(Url: url), respectPresence: true, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ix_notifications_user_id_event_id" })
            {
                // A concurrent delivery of the same event got there first.
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
                return;
            }
        }
        foreach (var notification in created)
            await realtime.PublishToUserAsync(notification.UserId, "notification.new", new { eventId = notice.EventId }, cancellationToken);
    }

    private static string? Truncate(string? value, int length) =>
        value is null || value.Length <= length ? value : value[..(length - 1)].TrimEnd() + "…";
}

/// <summary>
/// What a sprint notice says: a heading ("Sprint 12 completed") and its detail sentences.
/// <see cref="Message"/> is both as one line, for the inbox and chat.
/// </summary>
public sealed record SprintText(string Headline, IReadOnlyList<string> Details, string Separator = ". ")
{
    private const int GoalLength = 200;

    public string Message => Details.Count == 0 ? Headline + "." : Headline + Separator + string.Join(" ", Details);

    public static SprintText Started(SprintStarted e, bool points)
    {
        var details = new List<string>();
        if (e.CommittedItems is { } items) details.Add($"Committed: {Amount(items, e.CommittedPoints, points)}.");
        if (e.LastDay is { } lastDay) details.Add($"Last day: {lastDay.ToString("ddd d MMM", CultureInfo.InvariantCulture)}.");
        AddGoal(details, e.Goal);
        return new SprintText(e.Name is null ? "A sprint started" : $"{Called(e.Name)} started", details);
    }

    public static SprintText Ending(SprintEndingSoon e, bool points)
    {
        var when = e.DaysLeft <= 0 ? "today" : "tomorrow";
        var open = e.OpenItems == 0 ? "nothing is left open." : $"{Amount(e.OpenItems, e.OpenPoints, points)} still open.";
        return new SprintText($"{Called(e.Name)} ends {when}", [open], ": ");
    }

    public static SprintText Completed(SprintCompleted e, bool points)
    {
        var details = new List<string>();
        if (e.CommittedItems is { } committed) details.Add($"Committed: {Amount(committed, e.CommittedPoints, points)}.");
        if (e.CompletedItems is { } completed) details.Add($"Completed: {Amount(completed, e.CompletedPoints, points)}.");
        if (e.CarriedOverItems is { } carried) details.Add($"Carried over: {Amount(carried, e.CarriedOverPoints, points)}.");
        AddGoal(details, e.Goal);
        return new SprintText(e.Name is null ? "A sprint completed" : $"{Called(e.Name)} completed", details);
    }

    /// <summary>"Sprint 12" stays "Sprint 12"; "Hardening" becomes "Sprint Hardening".</summary>
    public static string Called(string name) =>
        name.StartsWith("sprint", StringComparison.OrdinalIgnoreCase) ? name : $"Sprint {name}";

    /// <summary>"2 items, 5 points", or "2 items" for a team that estimates in hours.</summary>
    public static string Amount(int items, decimal? points, bool usesPoints)
    {
        var count = items == 1 ? "1 item" : $"{items} items";
        if (!usesPoints || points is not { } value) return count;
        var number = value.ToString("0.##", CultureInfo.InvariantCulture);
        return $"{count}, {number} {(value == 1 ? "point" : "points")}";
    }

    private static void AddGoal(List<string> details, string? goal)
    {
        var text = goal?.ReplaceLineEndings(" ").Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length > GoalLength) text = text[..(GoalLength - 1)].TrimEnd() + "…";
        details.Add($"Goal: {text}");
    }
}
