using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Aictiq.SharedKernel;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Persistence;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems;

public sealed class WorkItemsDbContext(DbContextOptions<WorkItemsDbContext> options,
    IDomainEventDispatcher? dispatcher = null, ICurrentTenant? currentTenant = null, ICurrentUser? currentUser = null)
    : ModuleDbContext(options, dispatcher, currentTenant)
{
    private static readonly JsonSerializerOptions BoardJson = new(JsonSerializerDefaults.Web);
    protected override string Schema => "work";
    public DbSet<Workflow> Workflows => Set<Workflow>();
    public DbSet<WorkflowState> WorkflowStates => Set<WorkflowState>();
    public DbSet<WorkflowTransition> WorkflowTransitions => Set<WorkflowTransition>();
    public DbSet<WorkItem> Items => Set<WorkItem>();
    public DbSet<ProjectSequence> ProjectSequences => Set<ProjectSequence>();
    public DbSet<ItemTemplate> ItemTemplates => Set<ItemTemplate>();
    public DbSet<SavedView> SavedViews => Set<SavedView>();
    public DbSet<ItemHistory> ItemHistory => Set<ItemHistory>();
    public DbSet<Label> Labels => Set<Label>();
    public DbSet<ItemLabel> ItemLabels => Set<ItemLabel>();
    public DbSet<ItemRelation> ItemRelations => Set<ItemRelation>();
    public DbSet<ItemLink> ItemLinks => Set<ItemLink>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<CommentRevision> CommentRevisions => Set<CommentRevision>();
    public DbSet<CommentReaction> CommentReactions => Set<CommentReaction>();
    public DbSet<ItemWatcher> ItemWatchers => Set<ItemWatcher>();
    public DbSet<Sprint> Sprints => Set<Sprint>();
    public DbSet<SprintScopeLog> SprintScopeLog => Set<SprintScopeLog>();
    public DbSet<SprintCapacity> SprintCapacities => Set<SprintCapacity>();
    public DbSet<Retro> Retros => Set<Retro>();
    public DbSet<RetroColumn> RetroColumns => Set<RetroColumn>();
    public DbSet<RetroCard> RetroCards => Set<RetroCard>();
    public DbSet<RetroGroup> RetroGroups => Set<RetroGroup>();
    public DbSet<RetroVote> RetroVotes => Set<RetroVote>();
    public DbSet<RetroAction> RetroActions => Set<RetroAction>();
    public DbSet<RetroTemplate> RetroTemplates => Set<RetroTemplate>();
    public DbSet<RetroMood> RetroMoods => Set<RetroMood>();
    public DbSet<RetroComment> RetroComments => Set<RetroComment>();
    public DbSet<RetroReaction> RetroReactions => Set<RetroReaction>();
    public DbSet<Board> Boards => Set<Board>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<CsvImportJob> CsvImportJobs => Set<CsvImportJob>();
    public DbSet<JiraImportJob> JiraImportJobs => Set<JiraImportJob>();
    public DbSet<ArchiveExportJob> ArchiveExportJobs => Set<ArchiveExportJob>();
    public DbSet<ArchiveImportJob> ArchiveImportJobs => Set<ArchiveImportJob>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Workflow>(b =>
        {
            b.ToTable("workflows"); b.Property(x => x.Name).HasMaxLength(100); b.Property(x => x.Version).IsRowVersion();
            b.HasIndex(x => new { x.OrganizationId, x.ProjectId, x.Name }).IsUnique();
            b.HasIndex(x => new { x.ProjectId, x.IsDefault }).IsUnique().HasFilter("is_default").HasDatabaseName("ux_workflows_default_project");
            b.HasIndex(x => x.ProjectId);
        });
        modelBuilder.Entity<WorkflowState>(b =>
        {
            b.ToTable("workflow_states"); b.Property(x => x.Name).HasMaxLength(100); b.Property(x => x.Category).HasConversion<short>(); b.Property(x => x.Color).HasMaxLength(9);
            b.HasIndex(x => new { x.WorkflowId, x.Name }).IsUnique().HasDatabaseName("ux_workflow_states_name");
            b.HasIndex(x => new { x.WorkflowId, x.IsInitial }).IsUnique().HasFilter("is_initial").HasDatabaseName("ux_workflow_states_initial");
            b.HasOne<Workflow>().WithMany(x => x.States).HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<WorkflowTransition>(b =>
        {
            b.ToTable("workflow_transitions");
            b.HasIndex(x => new { x.WorkflowId, x.FromStateId, x.ToStateId }).IsUnique();
            b.HasOne<Workflow>().WithMany(x => x.Transitions).HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<WorkflowState>().WithMany().HasForeignKey(x => x.FromStateId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<WorkflowState>().WithMany().HasForeignKey(x => x.ToStateId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<WorkItem>(b =>
        {
            b.ToTable("items"); b.Property(x => x.Version).IsRowVersion(); b.Property(x => x.ProjectKey).HasMaxLength(12); b.Property(x => x.Title).HasMaxLength(500); b.Property(x => x.Resolution).HasMaxLength(64); b.Property(x => x.Rank).HasMaxLength(256); b.Property(x => x.ExternalRef).HasMaxLength(256); b.Property(x => x.AssigneeId).HasMaxLength(64); b.Property(x => x.CreatedBy).HasMaxLength(64); b.Property(x => x.ClaimedBy).HasMaxLength(64);
            b.Property(x => x.Search).HasColumnType("tsvector").HasComputedColumnSql("""
                setweight(to_tsvector('english', coalesce(title, '')), 'A') ||
                setweight(to_tsvector('simple', coalesce(title, '')), 'A') ||
                setweight(to_tsvector('english', coalesce(project_key || '-' || number::text, '')), 'A') ||
                setweight(to_tsvector('simple', coalesce(project_key || '-' || number::text, '')), 'A') ||
                setweight(to_tsvector('english', coalesce(label_search, '')), 'B') ||
                setweight(to_tsvector('simple', coalesce(label_search, '')), 'B') ||
                setweight(to_tsvector('english', coalesce(description_markdown, '')), 'C') ||
                setweight(to_tsvector('simple', coalesce(description_markdown, '')), 'C')
                """, stored: true);
            b.Property(x => x.Type).HasConversion<short>(); b.Property(x => x.Priority).HasConversion<short>();
            b.Property(x => x.EstimateHours).HasPrecision(6, 2); b.Property(x => x.RemainingHours).HasPrecision(6, 2); b.Property(x => x.CompletedHours).HasPrecision(6, 2);
            b.Ignore(x => x.LoggedHours);
            b.HasIndex(x => new { x.OrganizationId, x.ProjectId, x.Number }).IsUnique();
            // Items are addressed by their human key far more often than by project id - item
            // detail and every MCP tool taking a `project` argument carry project_key, which the
            // unique index above cannot serve (a seq scan of all 100k rows).
            b.HasIndex(x => new { x.OrganizationId, x.ProjectKey, x.Number }).HasDatabaseName("ix_items_organization_id_project_key_number");
            b.HasIndex(x => new { x.ProjectId, x.ExternalRef }).IsUnique().HasFilter("external_ref IS NOT NULL").HasDatabaseName("ux_items_project_external_ref"); b.HasIndex(x => new { x.ProjectId, x.Rank }).HasDatabaseName("ix_items_project_rank"); b.HasIndex(x => new { x.ProjectId, x.StateId }); b.HasIndex(x => new { x.TeamId, x.BoardColumnId, x.Rank }).HasDatabaseName("ix_items_team_board_column_rank"); b.HasIndex(x => new { x.TeamId, x.SprintId }); b.HasIndex(x => x.AssigneeId); b.HasIndex(x => x.ParentId);
            b.HasOne<WorkflowState>().WithMany().HasForeignKey(x => x.StateId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
            b.ToTable(t => { t.HasCheckConstraint("ck_items_title_not_blank", "length(btrim(title)) > 0"); t.HasCheckConstraint("ck_items_parent_not_self", "parent_id IS NULL OR parent_id <> id"); t.HasCheckConstraint("ck_items_hours_nonnegative", "(estimate_hours IS NULL OR estimate_hours >= 0) AND (remaining_hours IS NULL OR remaining_hours >= 0) AND (completed_hours IS NULL OR completed_hours >= 0)"); t.HasCheckConstraint("ck_items_hours_task_or_bug", "type IN (3, 4) OR (estimate_hours IS NULL AND remaining_hours IS NULL AND completed_hours IS NULL)"); });
        });
        modelBuilder.Entity<CsvImportJob>(b =>
        {
            b.ToTable("csv_import_jobs");
            b.Property(x => x.ProjectKey).HasMaxLength(12); b.Property(x => x.RequestedBy).HasMaxLength(64);
            b.Property(x => x.Status).HasConversion<short>(); b.PrimitiveCollection(x => x.Errors).HasColumnType("text[]");
            b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("ix_csv_import_jobs_status_created_at");
            b.HasIndex(x => x.ProjectId);
        });
        modelBuilder.Entity<JiraImportJob>(b =>
        {
            b.ToTable("jira_import_jobs");
            b.Property(x => x.ProjectKey).HasMaxLength(12); b.Property(x => x.OrganizationSlug).HasMaxLength(64); b.Property(x => x.RequestedBy).HasMaxLength(64);
            b.Property(x => x.SiteUrl).HasMaxLength(255); b.Property(x => x.Email).HasMaxLength(320); b.Property(x => x.JiraProjectKey).HasMaxLength(255); b.Property(x => x.JiraProjectName).HasMaxLength(255);
            b.Property(x => x.Status).HasConversion<short>();
            // Replaced, never mutated in place: a converted collection is compared by reference.
            b.Property(x => x.IssueTypeMap).HasColumnType("jsonb").HasConversion(
                map => JsonSerializer.Serialize(map, BoardJson), json => JsonSerializer.Deserialize<Dictionary<string, WorkItemType>>(json, BoardJson)!);
            b.Property(x => x.StatusMap).HasColumnType("jsonb").HasConversion(
                map => JsonSerializer.Serialize(map, BoardJson), json => JsonSerializer.Deserialize<Dictionary<string, Guid>>(json, BoardJson)!);
            b.Property(x => x.Failures).HasColumnType("jsonb").HasConversion(
                failures => JsonSerializer.Serialize(failures, BoardJson), json => JsonSerializer.Deserialize<List<JiraImportFailure>>(json, BoardJson)!);
            b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("ix_jira_import_jobs_status_created_at");
            b.HasIndex(x => new { x.ProjectId, x.CreatedAt });
        });
        modelBuilder.Entity<ArchiveExportJob>(b =>
        {
            b.ToTable("archive_export_jobs");
            b.Property(x => x.Scope).HasConversion<short>(); b.Property(x => x.Status).HasConversion<short>();
            b.Property(x => x.ProjectKey).HasMaxLength(12); b.Property(x => x.OrganizationSlug).HasMaxLength(64); b.Property(x => x.RequestedBy).HasMaxLength(64);
            b.Property(x => x.ObjectKey).HasMaxLength(1024); b.Property(x => x.FileName).HasMaxLength(255); b.Property(x => x.Error).HasMaxLength(2000);
            b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("ix_archive_export_jobs_status_created_at");
            b.HasIndex(x => new { x.OrganizationId, x.RequestedBy, x.CreatedAt });
            b.HasIndex(x => x.ExpiresAt).HasFilter("object_key IS NOT NULL");
        });
        modelBuilder.Entity<ArchiveImportJob>(b =>
        {
            b.ToTable("archive_import_jobs");
            b.Property(x => x.Scope).HasConversion<short>(); b.Property(x => x.Status).HasConversion<short>();
            b.Property(x => x.OrganizationSlug).HasMaxLength(64); b.Property(x => x.RequestedBy).HasMaxLength(64);
            b.Property(x => x.FileName).HasMaxLength(255); b.Property(x => x.ObjectKey).HasMaxLength(1024);
            b.Property(x => x.SourceOrganization).HasMaxLength(200); b.Property(x => x.Error).HasMaxLength(2000);
            // Replaced, never mutated in place: a converted collection is compared by reference.
            b.Property(x => x.Projects).HasColumnType("jsonb").HasConversion(
                projects => JsonSerializer.Serialize(projects, BoardJson), json => JsonSerializer.Deserialize<List<ArchiveImportProject>>(json, BoardJson)!);
            b.Property(x => x.Failures).HasColumnType("jsonb").HasConversion(
                failures => JsonSerializer.Serialize(failures, BoardJson), json => JsonSerializer.Deserialize<List<ArchiveImportFailure>>(json, BoardJson)!);
            b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("ix_archive_import_jobs_status_created_at");
            b.HasIndex(x => new { x.OrganizationId, x.CreatedAt });
        });
        modelBuilder.Entity<ProjectSequence>(b => { b.ToTable("project_sequences"); b.Ignore(x => x.Id); b.HasKey(x => x.ProjectId); b.Property(x => x.TemplatesSeeded).HasDefaultValue(false); });
        modelBuilder.Entity<ItemTemplate>(b =>
        {
            b.ToTable("item_templates");
            b.Property(x => x.Type).HasConversion<short>(); b.Property(x => x.Name).HasMaxLength(100);
            b.PrimitiveCollection(x => x.DefaultLabelIds).HasColumnType("uuid[]"); b.Property(x => x.DefaultPriority).HasConversion<short>();
            b.Property(x => x.Version).IsRowVersion();
            b.HasIndex(x => new { x.OrganizationId, x.ProjectId, x.Name }).IsUnique().HasDatabaseName("ux_item_templates_name");
            b.HasIndex(x => new { x.ProjectId, x.Type, x.IsDefault }).IsUnique().HasFilter("is_default").HasDatabaseName("ux_item_templates_default_type");
            b.ToTable(t => t.HasCheckConstraint("ck_item_templates_name_not_blank", "length(btrim(name)) > 0"));
        });
        modelBuilder.Entity<SavedView>(b =>
        {
            b.ToTable("saved_views");
            b.Property(x => x.OwnerId).HasMaxLength(64);
            b.Property(x => x.Name).HasMaxLength(100);
            b.Property(x => x.Filter).HasMaxLength(2048);
            b.Property(x => x.Sort).HasMaxLength(64);
            b.PrimitiveCollection(x => x.Columns).HasColumnType("text[]");
            b.Property(x => x.Version).IsRowVersion();
            b.HasIndex(x => new { x.ProjectId, x.IsShared, x.Name });
            b.HasIndex(x => new { x.ProjectId, x.OwnerId, x.Name }).IsUnique().HasDatabaseName("ux_saved_views_owner_name");
            b.ToTable(t => t.HasCheckConstraint("ck_saved_views_name_not_blank", "length(btrim(name)) > 0"));
        });
        modelBuilder.Entity<ItemHistory>(b => { b.ToTable("item_history"); b.Property(x => x.ActorId).HasMaxLength(64); b.Property(x => x.Field).HasMaxLength(64); b.HasIndex(x => new { x.ItemId, x.At }); b.HasIndex(x => x.EventId); b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade); });
        modelBuilder.Entity<Label>(b =>
        {
            b.ToTable("labels"); b.Property(x => x.Name).HasMaxLength(50); b.Property(x => x.Color).HasMaxLength(7); b.Property(x => x.Description).HasMaxLength(280); b.Property(x => x.Group).HasColumnName("group_name").HasMaxLength(50); b.Property(x => x.Version).IsRowVersion();
            b.HasIndex(x => x.ProjectId);
            // (organization_id, project_id, lower(name)) is unique but EF's HasIndex only
            // takes columns, so the real guarantee is the raw-SQL index in the migration -
            // this fluent config exists only to declare the CLR shape.
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_labels_name_not_blank", "length(btrim(name)) > 0 AND length(name) <= 50");
                t.HasCheckConstraint("ck_labels_color_format", "color IS NULL OR color ~ '^#[0-9A-Fa-f]{6}$'");
                t.HasCheckConstraint("ck_labels_group_not_blank", "group_name IS NULL OR length(btrim(group_name)) > 0");
            });
        });
        modelBuilder.Entity<ItemLabel>(b =>
        {
            b.ToTable("item_labels"); b.Ignore(x => x.Id); b.HasKey(x => new { x.ItemId, x.LabelId });
            b.Property(x => x.AddedBy).HasMaxLength(64);
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Label>().WithMany().HasForeignKey(x => x.LabelId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => x.LabelId);
        });
        modelBuilder.Entity<ItemRelation>(b =>
        {
            b.ToTable("item_relations"); b.Ignore(x => x.Id); b.HasKey(x => new { x.SourceId, x.TargetId, x.Kind }); b.Property(x => x.Kind).HasConversion<short>();
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.TargetId).OnDelete(DeleteBehavior.Cascade); b.HasIndex(x => x.TargetId);
            b.ToTable(t => { t.HasCheckConstraint("ck_item_relations_not_self", "source_id <> target_id"); t.HasCheckConstraint("ck_item_relations_related_order", "kind <> 0 OR source_id < target_id"); });
        });
        modelBuilder.Entity<ItemLink>(b =>
        {
            b.ToTable("item_links"); b.Property(x => x.Kind).HasConversion<short>(); b.Property(x => x.Provider).HasMaxLength(32); b.Property(x => x.ExternalId).HasMaxLength(2048); b.Property(x => x.Url).HasMaxLength(2048); b.Property(x => x.Title).HasMaxLength(500); b.Property(x => x.State).HasMaxLength(64); b.Property(x => x.Meta).HasColumnType("jsonb");
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade); b.HasIndex(x => new { x.ItemId, x.Provider, x.Kind, x.ExternalId }).IsUnique().HasDatabaseName("ux_item_links_idempotency");
        });
        modelBuilder.Entity<Comment>(b =>
        {
            b.ToTable("comments"); b.Property(x => x.AuthorId).HasMaxLength(64); b.PrimitiveCollection(x => x.MentionedUserIds).HasColumnName("mentioned_user_ids");
            b.Property(x => x.Search).HasColumnType("tsvector").HasComputedColumnSql("""
                to_tsvector('english', coalesce(body_markdown, '')) ||
                to_tsvector('simple', coalesce(body_markdown, ''))
                """, stored: true);
            b.HasIndex(x => new { x.ItemId, x.CreatedAt });
            // A run-outcome comment carries the id of the event that produced it, and the
            // unique index on the pair is the database's idempotency guarantee for the
            // handler that writes it - a replayed RunFinished collides here and is
            // treated as the success it already was.
            b.HasIndex(x => new { x.ItemId, x.EventId }).IsUnique().HasFilter("event_id IS NOT NULL")
                .HasDatabaseName("ux_comments_item_id_event_id");
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
            // Comments are tombstoned, never removed on their own, so the cascade only ever
            // runs as part of the item's hard delete.
            b.HasIndex(x => x.ParentCommentId);
            b.HasOne<Comment>().WithMany().HasForeignKey(x => x.ParentCommentId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ItemWatcher>(b =>
        {
            b.ToTable("watchers"); b.Ignore(x => x.Id); b.HasKey(x => new { x.ItemId, x.UserId });
            b.Property(x => x.UserId).HasMaxLength(64); b.Property(x => x.Reason).HasConversion<short>();
            b.HasIndex(x => new { x.ItemId, x.MutedAt });
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<Sprint>(b =>
        {
            b.ToTable("sprints"); b.Property(x => x.Name).HasMaxLength(100); b.Property(x => x.Goal).HasMaxLength(2000); b.Property(x => x.State).HasConversion<short>(); b.Property(x => x.Version).IsRowVersion();
            b.HasIndex(x => new { x.TeamId, x.State }).HasDatabaseName("ix_sprints_team_state");
            b.HasIndex(x => new { x.TeamId, x.StartsOn }).HasDatabaseName("ix_sprints_team_starts_on");
            b.Property(x => x.ExternalRef).HasMaxLength(256);
            b.Property(x => x.CommittedPoints).HasPrecision(10, 2); b.Property(x => x.CompletedPoints).HasPrecision(10, 2); b.Property(x => x.CarriedOverPoints).HasPrecision(10, 2);
            b.HasIndex(x => new { x.TeamId, x.ExternalRef }).IsUnique().HasFilter("external_ref IS NOT NULL").HasDatabaseName("ux_sprints_team_external_ref");
            b.ToTable(t => t.HasCheckConstraint("ck_sprints_dates", "ends_on > starts_on"));
        });
        modelBuilder.Entity<SprintScopeLog>(b =>
        {
            b.ToTable("sprint_scope_log"); b.Property(x => x.Change).HasConversion<short>(); b.Property(x => x.Points).HasPrecision(10, 2); b.Property(x => x.RemainingHours).HasPrecision(10, 2);
            b.HasIndex(x => new { x.SprintId, x.At }); b.HasIndex(x => new { x.ItemId, x.At });
            b.HasOne<Sprint>().WithMany().HasForeignKey(x => x.SprintId).OnDelete(DeleteBehavior.Cascade); b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<SprintCapacity>(b =>
        {
            b.ToTable("sprint_capacity"); b.Ignore(x => x.Id); b.HasKey(x => new { x.SprintId, x.UserId });
            b.Property(x => x.UserId).HasMaxLength(64); b.Property(x => x.HoursPerDay).HasPrecision(4, 1);
            b.HasIndex(x => new { x.OrganizationId, x.UserId });
            b.ToTable(t => t.HasCheckConstraint("ck_sprint_capacity_hours_per_day", "hours_per_day BETWEEN 0 AND 24"));
            b.ToTable(t => t.HasCheckConstraint("ck_sprint_capacity_days_off", "days_off >= 0"));
            b.HasOne<Sprint>().WithMany().HasForeignKey(x => x.SprintId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<Retro>(b =>
        {
            b.ToTable("retros"); b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.FacilitatorId).HasMaxLength(64); b.Property(x => x.CreatedBy).HasMaxLength(64);
            b.Property(x => x.Phase).HasConversion<short>().HasDefaultValue(RetroPhase.Setup);
            b.Property(x => x.IsAnonymous).HasDefaultValue(false);
            b.Property(x => x.HideCardsWhileWriting).HasDefaultValue(true).HasSentinel(true);
            b.Property(x => x.MoodCheck).HasDefaultValue(false);
            b.Property(x => x.VotesPerPerson).HasDefaultValue((short)5); b.Property(x => x.MaxVotesPerTarget).HasDefaultValue((short)3);
            // One retro per sprint: a second start, even a concurrent one, opens the first.
            b.HasIndex(x => new { x.OrganizationId, x.SprintId }).IsUnique().HasDatabaseName("ux_retros_sprint");
            b.HasIndex(x => new { x.TeamId, x.CreatedAt }).HasDatabaseName("ix_retros_team");
            b.HasIndex(x => x.ProjectId).HasDatabaseName("ix_retros_project");
            b.HasOne<Sprint>().WithMany().HasForeignKey(x => x.SprintId).OnDelete(DeleteBehavior.Cascade);
            b.ToTable(t =>
            {
                t.HasCheckConstraint("ck_retros_phase", "phase BETWEEN 0 AND 5");
                t.HasCheckConstraint("ck_retros_votes_per_person", "votes_per_person BETWEEN 1 AND 20");
                t.HasCheckConstraint("ck_retros_max_votes_per_target", "max_votes_per_target BETWEEN 1 AND votes_per_person");
                t.HasCheckConstraint("ck_retros_timer", "(timer_ends_at IS NULL AND timer_seconds IS NULL) OR (timer_ends_at IS NOT NULL AND timer_seconds BETWEEN 30 AND 3600)");
                t.HasCheckConstraint("ck_retros_completed", "(phase = 5) = (completed_at IS NOT NULL)");
            });
        });
        modelBuilder.Entity<RetroColumn>(b =>
        {
            // A retro has 2 to 6 columns: a deferred trigger in the RetroColumns migration checks the
            // count at commit, so a whole list can be replaced in one transaction.
            b.ToTable("retro_columns", t => t.HasCheckConstraint("ck_retro_columns_name", "length(btrim(name)) BETWEEN 1 AND 60"));
            b.Property(x => x.Name).HasMaxLength(RetroColumn.MaxNameLength);
            b.HasIndex(x => new { x.RetroId, x.Position }).HasDatabaseName("ix_retro_columns_retro");
            b.HasOne<Retro>().WithMany().HasForeignKey(x => x.RetroId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<RetroCard>(b =>
        {
            b.ToTable("retro_cards", t => t.HasCheckConstraint("ck_retro_cards_text", "length(btrim(text)) BETWEEN 1 AND 500"));
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.AuthorId).HasMaxLength(64);
            b.Property(x => x.Text).HasMaxLength(RetroCard.MaxTextLength);
            b.HasIndex(x => new { x.RetroId, x.ColumnId }).HasDatabaseName("ix_retro_cards_column");
            b.HasIndex(x => new { x.RetroId, x.AuthorId }).HasDatabaseName("ix_retro_cards_author");
            b.HasOne<Retro>().WithMany().HasForeignKey(x => x.RetroId).OnDelete(DeleteBehavior.Cascade);
            // Through (retro_id, column_id): the database itself keeps a card in a column of its own retro.
            b.HasOne<RetroColumn>().WithMany().HasForeignKey(x => new { x.RetroId, x.ColumnId })
                .HasPrincipalKey(x => new { x.RetroId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            // The key to its group, (group_id, column_id) -> retro_groups (id, column_id) ON DELETE
            // SET NULL (group_id), is raw SQL in the RetroGroups migration: EF cannot express
            // nulling only part of a composite key, and the endpoints write group_id directly.
            b.HasIndex(x => x.GroupId).HasDatabaseName("ix_retro_cards_group");
        });
        modelBuilder.Entity<RetroGroup>(b =>
        {
            b.ToTable("retro_groups");
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.Title).HasMaxLength(RetroGroup.MaxTitleLength).HasDefaultValue("");
            // What a card's (group_id, column_id) key points to: a group and the column it is in.
            b.HasAlternateKey(x => new { x.Id, x.ColumnId }).HasName("ak_retro_groups_id_column_id");
            b.HasIndex(x => new { x.RetroId, x.ColumnId }).HasDatabaseName("ix_retro_groups_column");
            b.HasOne<Retro>().WithMany().HasForeignKey(x => x.RetroId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<RetroColumn>().WithMany().HasForeignKey(x => new { x.RetroId, x.ColumnId })
                .HasPrincipalKey(x => new { x.RetroId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<RetroVote>(b =>
        {
            // The limits (phase, per target, per person) are a trigger in the RetroVotes migration:
            // they depend on the retro row and on the voter's other votes.
            b.ToTable("retro_votes", t =>
            {
                t.HasCheckConstraint("ck_retro_votes_count", "count BETWEEN 1 AND 20");
                t.HasCheckConstraint("ck_retro_votes_target", "num_nonnulls(card_id, group_id) = 1");
            });
            b.Property(x => x.VoterId).HasMaxLength(64);
            // One row per voter and target; the vote endpoint's upsert names these as its arbiters.
            b.HasIndex(x => new { x.OrganizationId, x.RetroId, x.VoterId, x.CardId }).IsUnique()
                .HasFilter("card_id IS NOT NULL").HasDatabaseName("ux_retro_votes_card");
            b.HasIndex(x => new { x.OrganizationId, x.RetroId, x.VoterId, x.GroupId }).IsUnique()
                .HasFilter("group_id IS NOT NULL").HasDatabaseName("ux_retro_votes_group");
            b.HasIndex(x => new { x.RetroId, x.VoterId }).HasDatabaseName("ix_retro_votes_voter");
            b.HasIndex(x => x.CardId).HasDatabaseName("ix_retro_votes_card");
            b.HasIndex(x => x.GroupId).HasDatabaseName("ix_retro_votes_group");
            b.HasOne<Retro>().WithMany().HasForeignKey(x => x.RetroId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<RetroCard>().WithMany().HasForeignKey(x => x.CardId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<RetroGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<RetroAction>(b =>
        {
            b.ToTable("retro_actions");
            b.Property(x => x.CreatedBy).HasMaxLength(64);
            // An item is the action of at most one retro, once.
            b.HasIndex(x => x.ItemId).IsUnique().HasDatabaseName("ux_retro_actions_item");
            b.HasIndex(x => x.CardId).HasDatabaseName("ix_retro_actions_card");
            b.HasIndex(x => x.GroupId).HasDatabaseName("ix_retro_actions_group");
            b.HasOne<Retro>().WithMany().HasForeignKey(x => x.RetroId).OnDelete(DeleteBehavior.Cascade);
            // Deleting the item deletes the action; the card or group it came from only ever goes with the retro.
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<RetroCard>().WithMany().HasForeignKey(x => x.CardId).OnDelete(DeleteBehavior.SetNull);
            b.HasOne<RetroGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.SetNull);
            b.ToTable(t => t.HasCheckConstraint("ck_retro_actions_source", "num_nonnulls(card_id, group_id) <= 1"));
        });
        modelBuilder.Entity<RetroMood>(b =>
        {
            // When a score may be given (mood check on, Setup or Write) is a trigger in the
            // RetroMood migration: it depends on the retro row.
            b.ToTable("retro_moods", t => t.HasCheckConstraint("ck_retro_moods_score", "score BETWEEN 1 AND 5"));
            b.Property(x => x.VoterId).HasMaxLength(64);
            // One score per person; the mood endpoint's upsert names this as its arbiter, and the
            // aggregates read a retro's rows through it.
            b.HasIndex(x => new { x.OrganizationId, x.RetroId, x.VoterId }).IsUnique().HasDatabaseName("ux_retro_moods_voter");
            b.HasIndex(x => x.RetroId).HasDatabaseName("ix_retro_moods_retro");
            b.HasOne<Retro>().WithMany().HasForeignKey(x => x.RetroId).OnDelete(DeleteBehavior.Cascade);
        });
        // A retro's discussion: comments and reactions on its groups and ungrouped cards. When
        // they may be written (Discuss only) and on what (a group or an ungrouped card of the
        // same retro) is a trigger in the RetroDiscussion migration, for both tables.
        modelBuilder.Entity<RetroComment>(b =>
        {
            b.ToTable("retro_comments", t =>
            {
                t.HasCheckConstraint("ck_retro_comments_target", "num_nonnulls(card_id, group_id) = 1");
                t.HasCheckConstraint("ck_retro_comments_text", "length(btrim(text)) BETWEEN 1 AND 1000");
            });
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.AuthorId).HasMaxLength(64);
            b.Property(x => x.Text).HasMaxLength(RetroComment.MaxTextLength);
            // A retro's whole discussion is read at once, oldest first.
            b.HasIndex(x => new { x.RetroId, x.CreatedAt }).HasDatabaseName("ix_retro_comments_retro");
            b.HasIndex(x => x.CardId).HasDatabaseName("ix_retro_comments_card");
            b.HasIndex(x => x.GroupId).HasDatabaseName("ix_retro_comments_group");
            b.HasOne<Retro>().WithMany().HasForeignKey(x => x.RetroId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<RetroCard>().WithMany().HasForeignKey(x => x.CardId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<RetroGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<RetroReaction>(b =>
        {
            b.ToTable("retro_reactions", t =>
            {
                t.HasCheckConstraint("ck_retro_reactions_target", "num_nonnulls(card_id, group_id) = 1");
                // The item comments' set, so the two pickers offer the same emoji.
                t.HasCheckConstraint("ck_retro_reactions_emoji", $"emoji IN ({string.Join(", ", CommentReaction.AllowedEmoji.Select(x => $"'{x}'"))})");
            });
            b.Property(x => x.UserId).HasMaxLength(64);
            b.Property(x => x.Emoji).HasMaxLength(32);
            // One row per person, target and emoji; the reaction endpoint's insert names these as
            // its arbiters, and the discussion reads a retro's reactions through them.
            b.HasIndex(x => new { x.OrganizationId, x.RetroId, x.CardId, x.UserId, x.Emoji }).IsUnique()
                .HasFilter("card_id IS NOT NULL").HasDatabaseName("ux_retro_reactions_card");
            b.HasIndex(x => new { x.OrganizationId, x.RetroId, x.GroupId, x.UserId, x.Emoji }).IsUnique()
                .HasFilter("group_id IS NOT NULL").HasDatabaseName("ux_retro_reactions_group");
            b.HasIndex(x => x.RetroId).HasDatabaseName("ix_retro_reactions_retro");
            b.HasIndex(x => x.CardId).HasDatabaseName("ix_retro_reactions_card");
            b.HasIndex(x => x.GroupId).HasDatabaseName("ix_retro_reactions_group");
            b.HasOne<Retro>().WithMany().HasForeignKey(x => x.RetroId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<RetroCard>().WithMany().HasForeignKey(x => x.CardId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<RetroGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<RetroTemplate>(b =>
        {
            // The same rules as a retro's own columns and limits, so a template always starts a
            // valid retro. work.retro_column_names_ok(text[]) is created in the RetroTemplates
            // migration, before the table. The name is unique per scope ignoring case:
            // ux_retro_templates_scope_name, on (organization_id, project_id, team_id, lower(name))
            // NULLS NOT DISTINCT, is raw SQL in that migration, since EF's HasIndex takes columns
            // only. It also serves listing a project's or a team's templates.
            b.ToTable("retro_templates", t =>
            {
                t.HasCheckConstraint("ck_retro_templates_name", "length(btrim(name)) BETWEEN 1 AND 80");
                t.HasCheckConstraint("ck_retro_templates_columns", "cardinality(columns) BETWEEN 2 AND 6 AND work.retro_column_names_ok(columns)");
                t.HasCheckConstraint("ck_retro_templates_votes_per_person", "votes_per_person BETWEEN 1 AND 20");
                t.HasCheckConstraint("ck_retro_templates_max_votes_per_target", "max_votes_per_target BETWEEN 1 AND votes_per_person");
            });
            b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.Name).HasMaxLength(RetroTemplate.MaxNameLength);
            b.Property(x => x.CreatedBy).HasMaxLength(64);
            b.PrimitiveCollection(x => x.Columns).HasColumnName("columns");
            // For the project purge, which deletes by project alone.
            b.HasIndex(x => x.ProjectId).HasDatabaseName("ix_retro_templates_project");
        });
        modelBuilder.Entity<Board>(b =>
        {
            b.ToTable("boards"); b.Property(x => x.Kind).HasConversion<short>(); b.Property(x => x.Version).IsRowVersion();
            b.Property(x => x.Config).HasColumnType("jsonb").HasConversion(
                config => JsonSerializer.Serialize(config, BoardJson),
                json => JsonSerializer.Deserialize<BoardConfig>(json, BoardJson)!);
            b.HasIndex(x => new { x.OrganizationId, x.TeamId, x.Kind }).IsUnique().HasDatabaseName("ux_boards_team_kind");
            b.HasIndex(x => x.TeamId);
        });
        modelBuilder.Entity<CommentRevision>(b =>
        {
            b.ToTable("comment_revisions"); b.Property(x => x.EditedBy).HasMaxLength(64);
            b.HasIndex(x => new { x.CommentId, x.EditedAt });
            b.HasOne<Comment>().WithMany().HasForeignKey(x => x.CommentId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<CommentReaction>(b =>
        {
            b.ToTable("comment_reactions"); b.Ignore(x => x.Id); b.HasKey(x => new { x.CommentId, x.UserId, x.Emoji });
            b.Property(x => x.UserId).HasMaxLength(64); b.Property(x => x.Emoji).HasMaxLength(32);
            b.ToTable(t => t.HasCheckConstraint("ck_comment_reactions_emoji", "emoji IN ('👍', '👎', '❤️', '🎉', '👀', '✅')"));
            b.HasOne<Comment>().WithMany().HasForeignKey(x => x.CommentId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<Attachment>(b =>
        {
            b.ToTable("attachments");
            b.Property(x => x.ObjectKey).HasMaxLength(1024);
            b.Property(x => x.FileName).HasMaxLength(255);
            b.Property(x => x.ContentType).HasMaxLength(255);
            b.Property(x => x.Sha256).HasMaxLength(64);
            b.Property(x => x.UploadedBy).HasMaxLength(64);
            b.Property(x => x.Status).HasConversion<short>();
            b.HasIndex(x => x.ObjectKey).IsUnique();
            b.HasIndex(x => new { x.ProjectId, x.ItemId });
            b.HasIndex(x => new { x.ProjectId, x.CommentId });
            b.HasIndex(x => new { x.ProjectId, x.WikiPageId });
            b.HasIndex(x => new { x.ProjectId, x.UploadedBy, x.ChatMessageId });
            b.HasIndex(x => new { x.Status, x.CreatedAt });
            b.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Comment>().WithMany().HasForeignKey(x => x.CommentId).OnDelete(DeleteBehavior.Cascade);
            b.ToTable(t => t.HasCheckConstraint("ck_attachments_owner_and_status",
                "(status = 0 AND item_id IS NULL AND comment_id IS NULL AND wiki_page_id IS NULL AND chat_message_id IS NULL) OR (status = 1 AND ((item_id IS NOT NULL)::integer + (comment_id IS NOT NULL)::integer + (wiki_page_id IS NOT NULL)::integer + (chat_message_id IS NOT NULL)::integer = 1))"));
        });
    }

    /// <summary>
    /// History is staged centrally so every WorkItem mutation path is audited. The
    /// history entries themselves are deliberately excluded to avoid recursion.
    /// </summary>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        ChangeTracker.DetectChanges();
        // Before history and scope staging, so both see the zeroed hours.
        await StageCompletedHoursAsync(cancellationToken);
        var actorId = currentUser?.UserId;
        if (!string.IsNullOrWhiteSpace(actorId)) await StageHistoryAsync(actorId, cancellationToken);
        await StageCancellationScopeAsync(cancellationToken);
        return await base.SaveChangesAsync(cancellationToken);
    }

    private Dictionary<Guid, WorkflowStateCategory>? _stateCategories;

    /// <summary>A workflow state's category, remembered for the life of this context.</summary>
    internal async Task<WorkflowStateCategory?> StateCategoryAsync(Guid stateId, CancellationToken cancellationToken)
    {
        _stateCategories ??= [];
        if (_stateCategories.TryGetValue(stateId, out var known)) return known;
        var category = await WorkflowStates.AsNoTracking().Where(x => x.Id == stateId)
            .Select(x => (WorkflowStateCategory?)x.Category).FirstOrDefaultAsync(cancellationToken);
        if (category is { } found) _stateCategories[stateId] = found;
        return category;
    }

    /// <summary>Whether the item was cancelled (in a Removed-category state) before the changes now being made to it.</summary>
    internal async Task<bool> WasCancelledAsync(WorkItem item, CancellationToken cancellationToken)
    {
        var entry = Entry(item);
        // A new item (created or imported) was never cancelled before: whatever state it is
        // created in, its first sprint entry is an add, as the sprint's committed figure counts it.
        if (entry.State is EntityState.Added) return false;
        var stateId = entry.State is EntityState.Detached ? item.StateId : entry.Property(x => x.StateId).OriginalValue;
        return await StateCategoryAsync(stateId, cancellationToken) == WorkflowStateCategory.Removed;
    }

    /// <summary>
    /// Whether an item's estimate counts in a sprint's scope right now: its adds outnumber
    /// its removals, counting entries staged in this unit of work. A net count rather than
    /// the latest entry, because one request can log several entries at the same instant (a
    /// sprint move and a cancel, or a re-estimate and a cancel) and their order is not kept.
    /// </summary>
    internal async Task<bool> CountsInScopeAsync(Guid sprintId, Guid itemId, CancellationToken cancellationToken)
    {
        var staged = ChangeTracker.Entries<SprintScopeLog>()
            .Where(x => x.State == EntityState.Added && x.Entity.SprintId == sprintId && x.Entity.ItemId == itemId)
            .Sum(x => x.Entity.Change == SprintScopeChange.Added ? 1 : -1);
        var saved = await SprintScopeLog.AsNoTracking().Where(x => x.SprintId == sprintId && x.ItemId == itemId)
            .SumAsync(x => x.Change == SprintScopeChange.Added ? 1 : -1, cancellationToken);
        return saved + staged > 0;
    }

    /// <summary>The remaining hours each item had before this save set them to 0 on completion.</summary>
    private readonly Dictionary<Guid, decimal?> _hoursBeforeCompletion = [];

    /// <summary>
    /// A completed item has no work left: a move into a Completed-category state, or an item
    /// created in one, sets its remaining hours to 0. Staged here so every path that changes a
    /// state (board, bulk, PATCH, transition, MCP, automations, imports) does it, and a PATCH
    /// that echoes the old hours next to the new state cannot put them back. Reopening an item
    /// does not restore them.
    /// </summary>
    private async Task StageCompletedHoursAsync(CancellationToken cancellationToken)
    {
        _hoursBeforeCompletion.Clear();
        var changed = ChangeTracker.Entries<WorkItem>()
            .Where(x => x.Entity.RemainingHours is not (null or 0m)
                && (x.State == EntityState.Added || x.State == EntityState.Modified && x.Property(p => p.StateId).IsModified)).ToList();
        foreach (var entry in changed)
            if (await StateCategoryAsync(entry.Entity.StateId, cancellationToken) == WorkflowStateCategory.Completed)
            {
                _hoursBeforeCompletion[entry.Entity.Id] = entry.Entity.RemainingHours;
                entry.Entity.RemainingHours = 0;
            }
        if (_hoursBeforeCompletion.Count > 0) ChangeTracker.DetectChanges();
    }

    /// <summary>
    /// Cancelling an item (a move to a Removed-category state) takes its estimate out of an
    /// open sprint's scope while the item itself stays in the sprint; reopening it puts the
    /// estimate back. Staged here, like history, so every path that changes a state (board,
    /// bulk, PATCH, transition, MCP, automations) logs it. Without the entry a cancelled item
    /// stayed in the burndown's scope but left its remaining work, and read as completed.
    /// </summary>
    private async Task StageCancellationScopeAsync(CancellationToken cancellationToken)
    {
        var changed = ChangeTracker.Entries<WorkItem>()
            .Where(x => x.State == EntityState.Modified && x.Entity.SprintId is not null && x.Property(p => p.StateId).IsModified).ToList();
        foreach (var entry in changed)
        {
            var item = entry.Entity;
            var wasCancelled = await StateCategoryAsync(entry.Property(x => x.StateId).OriginalValue, cancellationToken) == WorkflowStateCategory.Removed;
            var cancelled = await StateCategoryAsync(item.StateId, cancellationToken) == WorkflowStateCategory.Removed;
            if (wasCancelled == cancelled) continue;
            var sprintId = item.SprintId!.Value;
            // A completed sprint's scope is history and does not move.
            if (!await Sprints.AnyAsync(x => x.Id == sprintId && x.State != SprintState.Completed, cancellationToken)) continue;
            // Only a change of what counts is logged: an item cancelled before this was
            // recorded, or one that never had an entry, is not taken out twice.
            var counted = await CountsInScopeAsync(sprintId, item.Id, cancellationToken);
            if (counted != cancelled) continue;
            // Reopened straight into a Completed state: the scope takes back the work the item
            // had, which it then burns down as done, not the 0 the completion just set.
            var hours = _hoursBeforeCompletion.TryGetValue(item.Id, out var before) ? before : item.RemainingHours;
            SprintScopeLog.Add(new SprintScopeLog
            {
                OrganizationId = item.OrganizationId, SprintId = sprintId, ItemId = item.Id,
                Change = cancelled ? SprintScopeChange.Removed : SprintScopeChange.Added,
                Points = item.Points, RemainingHours = hours, At = item.UpdatedAt
            });
            item.SprintScopeChanged(sprintId, !cancelled, item.Points, hours, item.UpdatedAt);
        }
    }

    private async Task StageHistoryAsync(string actorId, CancellationToken cancellationToken)
    {
        var itemEntries = ChangeTracker.Entries<WorkItem>().Where(x => x.State == EntityState.Modified).ToList();
        var labelEntries = ChangeTracker.Entries<ItemLabel>().Where(x => x.State is EntityState.Added or EntityState.Deleted).ToList();
        if (itemEntries.Count == 0 && labelEntries.Count == 0) return;

        var eventId = Guid.CreateVersion7();
        var at = DateTimeOffset.UtcNow;
        foreach (var entry in itemEntries)
        {
            var loggedHours = entry.Entity.LoggedHours;
            if (loggedHours is { } hours)
            {
                AddHistory(entry.Entity, actorId, at, "log-time", null, new { hours }, eventId);
                entry.Entity.ClearLoggedHours();
            }
            foreach (var field in TrackedFields)
            {
                var property = entry.Property(field.Property);
                if (!property.IsModified) continue;
                if (loggedHours is not null && field.Property is nameof(WorkItem.RemainingHours) or nameof(WorkItem.CompletedHours)) continue;
                var oldValue = field.Summarize is null ? property.OriginalValue : field.Summarize(property.OriginalValue);
                var newValue = field.Summarize is null ? property.CurrentValue : field.Summarize(property.CurrentValue);
                var historyField = field.Property == nameof(WorkItem.ClaimedBy)
                    ? property.OriginalValue is null ? "claim" : property.CurrentValue is null ? "release" : "claim"
                    : field.Name;
                AddHistory(entry.Entity, actorId, at, historyField, oldValue, newValue, eventId);
            }
        }

        if (labelEntries.Count == 0) return;
        var labelIds = labelEntries.Select(x => x.Entity.LabelId).Distinct().ToArray();
        var labels = await Labels.AsNoTracking().Where(x => labelIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Name }).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        foreach (var entry in labelEntries)
        {
            var value = new { id = entry.Entity.LabelId, name = labels.GetValueOrDefault(entry.Entity.LabelId, entry.Entity.LabelId.ToString()) };
            var item = ChangeTracker.Entries<WorkItem>().FirstOrDefault(x => x.Entity.Id == entry.Entity.ItemId)?.Entity
                ?? await Items.AsNoTracking().SingleAsync(x => x.Id == entry.Entity.ItemId, cancellationToken);
            AddHistory(item, actorId, at, entry.State == EntityState.Added ? "label-added" : "label-removed",
                entry.State == EntityState.Added ? null : value, entry.State == EntityState.Added ? value : null, eventId);
        }
    }

    private void AddHistory(WorkItem item, string actorId, DateTimeOffset at, string field, object? oldValue, object? newValue, Guid eventId) =>
        ItemHistory.Add(new ItemHistory { OrganizationId = item.OrganizationId, ItemId = item.Id, ActorId = actorId, At = at, Field = field,
            OldValue = JsonSerializer.Serialize(oldValue), NewValue = JsonSerializer.Serialize(newValue), EventId = eventId });

    private sealed record HistoryField(string Property, string Name, Func<object?, object?>? Summarize = null);
    private static readonly HistoryField[] TrackedFields =
    [
        new(nameof(WorkItem.Title), "title"),
        new(nameof(WorkItem.DescriptionMarkdown), "description", value => new { summary = "updated", characters = ((string?)value)?.Length ?? 0 }),
        new(nameof(WorkItem.StateId), "state"), new(nameof(WorkItem.AssigneeId), "assignee"), new(nameof(WorkItem.Priority), "priority"),
        new(nameof(WorkItem.TeamId), "team"), new(nameof(WorkItem.SprintId), "sprint"), new(nameof(WorkItem.ParentId), "parent"),
        new(nameof(WorkItem.Points), "points"), new(nameof(WorkItem.EstimateHours), "estimate-hours"),
        new(nameof(WorkItem.RemainingHours), "remaining-hours"), new(nameof(WorkItem.CompletedHours), "completed-hours"),
        new(nameof(WorkItem.DueDate), "due-date"), new(nameof(WorkItem.ClaimedBy), "claim")
    ];
}
