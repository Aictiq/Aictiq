using System.Text.Json;
using Aictiq.Modules.Automation.Domain;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Persistence;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Aictiq.Modules.Automation;

/// <summary>
/// The AI software factory (phase 10): runners now; playbooks, runs and rules as their
/// tickets land.
/// </summary>
public sealed class AutomationDbContext(DbContextOptions<AutomationDbContext> options,
    IDomainEventDispatcher? dispatcher = null, ICurrentTenant? currentTenant = null)
    : ModuleDbContext(options, dispatcher, currentTenant)
{
    public const string SchemaName = "automation";

    /// <summary>The capabilities document round-trips in the wire's own casing, so a raw read of the column matches the API.</summary>
    internal static readonly JsonSerializerOptions CapabilitiesJson = new(JsonSerializerDefaults.Web);

    protected override string Schema => SchemaName;

    public DbSet<Runner> Runners => Set<Runner>();
    public DbSet<Playbook> Playbooks => Set<Playbook>();
    public DbSet<ProjectFactorySettings> ProjectSettings => Set<ProjectFactorySettings>();
    public DbSet<ProjectRepository> ProjectRepositories => Set<ProjectRepository>();
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<RunLogChunk> RunLogChunks => Set<RunLogChunk>();
    public DbSet<Rule> Rules => Set<Rule>();
    public DbSet<RuleFiring> RuleFirings => Set<RuleFiring>();
    public DbSet<ItemRefinement> Refinements => Set<ItemRefinement>();
    public DbSet<ProjectRefinementSettings> RefinementSettings => Set<ProjectRefinementSettings>();
    public DbSet<RunMention> RunMentions => Set<RunMention>();
    public DbSet<PlaybookStage> PlaybookStages => Set<PlaybookStage>();
    public DbSet<ChainStep> ChainSteps => Set<ChainStep>();
    public DbSet<FleetSettings> FleetSettings => Set<FleetSettings>();
    public DbSet<ProjectChatMessage> ProjectChatMessages => Set<ProjectChatMessage>();
    public DbSet<ProjectMemberRunner> MemberRunners => Set<ProjectMemberRunner>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Runner>(b =>
        {
            b.ToTable("runners");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.Name).HasMaxLength(Runner.MaxNameLength);
            b.Property(x => x.TokenHash).HasMaxLength(64);
            b.Property(x => x.TokenPrefix).HasMaxLength(RunnerCredential.PrefixLength);
            b.Property(x => x.RegisteredBy).HasMaxLength(450);
            b.PrimitiveCollection(x => x.Tags).HasDefaultValueSql("'{}'::text[]");
            b.Property(x => x.Capabilities)
                .HasColumnType("jsonb")
                .HasConversion(
                    value => value == null ? null : JsonSerializer.Serialize(value, CapabilitiesJson),
                    value => value == null ? null : JsonSerializer.Deserialize<RunnerCapabilities>(value, CapabilitiesJson),
                    new ValueComparer<RunnerCapabilities?>(
                        (left, right) => JsonSerializer.Serialize(left, CapabilitiesJson) == JsonSerializer.Serialize(right, CapabilitiesJson),
                        value => JsonSerializer.Serialize(value, CapabilitiesJson).GetHashCode(StringComparison.Ordinal),
                        value => value));

            // The secret is how an anonymous request finds its runner, so its hash is unique
            // across every organization - two rows claiming one would make that a guess.
            b.HasIndex(x => x.TokenHash).IsUnique().HasDatabaseName("ux_runners_token_hash");
            b.HasIndex(x => x.OrganizationId).HasDatabaseName("ix_runners_organization_id");
            // Unique (organization_id, lower(name)) among runners that still exist is raw SQL
            // in the migration: EF cannot index an expression.

            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_runners_name", "length(btrim(name)) BETWEEN 1 AND 100");
                t.HasCheckConstraint("ck_runners_token_prefix", "length(token_prefix) = 8");
                t.HasCheckConstraint("ck_runners_token_hash", "token_hash ~ '^[0-9A-F]{64}$'");
                // Deleting a runner is disabling it for good: a deleted runner that could
                // still authenticate would be the one thing the roster no longer shows.
                t.HasCheckConstraint("ck_runners_deleted_is_disabled", "deleted_at IS NULL OR disabled_at IS NOT NULL");
            });
        });

        modelBuilder.Entity<FleetSettings>(b =>
        {
            b.ToTable("fleet_settings");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.ScaleWebhookUrl).HasMaxLength(Domain.FleetSettings.MaxWebhookUrlLength);
            b.Property(x => x.ScaleWebhookSecretProtected).HasMaxLength(2000);
            b.Property(x => x.LastScaleCallError).HasMaxLength(Domain.FleetSettings.MaxWebhookErrorLength);
            b.Property(x => x.EnrollTokenHash).HasMaxLength(64);
            b.Property(x => x.EnrollTokenPrefix).HasMaxLength(8);
            b.HasIndex(x => x.OrganizationId).IsUnique().HasDatabaseName("ux_fleet_settings_organization_id");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_fleet_settings_scale_after", "scale_after_seconds BETWEEN 30 AND 86400");
                t.HasCheckConstraint("ck_fleet_settings_scale_cooldown", "scale_cooldown_seconds BETWEEN 60 AND 86400");
                t.HasCheckConstraint("ck_fleet_settings_webhook_secret",
                    "scale_webhook_url IS NULL OR scale_webhook_secret_protected IS NOT NULL");
            });
        });

        modelBuilder.Entity<Playbook>(b =>
        {
            b.ToTable("playbooks");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.Name).HasMaxLength(Playbook.MaxNameLength);
            b.Property(x => x.Harness).HasMaxLength(16);
            b.Property(x => x.CreatedBy).HasMaxLength(450);
            b.PrimitiveCollection(x => x.RequiredTags).HasDefaultValueSql("'{}'::text[]");
            JsonList(b.Property(x => x.RepositorySteps));
            b.HasIndex(x => x.ProjectId).HasDatabaseName("ix_playbooks_project_id");
            b.HasIndex(x => new { x.ProjectId, x.IsDefault }).IsUnique().HasFilter("is_default")
                .HasDatabaseName("ux_playbooks_default_project");
            b.ToTable(table =>
            {
                table.HasCheckConstraint("ck_playbooks_name", "length(btrim(name)) BETWEEN 1 AND 100");
                table.HasCheckConstraint("ck_playbooks_harness", "harness IN ('claude', 'codex', 'opencode', 'cursor', 'copilot')");
                table.HasCheckConstraint("ck_playbooks_max_minutes", "max_minutes BETWEEN 5 AND 720");
            });
        });

        modelBuilder.Entity<PlaybookStage>(b =>
        {
            b.ToTable("playbook_stages");
            // Deleting either playbook takes the link with it: a chain simply loses that stage.
            b.HasOne<Playbook>().WithMany().HasForeignKey(x => x.PlaybookId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Playbook>().WithMany().HasForeignKey(x => x.StagePlaybookId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.PlaybookId, x.StagePlaybookId }).IsUnique()
                .HasDatabaseName("ux_playbook_stages_playbook_stage");
            b.HasIndex(x => x.StagePlaybookId).HasDatabaseName("ix_playbook_stages_stage_playbook_id");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_playbook_stages_not_self", "playbook_id <> stage_playbook_id");
                t.HasCheckConstraint("ck_playbook_stages_position", "position BETWEEN 0 AND 9");
            });
        });

        modelBuilder.Entity<ChainStep>(b =>
        {
            b.ToTable("chain_steps");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.ItemKey).HasMaxLength(Run.MaxItemKeyLength);
            b.Property(x => x.DropReason).HasMaxLength(ChainStep.MaxDropReasonLength);
            b.Property(x => x.Kind).HasConversion<short>();
            b.Property(x => x.Status).HasConversion<short>();
            b.PrimitiveCollection(x => x.RepositoryAliases).HasDefaultValueSql("'{}'::text[]");
            b.PrimitiveCollection(x => x.WaitForMergeUrls).HasDefaultValueSql("'{}'::text[]");
            // The replay guard: a finished run hands over once, however often its finish is retried.
            b.HasIndex(x => x.AfterRunId).IsUnique().HasDatabaseName("ux_chain_steps_after_run");
            b.HasIndex(x => new { x.ItemId, x.CreatedAt }).HasFilter("status = 0")
                .HasDatabaseName("ix_chain_steps_pending");
            b.HasIndex(x => x.ProjectId).HasDatabaseName("ix_chain_steps_project_id");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_chain_steps_kind", "kind IN (0, 1, 2)");
                t.HasCheckConstraint("ck_chain_steps_status", "status BETWEEN 0 AND 2");
                t.HasCheckConstraint("ck_chain_steps_started", "(status = 1) = (run_id IS NOT NULL)");
                t.HasCheckConstraint("ck_chain_steps_decided", "(status = 0) = (decided_at IS NULL)");
            });
        });

        modelBuilder.Entity<ProjectFactorySettings>(b =>
        {
            b.ToTable("project_settings");
            b.Ignore(x => x.Id);
            b.HasKey(x => x.ProjectId);
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.RepoSource).HasConversion<short>();
            b.Property(x => x.RepoFullName).HasMaxLength(500);
            b.Property(x => x.DefaultBranch).HasMaxLength(255).HasDefaultValue("main");
            b.Property(x => x.LocalPathHint).HasMaxLength(2000);
            b.Property(x => x.DefaultAgentId).HasMaxLength(450);
            b.Property(x => x.PrimaryAlias).HasMaxLength(ProjectRepository.MaxAliasLength);
            b.Property(x => x.PrimaryWorkingDirectory).HasMaxLength(ProjectRepository.MaxWorkingDirectoryLength);
            b.ToTable(table =>
            {
                table.HasCheckConstraint("ck_project_settings_repo_source", "repo_source IN (0, 1)");
                table.HasCheckConstraint("ck_project_settings_github_repo", "repo_source <> 0 OR repo_full_name IS NOT NULL");
                table.HasCheckConstraint("ck_project_settings_default_branch", "length(btrim(default_branch)) BETWEEN 1 AND 255");
            });
        });

        modelBuilder.Entity<ProjectRepository>(b =>
        {
            b.ToTable("project_repositories");
            b.Property(x => x.Alias).HasMaxLength(ProjectRepository.MaxAliasLength);
            b.Property(x => x.RepoSource).HasConversion<short>();
            b.Property(x => x.RepoFullName).HasMaxLength(500);
            b.Property(x => x.DefaultBranch).HasMaxLength(255).HasDefaultValue("main");
            b.Property(x => x.LocalPathHint).HasMaxLength(2000);
            b.Property(x => x.WorkingDirectory).HasMaxLength(ProjectRepository.MaxWorkingDirectoryLength);
            b.HasIndex(x => new { x.ProjectId, x.Alias }).IsUnique().HasDatabaseName("ux_project_repositories_project_alias");
            b.ToTable(table =>
            {
                table.HasCheckConstraint("ck_project_repositories_repo_source", "repo_source IN (0, 1)");
                table.HasCheckConstraint("ck_project_repositories_github_repo", "repo_source <> 0 OR repo_full_name IS NOT NULL");
                table.HasCheckConstraint("ck_project_repositories_alias", "alias ~ '^[a-z0-9][a-z0-9._-]{0,39}$'");
                table.HasCheckConstraint("ck_project_repositories_default_branch", "length(btrim(default_branch)) BETWEEN 1 AND 255");
            });
        });

        modelBuilder.Entity<Run>(b =>
        {
            b.ToTable("runs");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.ItemKey).HasMaxLength(Run.MaxItemKeyLength);
            b.Property(x => x.AgentUserId).HasMaxLength(Run.MaxActorLength);
            b.Property(x => x.RequestedBy).HasMaxLength(Run.MaxActorLength);
            b.HasIndex(x => x.RuleId).HasDatabaseName("ix_runs_rule_id");
            b.Property(x => x.Harness).HasMaxLength(16);
            b.Property(x => x.BranchName).HasMaxLength(Run.MaxBranchNameLength);
            b.Property(x => x.OutcomeSummary).HasMaxLength(Run.MaxOutcomeSummaryLength);
            b.Property(x => x.PullRequestUrl).HasMaxLength(Run.MaxPullRequestUrlLength);
            b.Property(x => x.FailureReason).HasMaxLength(Run.MaxFailureReasonLength);
            b.Property(x => x.SessionId).HasMaxLength(Run.MaxSessionIdLength);
            b.Property(x => x.WorkspacePath).HasMaxLength(Run.MaxWorkspacePathLength);
            b.Property(x => x.Instruction).HasMaxLength(Run.MaxInstructionLength);
            b.Property(x => x.CostUsd).HasPrecision(12, 2);
            b.Property(x => x.Status).HasConversion<short>();
            b.Property(x => x.Kind).HasConversion<short>();
            b.Property(x => x.StageVerdict).HasConversion<short?>();
            b.Property(x => x.StageFindings).HasMaxLength(Run.MaxStageFindingsLength);
            b.PrimitiveCollection(x => x.RequiredTags).HasDefaultValueSql("'{}'::text[]");
            b.PrimitiveCollection(x => x.DeclinedRunnerIds).HasDefaultValueSql("'{}'::uuid[]");
            JsonList(b.Property(x => x.Repositories));
            b.PrimitiveCollection(x => x.RepositoryAliases).HasDefaultValueSql("'{}'::text[]");
            b.PrimitiveCollection(x => x.MissingRepositoryAliases).HasDefaultValueSql("'{}'::text[]");
            b.Ignore(x => x.CheckedOutRepositories);
            b.Property(x => x.WorkingDirectory).HasMaxLength(ProjectRepository.MaxWorkingDirectoryLength);
            b.Property(x => x.RepositoryPlan).HasColumnType("jsonb")
                .HasConversion(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<List<RepositoryStep>?, string?>(
                    value => value == null ? null : JsonSerializer.Serialize(value, CapabilitiesJson),
                    value => value == null ? null : JsonSerializer.Deserialize<List<RepositoryStep>>(value, CapabilitiesJson)),
                    new ValueComparer<List<RepositoryStep>?>(
                        (left, right) => JsonSerializer.Serialize(left, CapabilitiesJson) == JsonSerializer.Serialize(right, CapabilitiesJson),
                        value => JsonSerializer.Serialize(value, CapabilitiesJson).GetHashCode(StringComparison.Ordinal),
                        value => value == null ? null : value.ToList()));
            b.PrimitiveCollection(x => x.PullRequestUrls).HasDefaultValueSql("'{}'::text[]");
            // The run page and the chain find a graph's runs by its first one; only those runs are indexed.
            b.HasIndex(x => x.RepositoryRootRunId, "ix_runs_repository_root")
                .HasFilter("repository_root_run_id IS NOT NULL").HasDatabaseName("ix_runs_repository_root");

            b.HasIndex(x => new { x.ProjectId, x.QueuedAt }).HasDatabaseName("ix_runs_project_queued");
            b.HasIndex(x => new { x.OrganizationId, x.Status, x.QueuedAt }).HasDatabaseName("ix_runs_organization_status_queued");
            // Two distinct indexes on ItemId need distinct model names: a second HasIndex
            // keyed on properties alone would return the first index object and merge them.
            b.HasIndex(x => x.ItemId, "ix_runs_item").HasDatabaseName("ix_runs_item");
            // A work item carries at most one live run. The filter is what turns "no two
            // runs ever" into "no two live runs": a finished run frees the item for the next.
            b.HasIndex(x => x.ItemId, "ux_runs_item_live").IsUnique().HasFilter("status < 3")
                .HasDatabaseName("ux_runs_item_live");
            // A project chat has no item to hold, so its one question in flight per person is
            // its own index: a second ask while one is live collides here.
            b.HasIndex(x => new { x.ProjectId, x.RequestedBy }, "ux_runs_project_chat_live").IsUnique()
                .HasFilter("kind = 4 AND status < 3").HasDatabaseName("ux_runs_project_chat_live");
            // create_item finds a project-chat token's grant by the token: only those runs are indexed.
            b.HasIndex(x => x.AgentTokenId, "ix_runs_project_chat_token")
                .HasFilter("kind = 4 AND agent_token_id IS NOT NULL").HasDatabaseName("ix_runs_project_chat_token");
            // A failed run is continued at most once; a second continue is a newer run's to make.
            b.HasIndex(x => x.ContinuesRunId, "ux_runs_continues").IsUnique()
                .HasFilter("continues_run_id IS NOT NULL").HasDatabaseName("ux_runs_continues");
            // The sweeper's auto-continue scan: only the few runs that are due carry a value.
            b.HasIndex(x => x.AutoContinueDueAt, "ix_runs_auto_continue_due")
                .HasFilter("auto_continue_due_at IS NOT NULL").HasDatabaseName("ix_runs_auto_continue_due");

            // finished_at is set exactly when the status says the run is over - the
            // sweeper's claim statement and the endpoints cannot disagree.
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_runs_status", "status BETWEEN 0 AND 6");
                t.HasCheckConstraint("ck_runs_kind", "kind IN (0, 1, 2, 3, 4)");
                // Only a project-chat run has no item, and it always has a person who asked.
                t.HasCheckConstraint("ck_runs_item",
                    "(item_id IS NULL) = (kind = 4) AND (item_id IS NULL) = (item_key IS NULL) AND (kind <> 4 OR requested_by IS NOT NULL)");
                t.HasCheckConstraint("ck_runs_finished_status", "(finished_at IS NOT NULL) = (status >= 3)");
                t.HasCheckConstraint("ck_runs_max_minutes", "max_minutes BETWEEN 5 AND 720");
                t.HasCheckConstraint("ck_runs_auto_continues", "auto_continues BETWEEN 0 AND 2");
                // A run is dispatched by exactly one kind of actor. No FK from rule_id to
                // rules: a deleted rule must not rewrite or block the history of what it ran.
                t.HasCheckConstraint("ck_runs_requested_by_xor_rule",
                    "(requested_by IS NOT NULL) <> (rule_id IS NOT NULL)");
                // A comment's request carries its words, and a rework run its stage's findings;
                // nothing else does.
                t.HasCheckConstraint("ck_runs_trigger_instruction",
                    "(trigger_comment_id IS NULL) = (instruction IS NULL) OR rework_of_run_id IS NOT NULL");
                // A follow-up is a comment's, a chain stage's or a rework's - never a run's own idea.
                t.HasCheckConstraint("ck_runs_follow_up_trigger",
                    "follows_up_run_id IS NULL OR trigger_comment_id IS NOT NULL OR kind = 3 OR rework_of_run_id IS NOT NULL");
                // A stage run knows its chain and place in it; no other run does.
                t.HasCheckConstraint("ck_runs_stage",
                    "(kind = 3) = (chain_playbook_id IS NOT NULL AND stage_index IS NOT NULL)");
                t.HasCheckConstraint("ck_runs_stage_verdict", "stage_verdict IS NULL OR (kind = 3 AND stage_verdict IN (0, 1))");
            });
        });

        modelBuilder.Entity<RunMention>(b =>
        {
            b.ToTable("run_mentions");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.ItemKey).HasMaxLength(Run.MaxItemKeyLength);
            b.Property(x => x.AgentUserId).HasMaxLength(Run.MaxActorLength);
            b.Property(x => x.RequestedBy).HasMaxLength(Run.MaxActorLength);
            b.Property(x => x.RefusalReason).HasMaxLength(RunMention.MaxRefusalReasonLength);
            b.Property(x => x.Status).HasConversion<short>();
            // The replay guard: one request per comment and agent, however often the event arrives.
            b.HasIndex(x => new { x.CommentId, x.AgentUserId }).IsUnique()
                .HasDatabaseName("ux_run_mentions_comment_agent");
            // The queue: an item's waiting mentions, oldest first.
            b.HasIndex(x => new { x.ItemId, x.CreatedAt }).HasFilter("status = 0")
                .HasDatabaseName("ix_run_mentions_pending");
            b.HasIndex(x => x.ProjectId).HasDatabaseName("ix_run_mentions_project_id");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_run_mentions_status", "status BETWEEN 0 AND 2");
                t.HasCheckConstraint("ck_run_mentions_started", "(status = 1) = (run_id IS NOT NULL)");
                t.HasCheckConstraint("ck_run_mentions_decided", "(status = 0) = (decided_at IS NULL)");
            });
        });

        modelBuilder.Entity<RunLogChunk>(b =>
        {
            b.ToTable("run_log_chunks");
            b.Ignore(x => x.Id);
            b.HasKey(x => new { x.RunId, x.Seq });
            b.Property(x => x.Stream).HasConversion<short>();
            b.Property(x => x.Text).HasMaxLength(RunLogChunk.MaxTextLength);
            b.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_run_log_chunks_stream", "stream BETWEEN 0 AND 2");
                t.HasCheckConstraint("ck_run_log_chunks_seq", "seq >= 0");
            });
        });

        modelBuilder.Entity<Rule>(b =>
        {
            b.ToTable("rules");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.Name).HasMaxLength(Rule.MaxNameLength);
            b.Property(x => x.AgentUserId).HasMaxLength(Run.MaxActorLength);
            b.Property(x => x.CreatedBy).HasMaxLength(450);
            b.PrimitiveCollection(x => x.RequiredTags).HasDefaultValueSql("'{}'::text[]");
            b.HasIndex(x => x.ProjectId).HasDatabaseName("ix_rules_project_id");
            b.HasIndex(x => x.PlaybookId).HasDatabaseName("ix_rules_playbook_id");
            // RESTRICT: a playbook a rule uses cannot be deleted out from under it. The
            // endpoint turns the resulting FK violation into a friendly 409 up front, but
            // the constraint - not the check - is the guarantee (a race still 409s cleanly
            // through GlobalExceptionHandler).
            b.HasOne<Playbook>().WithMany().HasForeignKey(x => x.PlaybookId).OnDelete(DeleteBehavior.Restrict);
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_rules_name", "length(btrim(name)) BETWEEN 1 AND 100");
                t.HasCheckConstraint("ck_rules_agent_user_id", "length(btrim(agent_user_id)) BETWEEN 1 AND 64");
            });
            // Unique (project_id, lower(name)) is raw SQL in the migration: EF cannot index lower().
        });

        modelBuilder.Entity<RuleFiring>(b =>
        {
            b.ToTable("rule_firings");
            b.Ignore(x => x.Id);
            b.HasKey(x => new { x.RuleId, x.ItemId, x.EventId });
            b.Property(x => x.ItemKey).HasMaxLength(Run.MaxItemKeyLength);
            b.Property(x => x.SkipReason).HasMaxLength(RuleSkipReasons.MaxLength);
            b.HasIndex(x => new { x.RuleId, x.At }).HasDatabaseName("ix_rule_firings_rule_at");
            b.HasOne<Rule>().WithMany().HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Cascade);
            b.ToTable(t =>
            {
                // A firing started a run or says why it did not - never both. Neither is
                // the attempt in flight: RuleFiringHandler claims the row first and fills
                // one in before its transaction commits.
                t.HasCheckConstraint("ck_rule_firings_run_or_skip", "run_id IS NULL OR skip_reason IS NULL");
            });
        });

        modelBuilder.Entity<ItemRefinement>(b =>
        {
            b.ToTable("item_refinements");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.ItemKey).HasMaxLength(Run.MaxItemKeyLength);
            b.Property(x => x.Status).HasConversion<short>();
            b.Property(x => x.Summary).HasMaxLength(ItemRefinement.MaxSummaryLength);
            b.Property(x => x.RequestedBy).HasMaxLength(450);
            b.Property(x => x.ConfirmedBy).HasMaxLength(450);
            // One refinement per item: asking again picks up the same row and its answers.
            b.HasIndex(x => x.ItemId).IsUnique().HasDatabaseName("ux_item_refinements_item");
            b.HasIndex(x => x.ProjectId).HasDatabaseName("ix_item_refinements_project_id");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_item_refinements_status", "status BETWEEN 0 AND 4");
                t.HasCheckConstraint("ck_item_refinements_answers",
                    "cardinality(answered_questions) = cardinality(answers)");
                t.HasCheckConstraint("ck_item_refinements_confirmed",
                    "(status = 4) = (confirmed_at IS NOT NULL)");
            });
        });

        modelBuilder.Entity<ProjectChatMessage>(b =>
        {
            b.ToTable("project_chat_messages");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.UserId).HasMaxLength(Run.MaxActorLength);
            b.Property(x => x.Question).HasMaxLength(ProjectChat.MaxQuestionLength);
            b.Property(x => x.Answer).HasMaxLength(ProjectChat.MaxAnswerLength);
            b.Property(x => x.Error).HasMaxLength(ProjectChat.MaxErrorLength);
            b.Property(x => x.Status).HasConversion<short>();
            // A person's chat, oldest first: every read and the trim to the last pairs walk it.
            b.HasIndex(x => new { x.ProjectId, x.UserId, x.AskedAt }).HasDatabaseName("ix_project_chat_messages_owner");
            b.HasIndex(x => x.RunId).HasDatabaseName("ix_project_chat_messages_run");
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_project_chat_messages_status", "status BETWEEN 0 AND 4");
                t.HasCheckConstraint("ck_project_chat_messages_question", "length(btrim(question)) BETWEEN 1 AND 4000");
                t.HasCheckConstraint("ck_project_chat_messages_answered", "(status = 0) = (answered_at IS NULL)");
            });
        });

        modelBuilder.Entity<ProjectMemberRunner>(b =>
        {
            b.ToTable("member_runners");
            b.Property(x => x.UserId).HasMaxLength(Run.MaxActorLength);
            b.Property(x => x.AssignedBy).HasMaxLength(Run.MaxActorLength);
            // One runner per member; every dispatch a person starts looks theirs up.
            b.HasIndex(x => new { x.ProjectId, x.UserId }).IsUnique().HasDatabaseName("ux_member_runners_member");
            b.HasIndex(x => x.RunnerId).HasDatabaseName("ix_member_runners_runner");
            b.HasOne<Runner>().WithMany().HasForeignKey(x => x.RunnerId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProjectRefinementSettings>(b =>
        {
            b.ToTable("refinement_settings");
            b.Ignore(x => x.Id);
            b.HasKey(x => x.ProjectId);
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.AgentId).HasMaxLength(Run.MaxActorLength);
            b.Property(x => x.ProductDescription).HasMaxLength(ProjectRefinementSettings.MaxTextLength);
            b.Property(x => x.WritingInstructions).HasMaxLength(ProjectRefinementSettings.MaxTextLength);
            b.Property(x => x.NamingConventions).HasMaxLength(ProjectRefinementSettings.MaxTextLength);
            b.Property(x => x.Platforms).HasMaxLength(ProjectRefinementSettings.MaxTextLength);
            // A deleted playbook turns refinement off rather than blocking the delete.
            b.HasOne<Playbook>().WithMany().HasForeignKey(x => x.PlaybookId).OnDelete(DeleteBehavior.SetNull);
        });
    }

    /// <summary>A list kept as a jsonb array, compared by content so a changed element is saved.</summary>
    private static void JsonList<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<List<T>> property) =>
        property.HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb").HasConversion(
            value => JsonSerializer.Serialize(value, CapabilitiesJson),
            value => JsonSerializer.Deserialize<List<T>>(value, CapabilitiesJson) ?? new List<T>(),
            new ValueComparer<List<T>>(
                (left, right) => JsonSerializer.Serialize(left, CapabilitiesJson) == JsonSerializer.Serialize(right, CapabilitiesJson),
                value => JsonSerializer.Serialize(value, CapabilitiesJson).GetHashCode(StringComparison.Ordinal),
                value => value.ToList()));
}
