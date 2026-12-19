using Aictiq.Modules.Notifications.Domain;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Serialization;
using Aictiq.Modules.Notifications.Delivery;

namespace Aictiq.Modules.Notifications.Endpoints;

/// <summary>
/// One inbox row. <c>message</c> is the plain sentence every row has always had; the rest
/// says who did what on which item. <c>actor</c> is null on rows written before it was
/// recorded, and for an agent shown to someone who may not operate the factory. The item
/// fields are the item as it is now, and null when the caller can no longer see it.
/// </summary>
public sealed record NotificationView(Guid Id, NotificationKind Kind, Guid? ProjectId, Guid? ItemId, string? ItemKey, string Message, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt, Guid? OrganizationId = null, Guid? RunId = null)
{
    public NotificationActorView? Actor { get; init; }
    /// <summary>The item's title, or a sprint's name or wiki page's title for a row without an item.</summary>
    public string? ItemTitle { get; init; }
    public string? ItemType { get; init; }
    /// <summary>The item's current workflow state.</summary>
    public string? ItemState { get; init; }
    /// <summary>A transition's states as they were named when it happened.</summary>
    public string? FromState { get; init; }
    public string? ToState { get; init; }
    public string? Emoji { get; init; }
    /// <summary>A sprint notice's sprint, team and project key: enough to link to the sprint.
    /// The key is null when the caller can no longer see the project.</summary>
    public Guid? SprintId { get; init; }
    public Guid? TeamId { get; init; }
    public string? ProjectKey { get; init; }
}
public sealed record NotificationActorView(string Id, string DisplayName, string? AvatarKey, bool IsAgent);
public sealed record MarkNotificationsReadRequest(IReadOnlyList<Guid>? Ids, bool All = false);
/// <summary>
/// <c>email</c> is the persisted delivery mode. The boolean constructor/property remain
/// source-compatible for older API clients while their wire representation upgrades to
/// off/immediate/digest.
/// </summary>
public sealed record NotificationPreferenceView
{
    public NotificationPreferenceView() { }
    public NotificationPreferenceView(NotificationKind kind, bool inApp, bool email)
        : this(kind, inApp, email ? EmailNotificationMode.Immediate : EmailNotificationMode.Off) { }
    public NotificationPreferenceView(NotificationKind kind, bool inApp, EmailNotificationMode email)
        => (Kind, InApp, EmailMode) = (kind, inApp, email);
    public NotificationKind Kind { get; init; }
    public bool InApp { get; init; }
    [JsonIgnore] public bool Email => EmailMode != EmailNotificationMode.Off;
    [JsonPropertyName("email")] public EmailNotificationMode EmailMode { get; init; }

    /// <summary>Chat channel modes; null follows the organization default, then email.</summary>
    [JsonPropertyName("telegram")] public EmailNotificationMode? TelegramMode { get; init; }
    [JsonPropertyName("slack")] public EmailNotificationMode? SlackMode { get; init; }
    [JsonPropertyName("discord")] public EmailNotificationMode? DiscordMode { get; init; }
}
public sealed record PutNotificationPreferencesRequest(IReadOnlyList<NotificationPreferenceView>? Preferences);

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder api)
    {
        var me = api.MapGroup("/me").WithTags("Notifications").RequireAuthorization();
        me.MapGet("/notifications", List).Produces<List<NotificationView>>().RequireScope(Scopes.Read);
        me.MapPost("/notifications/read", MarkRead).RequireScope(Scopes.Write);
        me.MapGet("/notification-preferences", Preferences).RequireScope(Scopes.Read);
        me.MapPut("/notification-preferences", PutPreferences).RequireScope(Scopes.Write);
        api.MapGet("/email/unsubscribe", Unsubscribe).AllowAnonymous().WithTags("Notifications");
        api.MapChatChannelEndpoints();
        return api;
    }
    // Nullable, like every other optional query flag: a non-nullable bool is *required*
    // by minimal-API binding, so the inbox - which sends the flag only when filtering -
    // got a 400 rather than its list.
    private static async Task<IResult> List(bool? unread, NotificationVisibility visibility, ICurrentUser user,
        IProjectAccess access, IWorkItemLookup items, IUserDirectory directory, AmbientCurrentTenant tenant, CancellationToken ct)
    {
        var userId = user.UserId!;
        var query = await visibility.QueryAsync(userId, unread == true, ct);
        var rows = await query.OrderByDescending(x => x.CreatedAt).Take(200).ToListAsync(ct);

        // Each organization is read under its own tenant, and an item only from a project the
        // caller can still see: the inbox spans organizations, the item data does not.
        var summaries = new Dictionary<Guid, WorkItemSummary>();
        var sprintProjectKeys = new Dictionary<Guid, string>();
        var operatesFactory = new HashSet<Guid>();
        foreach (var organization in rows.GroupBy(x => x.OrganizationId))
        {
            using var scope = tenant.Use(organization.Key);
            if (await access.CanOperateFactoryAsync(userId, organization.Key, ct)) operatesFactory.Add(organization.Key);
            var visibleProjects = new List<Guid>();
            foreach (var projectId in organization.Where(x => x.ItemId is not null).Select(x => x.ProjectId).OfType<Guid>().Distinct())
                if (await access.GetProjectRoleAsync(userId, projectId, ct) is not null) visibleProjects.Add(projectId);
            var itemIds = organization.Where(x => x.ItemId is not null && x.ProjectId is { } p && visibleProjects.Contains(p))
                .Select(x => x.ItemId!.Value).Distinct().ToArray();
            foreach (var summary in await items.GetSummariesAsync(itemIds, ct))
                if (visibleProjects.Contains(summary.ProjectId)) summaries[summary.Id] = summary;
            foreach (var projectId in organization.Where(x => x.SprintId is not null).Select(x => x.ProjectId).OfType<Guid>().Distinct())
                if (await access.GetProjectRoleAsync(userId, projectId, ct) is not null
                    && await access.GetProjectAsync(projectId, ct) is { } project)
                    sprintProjectKeys[projectId] = project.Key;
        }
        var actors = await directory.GetAsync(rows.Select(x => x.ActorId).OfType<string>().Distinct().ToArray(), ct);

        return Results.Ok(rows.Select(x =>
        {
            var item = x.ItemId is { } itemId ? summaries.GetValueOrDefault(itemId) : null;
            var actor = x.ActorId is { } actorId ? actors.GetValueOrDefault(actorId) : null;
            // An agent's name is factory detail (AICTIQ-105/106): a stakeholder reads "Someone".
            if (actor is { IsAgent: true } && !operatesFactory.Contains(x.OrganizationId)) actor = null;
            return new NotificationView(x.Id, x.Kind, x.ProjectId, x.ItemId, x.ItemKey, x.Message, x.CreatedAt, x.ReadAt, x.OrganizationId, x.RunId)
            {
                Actor = actor is null ? null : new NotificationActorView(actor.Id, actor.DisplayName, actor.AvatarKey, actor.IsAgent),
                ItemTitle = x.ItemId is null ? x.Subject : item?.Title,
                ItemType = item?.Type,
                ItemState = item?.State,
                FromState = x.FromState,
                ToState = x.ToState,
                Emoji = x.Emoji,
                SprintId = x.SprintId,
                TeamId = x.TeamId,
                ProjectKey = x.SprintId is not null && x.ProjectId is { } sprintProject ? sprintProjectKeys.GetValueOrDefault(sprintProject) : null
            };
        }).ToList());
    }
    private static async Task<IResult> MarkRead(MarkNotificationsReadRequest request, NotificationsDbContext db, ICurrentUser user, TimeProvider clock, CancellationToken ct) { var query = db.Notifications.IgnoreQueryFilters().Where(x => x.UserId == user.UserId && x.ReadAt == null); if (!request.All) { var ids = request.Ids?.Distinct().ToArray() ?? []; if (ids.Length == 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["ids"] = ["Provide notification ids or all=true."] }); query = query.Where(x => ids.Contains(x.Id)); } var count = await query.ExecuteUpdateAsync(x => x.SetProperty(n => n.ReadAt, clock.GetUtcNow()), ct); return Results.Ok(new { read = count }); }
    private static async Task<IResult> Preferences(NotificationsDbContext db, ICurrentUser user, CancellationToken ct) => Results.Ok(await db.Preferences.AsNoTracking().Where(x => x.UserId == user.UserId).Select(x => new NotificationPreferenceView(x.Kind, x.InApp, x.EmailMode) { TelegramMode = x.TelegramMode, SlackMode = x.SlackMode, DiscordMode = x.DiscordMode }).ToListAsync(ct));
    private static async Task<IResult> PutPreferences(PutNotificationPreferencesRequest request, NotificationsDbContext db, ICurrentUser user, CancellationToken ct) { foreach (var value in request.Preferences ?? []) { var preference = await db.Preferences.SingleOrDefaultAsync(x => x.UserId == user.UserId && x.Kind == value.Kind, ct); if (preference is null) db.Preferences.Add(preference = new NotificationPreference { UserId = user.UserId!, Kind = value.Kind }); preference.InApp = value.InApp; preference.EmailMode = value.EmailMode; preference.TelegramMode = value.TelegramMode; preference.SlackMode = value.SlackMode; preference.DiscordMode = value.DiscordMode; } await db.SaveChangesAsync(ct); return await Preferences(db, user, ct); }
    private static async Task<IResult> Unsubscribe(string? token, NotificationsDbContext db, NotificationUnsubscribeTokens tokens, CancellationToken ct)
    {
        if (!tokens.TryRead(token, out var userId, out var kind)) return Results.BadRequest(new { error = "The unsubscribe link is invalid or expired." });
        var preference = await db.Preferences.SingleOrDefaultAsync(x => x.UserId == userId && x.Kind == kind, ct);
        if (preference is null) db.Preferences.Add(new NotificationPreference { UserId = userId, Kind = kind, EmailMode = EmailNotificationMode.Off });
        else preference.EmailMode = EmailNotificationMode.Off;
        await db.SaveChangesAsync(ct);
        return Results.Content("<p>You will no longer receive these email notifications.</p>", "text/html");
    }
}
