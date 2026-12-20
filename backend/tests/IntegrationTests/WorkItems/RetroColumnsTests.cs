using System.Net;
using System.Net.Http.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Persistence;
using Npgsql;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// A retro's columns: copied from a built-in template when it starts, its own from then on,
/// always 2 to 6, and changed only by its facilitator before writing starts. Also the phase
/// rule: forward only, skipping allowed, Done final.
/// </summary>
[Trait("Category", "Planning")]
public sealed class RetroColumnsTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    private const string Org = "/api/v1/orgs/work-items";

    /// <summary>
    /// Requests run as the row-level-security bound role, as in production, so the count
    /// trigger is exercised under RLS by every start and save. Raw SQL below runs on the admin
    /// connection unless it says otherwise.
    /// </summary>
    protected override bool AppRole => true;

    [Fact]
    public async Task the_built_in_templates_are_listed_with_the_default_first()
    {
        var templates = (await Client.GetFromJsonAsync<List<BuiltInRetroTemplate>>($"{Org}/retro-templates", ApiTestContext.Json, CancellationToken))!;

        Assert.Equal(["went-well", "start-stop-continue", "mad-sad-glad", "four-ls"], templates.Select(x => x.Key));
        Assert.Equal(["Liked", "Learned", "Lacked", "Longed for"], templates.Single(x => x.Key == "four-ls").Columns);
    }

    [Fact]
    public async Task a_retro_s_columns_are_its_own_copies_of_the_template()
    {
        var team = await DefaultTeamAsync();
        var first = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        var a = await StartRetroAsync(first.Id, "start-stop-continue");
        (await Client.PostAsJsonAsync($"{Org}/sprints/{first.Id}/complete",
            new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true), ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var second = await StartedSprintAsync(team.Id, new DateOnly(2040, 2, 1));
        var b = await StartRetroAsync(second.Id, "start-stop-continue");
        Assert.Equal(["Start", "Stop", "Continue"], a.Columns.Select(x => x.Name));
        Assert.Equal([0, 1, 2], a.Columns.Select(x => x.Position));
        Assert.Empty(a.Columns.Select(x => x.Id).Intersect(b.Columns.Select(x => x.Id)));

        // Rename one, drop one, add one, and reorder: in A only.
        var renamed = await ReplaceAsync(a.Id, a.Version,
            new(null, "  Keep doing  "), new(a.Columns[0].Id, "Begin"), new(a.Columns[1].Id, "Stop"));
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var changed = (await renamed.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(["Keep doing", "Begin", "Stop"], changed.Columns.Select(x => x.Name));
        Assert.Equal([0, 1, 2], changed.Columns.Select(x => x.Position));
        Assert.Equal((a.Columns[0].Id, a.Columns[1].Id), (changed.Columns[1].Id, changed.Columns[2].Id));
        Assert.NotEqual(a.Version, changed.Version);

        var untouched = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{b.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(b.Columns.Select(x => (x.Id, x.Name, x.Position)), untouched.Columns.Select(x => (x.Id, x.Name, x.Position)));
        Assert.Equal(3L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_columns WHERE retro_id = @id", a.Id))!);
    }

    [Fact]
    public async Task an_unknown_template_is_refused_and_starts_nothing()
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));

        var response = await Client.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/retro", new StartRetroRequest("lean-coffee"), ApiTestContext.Json, CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retros WHERE sprint_id = @id", sprint.Id))!);
    }

    [Fact]
    public async Task a_retro_has_two_to_six_columns_with_names_up_to_sixty_characters()
    {
        var retro = await NewRetroAsync();
        var keep = retro.Columns[0].Id;

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReplaceAsync(retro.Id, retro.Version, new RetroColumnInput(keep, "Alone"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReplaceAsync(retro.Id, retro.Version,
            [.. Enumerable.Range(1, 7).Select(n => new RetroColumnInput(null, $"Column {n}"))])).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReplaceAsync(retro.Id, retro.Version,
            new(keep, new string('x', 61)), new(null, "Other"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReplaceAsync(retro.Id, retro.Version, new(keep, "   "), new(null, "Other"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReplaceAsync(retro.Id, retro.Version, new(keep, "Same"), new(null, "same"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReplaceAsync(retro.Id, retro.Version, new(keep, "One"), new(keep, "Two"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ReplaceAsync(retro.Id, retro.Version, new(keep, "One"), new(Guid.NewGuid(), "Two"))).StatusCode);

        // The limits themselves are fine.
        var sixty = new string('y', 60);
        var six = await ReplaceAsync(retro.Id, retro.Version, [new(keep, sixty), .. Enumerable.Range(2, 5).Select(n => new RetroColumnInput(null, $"Column {n}"))]);
        Assert.Equal(HttpStatusCode.OK, six.StatusCode);
        retro = (await six.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(6, retro.Columns.Count);
        Assert.Equal(sixty, retro.Columns[0].Name);
        var two = await ReplaceAsync(retro.Id, retro.Version, new(retro.Columns[5].Id, "Last"), new(keep, "First"));
        Assert.Equal(HttpStatusCode.OK, two.StatusCode);
        Assert.Equal(["Last", "First"], (await two.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!.Columns.Select(x => x.Name));
    }

    [Fact]
    public async Task the_database_refuses_a_retro_with_too_few_or_too_many_columns()
    {
        var retro = await NewRetroAsync();
        retro = (await (await ReplaceAsync(retro.Id, retro.Version, new(retro.Columns[0].Id, "One"), new(retro.Columns[1].Id, "Two")))
            .Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;

        // The admin connection bypasses RLS, so this is the trigger's own refusal.
        var tooFew = await Assert.ThrowsAsync<PostgresException>(() =>
            ScalarAsync("DELETE FROM work.retro_columns WHERE id = @id", retro.Columns[0].Id));
        Assert.Equal((PostgresErrorCodes.RaiseException, DatabaseSignals.RetroColumnCount), (tooFew.SqlState, tooFew.MessageText));
        // As the application role, bound by RLS, the trigger still finds its retro and refuses:
        // a retro hidden from it would skip the check instead.
        var tooFewAsApp = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppRoleAsync("DELETE FROM work.retro_columns WHERE id = @id", retro.Columns[0].Id));
        Assert.Equal(DatabaseSignals.RetroColumnCount, tooFewAsApp.MessageText);
        Assert.Equal(2L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_columns WHERE retro_id = @id", retro.Id))!);

        // Six is the most, however they arrive.
        await ScalarAsync("""
            INSERT INTO work.retro_columns (id, organization_id, retro_id, name, position)
            SELECT gen_random_uuid(), organization_id, id, 'Extra ' || n, 1 + n FROM work.retros, generate_series(1, 4) AS n WHERE id = @id
            """, retro.Id);
        var tooMany = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync("""
            INSERT INTO work.retro_columns (id, organization_id, retro_id, name, position)
            SELECT gen_random_uuid(), organization_id, id, 'Seventh', 6 FROM work.retros WHERE id = @id
            """, retro.Id));
        Assert.Equal(DatabaseSignals.RetroColumnCount, tooMany.MessageText);

        // A deleted retro takes its columns with it, and the count does not stand in the way.
        await ScalarAsync("DELETE FROM work.retros WHERE id = @id", retro.Id);
        Assert.Equal(0L, (long)(await ScalarAsync("SELECT count(*) FROM work.retro_columns WHERE retro_id = @id", retro.Id))!);
    }

    [Fact]
    public async Task only_the_facilitator_changes_columns_and_only_before_writing_starts()
    {
        var retro = await NewRetroAsync();
        var columns = retro.Columns.Select(x => new RetroColumnInput(x.Id, x.Name + "!")).ToArray();

        var member = await JoinWithIdAsync(OrgRole.Member);
        using (var memberClient = member.Client)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await ReplaceByAsync(memberClient, retro.Id, retro.Version, columns)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await MoveAsync(retro.Id, RetroPhase.Write, retro.Version, memberClient)).StatusCode);
        }

        // A stale version is a conflict, not an overwrite.
        Assert.Equal(HttpStatusCode.Conflict, (await ReplaceAsync(retro.Id, retro.Version - 1, columns)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await MoveAsync(retro.Id, RetroPhase.Write, retro.Version - 1)).StatusCode);

        var writing = await MoveAsync(retro.Id, RetroPhase.Write, retro.Version);
        Assert.Equal(HttpStatusCode.OK, writing.StatusCode);
        retro = (await writing.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(RetroPhase.Write, retro.Phase);

        var late = await ReplaceAsync(retro.Id, retro.Version, columns);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Contains("retro-phase", await late.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal(["Went well", "To improve", "Actions"],
            (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!.Columns.Select(x => x.Name));
    }

    [Fact]
    public async Task another_organization_cannot_change_a_retro_s_columns_or_phase()
    {
        var retro = await NewRetroAsync();
        var columns = retro.Columns.Select(x => new RetroColumnInput(x.Id, "Taken over " + x.Position)).ToArray();
        var strangerAuth = await Context.RegisterAsync($"stranger-{Guid.NewGuid():N}@test.local");
        using var stranger = Context.ClientFor(strangerAuth);
        var slug = $"other-{Guid.NewGuid():N}"[..14];
        (await stranger.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Elsewhere", slug, null, null), ApiTestContext.Json, CancellationToken))
            .EnsureSuccessStatusCode();

        // Through their own organization, and through this one, which they do not belong to.
        foreach (var org in new[] { $"/api/v1/orgs/{slug}", Org })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PutAsJsonAsync($"{org}/retros/{retro.Id}/columns",
                new ReplaceRetroColumnsRequest(columns, retro.Version), ApiTestContext.Json, CancellationToken)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"{org}/retros/{retro.Id}/phase",
                new MoveRetroPhaseRequest(RetroPhase.Write, retro.Version), ApiTestContext.Json, CancellationToken)).StatusCode);
        }

        var after = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.Equal((RetroPhase.Setup, retro.Version), (after.Phase, after.Version));
        Assert.Equal(retro.Columns.Select(x => x.Name), after.Columns.Select(x => x.Name));
    }

    [Fact]
    public async Task phases_move_forward_only_and_done_is_final()
    {
        var retro = await NewRetroAsync();
        await ScalarAsync("UPDATE work.retros SET timer_ends_at = now() + interval '5 minutes', timer_seconds = 300 WHERE id = @id", retro.Id);
        retro = (await Client.GetFromJsonAsync<RetroBoardView>($"{Org}/retros/{retro.Id}", ApiTestContext.Json, CancellationToken))!;
        Assert.NotNull(retro.Timer);

        // Same phase and unknown phases are refused; skipping ahead is allowed and ends the timer.
        Assert.Equal(HttpStatusCode.Conflict, (await MoveAsync(retro.Id, RetroPhase.Setup, retro.Version)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await MoveAsync(retro.Id, (RetroPhase)9, retro.Version)).StatusCode);
        retro = await MovedAsync(retro, RetroPhase.Group);
        Assert.Null(retro.Timer);
        Assert.Null(await ScalarAsync("SELECT completed_at FROM work.retros WHERE id = @id", retro.Id));

        var back = await MoveAsync(retro.Id, RetroPhase.Write, retro.Version);
        Assert.Equal(HttpStatusCode.Conflict, back.StatusCode);
        Assert.Contains("retro-phase", await back.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);

        retro = await MovedAsync(retro, RetroPhase.Done);
        Assert.Equal(RetroReadOnlyReason.Done, retro.Viewer.ReadOnlyReason);
        Assert.NotNull(await ScalarAsync("SELECT completed_at FROM work.retros WHERE id = @id", retro.Id));

        foreach (var response in new[]
        {
            await MoveAsync(retro.Id, RetroPhase.Discuss, retro.Version),
            await ReplaceAsync(retro.Id, retro.Version, [.. retro.Columns.Select(x => new RetroColumnInput(x.Id, x.Name))]),
        })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("retro-done", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        }
    }

    private async Task<RetroBoardView> MovedAsync(RetroBoardView retro, RetroPhase phase)
    {
        var response = await MoveAsync(retro.Id, phase, retro.Version);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        var moved = (await response.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(phase, moved.Phase);
        return moved;
    }

    private Task<HttpResponseMessage> MoveAsync(Guid retroId, RetroPhase phase, uint version, HttpClient? client = null) =>
        (client ?? Client).PostAsJsonAsync($"{Org}/retros/{retroId}/phase", new MoveRetroPhaseRequest(phase, version), ApiTestContext.Json, CancellationToken);

    private Task<HttpResponseMessage> ReplaceAsync(Guid retroId, uint version, params RetroColumnInput[] columns) =>
        ReplaceByAsync(Client, retroId, version, columns);

    private Task<HttpResponseMessage> ReplaceByAsync(HttpClient client, Guid retroId, uint version, RetroColumnInput[] columns) =>
        client.PutAsJsonAsync($"{Org}/retros/{retroId}/columns", new ReplaceRetroColumnsRequest(columns, version), ApiTestContext.Json, CancellationToken);

    private async Task<RetroBoardView> NewRetroAsync()
    {
        var team = await DefaultTeamAsync();
        var sprint = await StartedSprintAsync(team.Id, new DateOnly(2040, 1, 1));
        return await StartRetroAsync(sprint.Id, null);
    }

    private async Task<RetroBoardView> StartRetroAsync(Guid sprintId, string? template)
    {
        var response = await Client.PostAsJsonAsync($"{Org}/sprints/{sprintId}/retro", new StartRetroRequest(template), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<RetroBoardView>(ApiTestContext.Json, CancellationToken))!;
    }

    private async Task<TeamView> DefaultTeamAsync() =>
        (await Client.GetFromJsonAsync<List<TeamView>>($"{Org}/projects/{Project.Key}/teams/", ApiTestContext.Json, CancellationToken))!.Single(x => x.IsDefault);

    private async Task<SprintView> StartedSprintAsync(Guid teamId, DateOnly startsOn)
    {
        var response = await Client.PostAsJsonAsync($"{Org}/teams/{teamId}/sprints",
            new CreateSprintRequest("Sprint", null, startsOn, startsOn.AddDays(14)), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        var sprint = (await response.Content.ReadFromJsonAsync<SprintView>(ApiTestContext.Json, CancellationToken))!;
        (await Client.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, CancellationToken)).EnsureSuccessStatusCode();
        return sprint;
    }

    private async Task<(string UserId, HttpClient Client)> JoinWithIdAsync(OrgRole role)
    {
        var auth = await Context.RegisterAsync($"retro-columns-{role}-{Guid.NewGuid():N}@test.local".ToLowerInvariant());
        await using (var connection = new NpgsqlConnection(Context.ConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using var command = new NpgsqlCommand(
                "INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory) VALUES (@org, @user, @role, now(), false)", connection);
            command.Parameters.AddWithValue("org", Organization.Id);
            command.Parameters.AddWithValue("user", auth.User.Id);
            command.Parameters.AddWithValue("role", (short)role);
            await command.ExecuteNonQueryAsync(CancellationToken);
        }
        return (auth.User.Id, Context.ClientFor(auth));
    }

    /// <summary>Runs SQL as <c>aictiq_app</c> in this organization, the way the API's own statements run.</summary>
    private async Task AsAppRoleAsync(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using (var role = new NpgsqlCommand("SET ROLE aictiq_app; SELECT set_config('app.org_id', @org, false);", connection))
        {
            role.Parameters.AddWithValue("org", Organization.Id.ToString());
            await role.ExecuteNonQueryAsync(CancellationToken);
        }
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    private async Task<object?> ScalarAsync(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        var value = await command.ExecuteScalarAsync(CancellationToken);
        return value is DBNull ? null : value;
    }
}
