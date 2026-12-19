using System.Net.Http.Json;
using System.Text.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Identity.Endpoints;
using Aictiq.Modules.Notifications;
using Aictiq.Modules.Notifications.Delivery;
using Aictiq.Modules.Notifications.Domain;
using Aictiq.Modules.Notifications.Endpoints;
using Aictiq.Modules.Notifications.Events;
using Aictiq.Modules.Notifications.Templates;
using Aictiq.Modules.Tenancy.Access;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Workers;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Domain;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Aictiq.IntegrationTests.Notifications;

/// <summary>
/// A team hears that its sprint started (with what it committed to), that it is about to
/// end (with what is still open), and how it went (committed, completed, carried over and
/// the goal). Each notice can be turned off on the team.
/// </summary>
[Trait("Category", "Notifications")]
public sealed class SprintNotificationTests(PostgresFixture postgres, GarageFixture garage)
{
    private const string Slug = "sprint-news";
    private const string Org = "/api/v1/orgs/" + Slug;

    [Fact]
    public async Task start_and_completion_reach_team_members_with_the_commitment_and_the_outcome()
    {
        var ct = TestContext.Current.CancellationToken;
        var realtime = new RecordingRealtime();
        await using var context = await CreateAsync(realtime);
        var seed = await SeedAsync(context, ct);
        var sprint = await CreateSprintAsync(context, seed.Team.Id, "Sprint 7", "Ship the login", new DateOnly(2030, 1, 6), new DateOnly(2030, 1, 20), ct);
        var done = await CreateItemAsync(context, "Done work", 3, ct);
        var open = await CreateItemAsync(context, "Open work", 5, ct);
        await MoveAsync(context, done, new BulkItemSet(null, null, null, seed.Team.Id, sprint.Id, null, null), ct);
        await MoveAsync(context, open, new BulkItemSet(null, null, null, seed.Team.Id, sprint.Id, null, null), ct);

        (await context.Admin.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, ct)).EnsureSuccessStatusCode();
        var started = Assert.Single(await EventsAsync<SprintStarted>(context, sprint.Id, ct));
        Assert.Equal(2, started.CommittedItems);
        Assert.Equal(8m, started.CommittedPoints);
        Assert.Equal(new DateOnly(2030, 1, 19), started.LastDay);
        await HandleAsync<SprintStartedNotificationHandler, SprintStarted>(context, started, ct);
        await HandleAsync<SprintStartedNotificationHandler, SprintStarted>(context, started, ct);

        using var memberClient = context.ClientFor(seed.Member);
        var row = Assert.Single((await memberClient.GetFromJsonAsync<List<NotificationView>>("/api/v1/me/notifications", ApiTestContext.Json, ct))!);
        Assert.Equal(NotificationKind.SprintStarted, row.Kind);
        Assert.Equal("Sprint 7 started. Committed: 2 items, 8 points. Last day: Sat 19 Jan. Goal: Ship the login", row.Message);
        Assert.Equal("Sprint 7", row.ItemTitle);
        Assert.Equal(sprint.Id, row.SprintId);
        Assert.Equal(seed.Team.Id, row.TeamId);
        Assert.Equal("WEB", row.ProjectKey);
        Assert.Null(row.Actor);
        // Neither the person who started it nor someone off the team hears about it.
        using var outsiderClient = context.ClientFor(seed.Outsider);
        Assert.Empty((await outsiderClient.GetFromJsonAsync<List<NotificationView>>("/api/v1/me/notifications", ApiTestContext.Json, ct))!);
        Assert.Empty((await context.Admin.GetFromJsonAsync<List<NotificationView>>("/api/v1/me/notifications", ApiTestContext.Json, ct))!);
        Assert.Equal((seed.Member.User.Id, "notification.new"), Assert.Single(realtime.Messages));

        await using (var scope = context.Factory.Services.CreateAsyncScope())
        {
            var mail = await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().EmailOutbox.SingleAsync(ct);
            Assert.Equal(seed.Member.User.Email, mail.ToAddress);
            Assert.Equal("sprint", mail.Template);
            Assert.Equal("Aictiq: Sprint 7 started", mail.Subject);
            Assert.Contains("Committed: 2 items, 8 points.", mail.BodyText);
            Assert.Contains($"https://aictiq.test/o/{Slug}/p/WEB/teams/{seed.Team.Id}/sprints/{sprint.Id}", mail.BodyText);
        }

        var closed = (await context.Admin.GetFromJsonAsync<List<WorkflowView>>($"{Org}/projects/WEB/workflows/", ApiTestContext.Json, ct))!
            .Single(w => w.IsDefault).States.First(s => s.Category == WorkflowStateCategory.Completed);
        await MoveAsync(context, done, new BulkItemSet(closed.Id, null, null, null, null, null, null), ct);
        (await context.Admin.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/complete", new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true),
            ApiTestContext.Json, ct)).EnsureSuccessStatusCode();
        var completed = Assert.Single(await EventsAsync<SprintCompleted>(context, sprint.Id, ct));
        await HandleAsync<SprintCompletedNotificationHandler, SprintCompleted>(context, completed, ct);

        var summary = Assert.Single((await memberClient.GetFromJsonAsync<List<NotificationView>>("/api/v1/me/notifications", ApiTestContext.Json, ct))!,
            n => n.Kind == NotificationKind.SprintCompleted);
        Assert.Equal("Sprint 7 completed. Committed: 2 items, 8 points. Completed: 1 item, 3 points. Carried over: 1 item, 5 points. Goal: Ship the login",
            summary.Message);
    }

    [Fact]
    public async Task each_notice_can_be_turned_off_on_the_team()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = await CreateAsync(new RecordingRealtime());
        var seed = await SeedAsync(context, ct);
        Assert.True(seed.Team.SprintStartNotice && seed.Team.SprintEndingReminder && seed.Team.SprintCompletionSummary);

        var patched = await context.Admin.PatchAsJsonAsync($"{Org}/projects/WEB/teams/{seed.Team.Id}",
            new UpdateTeamRequest(null, null, null, null, null, null, seed.Team.Version,
                SprintStartNotice: false, SprintEndingReminder: false, SprintCompletionSummary: false), ApiTestContext.Json, ct);
        patched.EnsureSuccessStatusCode();
        var team = (await patched.Content.ReadFromJsonAsync<TeamView>(ApiTestContext.Json, ct))!;
        Assert.False(team.SprintStartNotice);
        Assert.False(team.SprintEndingReminder);
        Assert.False(team.SprintCompletionSummary);
        // A later edit that does not mention them leaves them as they are.
        var renamed = await context.Admin.PatchAsJsonAsync($"{Org}/projects/WEB/teams/{seed.Team.Id}",
            new UpdateTeamRequest("Renamed", null, null, null, null, null, team.Version), ApiTestContext.Json, ct);
        renamed.EnsureSuccessStatusCode();
        Assert.False((await renamed.Content.ReadFromJsonAsync<TeamView>(ApiTestContext.Json, ct))!.SprintStartNotice);

        var sprint = await CreateSprintAsync(context, seed.Team.Id, "Quiet", null, new DateOnly(2030, 2, 3), new DateOnly(2030, 2, 17), ct);
        (await context.Admin.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, ct)).EnsureSuccessStatusCode();
        await HandleAsync<SprintStartedNotificationHandler, SprintStarted>(context,
            Assert.Single(await EventsAsync<SprintStarted>(context, sprint.Id, ct)), ct);
        await HandleAsync<SprintEndingNotificationHandler, SprintEndingSoon>(context,
            new SprintEndingSoon(seed.Organization.Id, sprint.Id, seed.Team.Id, seed.ProjectId, "Quiet", new DateOnly(2030, 2, 16), 1, 0, 0), ct);
        (await context.Admin.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/complete", new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true),
            ApiTestContext.Json, ct)).EnsureSuccessStatusCode();
        await HandleAsync<SprintCompletedNotificationHandler, SprintCompleted>(context,
            Assert.Single(await EventsAsync<SprintCompleted>(context, sprint.Id, ct)), ct);

        using var memberClient = context.ClientFor(seed.Member);
        Assert.Empty((await memberClient.GetFromJsonAsync<List<NotificationView>>("/api/v1/me/notifications", ApiTestContext.Json, ct))!);
        await using var scope = context.Factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().EmailOutbox.ToListAsync(ct));
    }

    [Fact]
    public async Task the_ending_reminder_goes_out_once_from_nine_on_the_day_before_the_last_day_in_the_team_zone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = await CreateAsync(new RecordingRealtime());
        var seed = await SeedAsync(context, ct);
        // Tokyo is UTC+9: 00:10 UTC is already 09:10 there, while the organization (UTC) is still at midnight.
        var zoned = await context.Admin.PatchAsJsonAsync($"{Org}/projects/WEB/teams/{seed.Team.Id}",
            new UpdateTeamRequest(null, null, null, null, "Asia/Tokyo", null, seed.Team.Version), ApiTestContext.Json, ct);
        zoned.EnsureSuccessStatusCode();
        // EndsOn is exclusive: the last day is the 15th, so the reminder is due on the 14th.
        var sprint = await CreateSprintAsync(context, seed.Team.Id, "Sprint 8", null, new DateOnly(2030, 1, 2), new DateOnly(2030, 1, 16), ct);
        var done = await CreateItemAsync(context, "Done", 2, ct);
        var open = await CreateItemAsync(context, "Still open", 5, ct);
        var other = await CreateItemAsync(context, "Also open", null, ct);
        foreach (var item in new[] { done, open, other })
            await MoveAsync(context, item, new BulkItemSet(null, null, null, seed.Team.Id, sprint.Id, null, null), ct);
        var closed = (await context.Admin.GetFromJsonAsync<List<WorkflowView>>($"{Org}/projects/WEB/workflows/", ApiTestContext.Json, ct))!
            .Single(w => w.IsDefault).States.First(s => s.Category == WorkflowStateCategory.Completed);
        await MoveAsync(context, done, new BulkItemSet(closed.Id, null, null, null, null, null, null), ct);
        (await context.Admin.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, ct)).EnsureSuccessStatusCode();

        await SweepAsync(context, new DateTimeOffset(2030, 1, 13, 23, 50, 0, TimeSpan.Zero), ct); // 08:50 in Tokyo
        Assert.Empty(await EventsAsync<SprintEndingSoon>(context, sprint.Id, ct));
        await SweepAsync(context, new DateTimeOffset(2030, 1, 14, 0, 10, 0, TimeSpan.Zero), ct); // 09:10 in Tokyo
        await SweepAsync(context, new DateTimeOffset(2030, 1, 14, 6, 0, 0, TimeSpan.Zero), ct);
        await SweepAsync(context, new DateTimeOffset(2030, 1, 15, 3, 0, 0, TimeSpan.Zero), ct);

        var ending = Assert.Single(await EventsAsync<SprintEndingSoon>(context, sprint.Id, ct));
        Assert.Equal(1, ending.DaysLeft);
        Assert.Equal(new DateOnly(2030, 1, 15), ending.LastDay);
        Assert.Equal(2, ending.OpenItems);
        Assert.Equal(5m, ending.OpenPoints);
        Assert.Equal(seed.ProjectId, ending.ProjectId);

        await HandleAsync<SprintEndingNotificationHandler, SprintEndingSoon>(context, ending, ct);
        using var memberClient = context.ClientFor(seed.Member);
        var row = Assert.Single((await memberClient.GetFromJsonAsync<List<NotificationView>>("/api/v1/me/notifications", ApiTestContext.Json, ct))!,
            n => n.Kind == NotificationKind.SprintEnding);
        Assert.Equal("Sprint 8 ends tomorrow: 2 items, 5 points still open.", row.Message);
        // The person who started the sprint is on the team too, and a reminder has no actor to skip.
        Assert.Single((await context.Admin.GetFromJsonAsync<List<NotificationView>>("/api/v1/me/notifications", ApiTestContext.Json, ct))!,
            n => n.Kind == NotificationKind.SprintEnding);
    }

    [Fact]
    public async Task moving_an_active_sprints_end_earns_a_reminder_for_the_new_end()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = await CreateAsync(new RecordingRealtime());
        var seed = await SeedAsync(context, ct);
        var sprint = await CreateSprintAsync(context, seed.Team.Id, "Sprint 9", null, new DateOnly(2030, 1, 2), new DateOnly(2030, 1, 16), ct);
        (await context.Admin.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, ct)).EnsureSuccessStatusCode();
        await SweepAsync(context, new DateTimeOffset(2030, 1, 14, 10, 0, 0, TimeSpan.Zero), ct);
        Assert.Single(await EventsAsync<SprintEndingSoon>(context, sprint.Id, ct));

        // A release slip: the sprint now runs a week longer.
        var current = (await context.Admin.GetFromJsonAsync<SprintView>($"{Org}/sprints/{sprint.Id}", ApiTestContext.Json, ct))!;
        var moved = await context.Admin.PatchAsJsonAsync($"{Org}/sprints/{sprint.Id}",
            new UpdateSprintRequest(null, null, null, new DateOnly(2030, 1, 23), null, current.Version), ApiTestContext.Json, ct);
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync(ct));

        // Not due again until the day before the new last day.
        await SweepAsync(context, new DateTimeOffset(2030, 1, 14, 12, 0, 0, TimeSpan.Zero), ct);
        Assert.Single(await EventsAsync<SprintEndingSoon>(context, sprint.Id, ct));
        await SweepAsync(context, new DateTimeOffset(2030, 1, 21, 10, 0, 0, TimeSpan.Zero), ct);
        var reminders = await EventsAsync<SprintEndingSoon>(context, sprint.Id, ct);
        Assert.Equal(2, reminders.Count);
        Assert.Contains(reminders, r => r.LastDay == new DateOnly(2030, 1, 22) && r.DaysLeft == 1);
    }

    [Fact]
    public async Task digests_leave_out_sprint_notices_about_a_project_the_reader_can_no_longer_see()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = await CreateAsync(new RecordingRealtime(), appRole: false);
        var seed = await SeedAsync(context, ct);
        (await context.Admin.PostAsJsonAsync($"{Org}/projects",
            new CreateProjectRequest("Secret", "SEC", null, ProjectVisibility.Private, null, null), ApiTestContext.Json, ct)).EnsureSuccessStatusCode();
        await using var connection = new NpgsqlConnection(context.ConnectionString);
        await connection.OpenAsync(ct);
        await using var lookup = new NpgsqlCommand("SELECT id FROM tenancy.projects WHERE key = 'SEC'", connection);
        var hiddenProject = (Guid)(await lookup.ExecuteScalarAsync(ct))!;
        var member = seed.Member.User.Id;
        var now = new DateTimeOffset(2030, 3, 4, 8, 10, 0, TimeSpan.Zero);

        await using (var scope = context.Factory.Services.CreateAsyncScope())
        {
            using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(seed.Organization.Id);
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            db.Preferences.Add(new NotificationPreference { UserId = member, Kind = NotificationKind.SprintCompleted, EmailMode = EmailNotificationMode.Digest });
            foreach (var (project, message) in new[] { (seed.ProjectId, "Visible sprint completed."), (hiddenProject, "Hidden sprint completed.") })
                db.Notifications.Add(new Notification
                {
                    OrganizationId = seed.Organization.Id, UserId = member, EventId = Guid.NewGuid(), Kind = NotificationKind.SprintCompleted,
                    ProjectId = project, SprintId = Guid.NewGuid(), TeamId = seed.Team.Id, Message = message, Subject = "Sprint", CreatedAt = now.AddHours(-2)
                });
            var channel = new UserChatChannel { UserId = member, Type = ChatChannelType.Slack, Status = ChatChannelStatus.Active, CreatedAt = now.AddDays(-1) };
            db.UserChannels.Add(channel);
            foreach (var (project, line) in new (Guid?, string)[] { (seed.ProjectId, "Visible sprint line"), (hiddenProject, "Hidden sprint line"), (null, "Unchecked sprint line") })
                db.ChatDigestEntries.Add(new ChatDigestEntry
                {
                    ChannelId = channel.Id, SourceOrganizationId = seed.Organization.Id, SourceProjectId = project,
                    Kind = NotificationKind.SprintEnding, Line = line, CreatedAt = now.AddHours(-1)
                });
            await db.SaveChangesAsync(ct);
        }

        var digest = new DailyNotificationDigestService(context.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            new FixedClock(now), NullLogger<DailyNotificationDigestService>.Instance);
        await digest.RunOnceAsync(ct);
        await digest.RunChatOnceAsync(ct);

        await using var inspection = context.Factory.Services.CreateAsyncScope();
        var notifications = inspection.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        var mail = await notifications.EmailOutbox.SingleAsync(m => m.Template == "digest", ct);
        Assert.Contains("Visible sprint completed.", mail.BodyText);
        Assert.DoesNotContain("Hidden sprint completed.", mail.BodyText);
        var chat = await notifications.ChatOutbox.SingleAsync(ct);
        Assert.Contains("Visible sprint line", chat.Text);
        Assert.DoesNotContain("Hidden sprint line", chat.Text);
        Assert.DoesNotContain("Unchecked sprint line", chat.Text);
    }

    [Theory]
    // EndsOn 2030-01-16 is exclusive: the last day is the 15th, the reminder day the 14th.
    [InlineData("2030-01-14T08:59:00Z", null)]
    [InlineData("2030-01-14T09:00:00Z", 1)]
    [InlineData("2030-01-15T09:30:00Z", 0)]
    [InlineData("2030-01-15T08:30:00Z", null)]
    [InlineData("2030-01-16T10:00:00Z", null)]
    [InlineData("2030-01-13T12:00:00Z", null)]
    public void the_reminder_is_due_from_nine_on_the_day_before_the_last_day_until_the_last_day(string now, int? expected)
    {
        var started = new DateTimeOffset(2030, 1, 2, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, SprintEndingReminderService.DaysLeft(new DateOnly(2030, 1, 16), started,
            DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture), TimeZoneInfo.Utc));
    }

    [Fact]
    public void a_sprint_started_on_the_reminder_day_gets_no_reminder_that_day()
    {
        var now = new DateTimeOffset(2030, 1, 14, 15, 0, 0, TimeSpan.Zero);
        Assert.Null(SprintEndingReminderService.DaysLeft(new DateOnly(2030, 1, 16), now.AddHours(-2), now, TimeZoneInfo.Utc));
        Assert.Equal(0, SprintEndingReminderService.DaysLeft(new DateOnly(2030, 1, 16), now.AddHours(-2), now.AddDays(1), TimeZoneInfo.Utc));
    }

    [Fact]
    public void an_hours_team_hears_item_counts_without_points()
    {
        var e = new SprintEndingSoon(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Sprint 3", new DateOnly(2030, 1, 15), 0, 1, 0);
        Assert.Equal("Sprint 3 ends today: 1 item still open.", SprintText.Ending(e, points: false).Message);
        Assert.Equal("Sprint 3 ends today: nothing is left open.", SprintText.Ending(e with { OpenItems = 0 }, points: true).Message);
        Assert.Equal("3 items, 2.5 points", SprintText.Amount(3, 2.5m, usesPoints: true));
        // Most sprints are already called "Sprint something".
        Assert.Equal("Sprint Hardening ends today: 1 item, 0 points still open.", SprintText.Ending(e with { Name = "Hardening" }, points: true).Message);
    }

    // --------------------------------------------------------------------------- helpers

    private sealed record Seed(OrganizationView Organization, Guid ProjectId, TeamView Team, AuthResponse Member, AuthResponse Outsider);

    // The digest sweeps scan across tenants, as Workers' admin connection does: they need appRole false.
    private Task<ApiTestContext> CreateAsync(RecordingRealtime realtime, bool appRole = true) =>
        ApiTestContext.CreateAsync(postgres, garage, "sprint_notifications", appRole: appRole,
            configure: settings => settings["Email:BaseUrl"] = "https://aictiq.test/",
            configureServices: services =>
            {
                services.AddOptions<NotificationEmailOptions>();
                services.AddSingleton<EmailTemplateRenderer>();
                services.AddScoped<NotificationEmailService>();
                services.AddScoped<SprintNoticePublisher>();
                services.AddSingleton<IUserRealtimePublisher>(realtime);
            });

    private static async Task<Seed> SeedAsync(ApiTestContext context, CancellationToken ct)
    {
        var organizationResponse = await context.Admin.PostAsJsonAsync("/api/v1/orgs",
            new CreateOrganizationRequest("Sprint news", Slug, null, null), ApiTestContext.Json, ct);
        organizationResponse.EnsureSuccessStatusCode();
        var organization = (await organizationResponse.Content.ReadFromJsonAsync<OrganizationView>(ApiTestContext.Json, ct))!;
        (await context.Admin.PostAsJsonAsync($"{Org}/projects",
            new CreateProjectRequest("Web", "WEB", null, ProjectVisibility.Organization, null, null), ApiTestContext.Json, ct)).EnsureSuccessStatusCode();
        var member = await context.RegisterAsync("sprint-member@test.local", "Tess", "Teammate");
        var outsider = await context.RegisterAsync("sprint-outsider@test.local", "Otto", "Outsider");
        await AddMemberAsync(context, organization.Id, member.User.Id, ct);
        await AddMemberAsync(context, organization.Id, outsider.User.Id, ct);
        var team = (await context.Admin.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/WEB/teams/", ApiTestContext.Json, ct))!.Single();
        var admin = await context.Admin.GetFromJsonAsync<SessionResponse>("/api/v1/auth/session", ApiTestContext.Json, ct);
        foreach (var userId in new[] { member.User.Id, admin!.Id })
            (await context.Admin.PutAsJsonAsync($"{Org}/projects/WEB/teams/{team.Id}/members/{userId}",
                new UpdateTeamMemberRequest(false, null), ApiTestContext.Json, ct)).EnsureSuccessStatusCode();
        team = (await context.Admin.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/WEB/teams/", ApiTestContext.Json, ct))!.Single();

        await using var connection = new NpgsqlConnection(context.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("SELECT project_id FROM tenancy.teams WHERE id = @team", connection);
        command.Parameters.AddWithValue("team", team.Id);
        var projectId = (Guid)(await command.ExecuteScalarAsync(ct))!;
        return new Seed(organization, projectId, team, member, outsider);
    }

    private static async Task AddMemberAsync(ApiTestContext context, Guid organizationId, string userId, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(context.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory)
            VALUES (@org, @user, @role, now(), false)
            """, connection);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("role", (int)OrgRole.Member);
        await command.ExecuteNonQueryAsync(ct);
        await TenancyCache.InvalidateAsync(
            context.Factory.Services.GetRequiredService<HybridCache>(),
            context.Factory.Services.GetRequiredService<NpgsqlDataSource>(),
            organizationId, Slug, ct);
    }

    private static async Task<SprintView> CreateSprintAsync(ApiTestContext context, Guid teamId, string name, string? goal,
        DateOnly startsOn, DateOnly endsOn, CancellationToken ct)
    {
        var response = await context.Admin.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest(name, goal, startsOn, endsOn), ApiTestContext.Json, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, ct))!;
    }

    private static async Task<WorkItemView> CreateItemAsync(ApiTestContext context, string title, decimal? points, CancellationToken ct)
    {
        var response = await context.Admin.PostAsJsonAsync($"{Org}/projects/WEB/items/",
            new CreateWorkItemRequest(WorkItemType.Story, title, null, null, null, null, null, null, points, null, null, null, null, null),
            ApiTestContext.Json, ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, ct))!;
    }

    private static async Task MoveAsync(ApiTestContext context, WorkItemView item, BulkItemSet set, CancellationToken ct)
    {
        var current = (await context.Admin.GetFromJsonAsync<WorkItemView>($"{Org}/items/{item.Key}", ApiTestContext.Json, ct))!;
        var response = await context.Admin.PostAsJsonAsync($"{Org}/projects/WEB/items/bulk",
            new BulkUpdateItemsRequest([item.Key], set, new Dictionary<string, uint> { [item.Key] = current.Version }), ApiTestContext.Json, ct);
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<BulkUpdateItemsResponse>(ApiTestContext.Json, ct))!.Results.Single();
        Assert.True(result.Status is >= 200 and < 300, result.Detail);
    }

    private static async Task SweepAsync(ApiTestContext context, DateTimeOffset now, CancellationToken ct)
    {
        var sweep = ActivatorUtilities.CreateInstance<SprintEndingReminderService>(context.Factory.Services,
            new FixedClock(now), NullLogger<SprintEndingReminderService>.Instance);
        await sweep.RunOnceAsync(ct);
    }

    private static async Task<List<TEvent>> EventsAsync<TEvent>(ApiTestContext context, Guid sprintId, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(context.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT payload::text FROM shared.outbox_messages
            WHERE type LIKE @type AND payload::text LIKE @sprint
            """, connection);
        command.Parameters.AddWithValue("type", $"%{typeof(TEvent).Name}%");
        command.Parameters.AddWithValue("sprint", $"%{sprintId}%");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var events = new List<TEvent>();
        while (await reader.ReadAsync(ct)) events.Add(JsonSerializer.Deserialize<TEvent>(reader.GetString(0))!);
        return events;
    }

    private static async Task HandleAsync<THandler, TEvent>(ApiTestContext context, TEvent domainEvent, CancellationToken ct)
        where THandler : IDomainEventHandler<TEvent> where TEvent : IDomainEvent
    {
        await using var scope = context.Factory.Services.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<THandler>(scope.ServiceProvider).HandleAsync(domainEvent, ct);
    }

    private sealed class RecordingRealtime : IUserRealtimePublisher
    {
        public List<(string UserId, string EventName)> Messages { get; } = [];
        public Task PublishToUserAsync(string userId, string eventName, object payload, CancellationToken cancellationToken = default)
        {
            Messages.Add((userId, eventName));
            return Task.CompletedTask;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
