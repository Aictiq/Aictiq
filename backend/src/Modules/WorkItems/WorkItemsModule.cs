using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Events;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.Modules.WorkItems.Workers;
using Aictiq.Modules.Integrations.Contracts;
using Aictiq.Modules.Tenancy.Contracts;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Persistence;
using Aictiq.SharedKernel.Mcp;
using Aictiq.SharedKernel.Http;
using Aictiq.Modules.WorkItems.Access;
using Aictiq.Modules.WorkItems.Mcp;
using Aictiq.Modules.WorkItems.Jira;
using Aictiq.Modules.WorkItems.Archives;
using Aictiq.Modules.WorkItems.Retros;

namespace Aictiq.Modules.WorkItems;

public static class WorkItemsModule
{
    public static IServiceCollection AddWorkItemsModule(this IServiceCollection services)
    {
        services.AddModuleDbContext<WorkItemsDbContext>("work");
        services.AddScoped<IStorageUsageSource, WorkItemsStorageUsageSource>();
        services.AddScoped<IProjectChatAttachments, WorkItemsProjectChatAttachments>();
        services.AddScoped<IWikiPageAttachments, WorkItemsWikiPageAttachments>();
        services.AddScoped<ILinkedUploads, WorkItemsLinkedUploads>();
        services.AddScoped<IWorkItemLookup, WorkItemLookup>();
        services.AddScoped<BoardMoveService>();
        services.AddScoped<IProjectWorkflowAccess, ProjectWorkflowAccess>();
        services.AddScoped<IWorkItemLabels, WorkItemLabelsAccess>();
        services.AddScoped<IProjectMcpDetails, WorkItemsProjectMcpDetails>();
        services.AddSingleton<IMcpToolProvider>(new McpToolProvider(typeof(WorkItemsModule).Assembly));
        services.AddOptions<AttachmentsOptions>().BindConfiguration(AttachmentsOptions.SectionName);
        services.AddOptions<ClaimsOptions>().BindConfiguration(ClaimsOptions.SectionName);
        // Public addresses only, checked at connect time so a rebinding name cannot turn a
        // link preview into a request to the metadata service or a neighbour.
        services.AddHttpClient("aictiq-link-preview", client => client.Timeout = TimeSpan.FromSeconds(3))
            .ConfigurePrimaryHttpMessageHandler(() => PublicNetworkGuard.CreateHandler());
        services.AddScoped<LinkPreviewFetcher>();
        // A Jira site URL is user input, so the same connect-time public-address check as link
        // previews; JiraClient follows attachment redirects itself.
        services.AddOptions<JiraImportOptions>().BindConfiguration(JiraImportOptions.SectionName);
        services.AddHttpClient(JiraClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(sp => PublicNetworkGuard.CreateHandler(
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<JiraImportOptions>>().Value.AllowInsecureSites));
        services.AddScoped<JiraClient>();
        services.AddSingleton<JiraTokenProtector>();
        services.AddScoped<JiraImporter>();
        services.AddOptions<ArchiveOptions>().BindConfiguration(ArchiveOptions.SectionName);
        services.AddScoped<ArchiveExporter>();
        services.AddScoped<ArchiveImporter>();
        services.RemoveAll<ITeamUsage>();
        services.AddScoped<ITeamUsage, WorkItemsTeamUsage>();
        // The same replace-the-null precedent: SharedKernel's NullWorkItemClaims answers
        // NotFound so a missing WorkItems module fails closed; this module owns the real CAS.
        services.RemoveAll<IWorkItemClaims>();
        services.AddScoped<IWorkItemClaims, WorkItemClaims>();
        services.RemoveAll<IWorkItemComments>();
        services.AddScoped<IWorkItemComments, WorkItemComments>();
        services.AddScoped<IItemWatchers, WorkItemWatchers>();
        services.AddScoped<IWorkItemSnapshotSource, WorkItemSnapshotSource>();
        services.AddScoped<RetroAccess>();
        services.AddScoped<RetroReadModel>();
        services.AddScoped<IRetroSummarySource>(provider => provider.GetRequiredService<RetroReadModel>());
        return services;
    }
    public static IServiceCollection AddWorkItemsWorkers(this IServiceCollection services)
    {
        services.AddScoped<IDomainEventHandler<ProjectCreated>, ProjectCreatedHandler>();
        services.AddScoped<IDomainEventHandler<AttachmentDeleted>, AttachmentDeletedHandler>();
        services.AddScoped<IDomainEventHandler<WikiPagesDeleted>, WikiPagesDeletedHandler>();
        services.AddScoped<IDomainEventHandler<WorkItemsDeleted>, WorkItemsDeletedHandler>();
        services.AddScoped<IDomainEventHandler<ProjectDeleted>, ProjectDeletedHandler>();
        services.AddScoped<IDomainEventHandler<OrganizationDeleted>, OrganizationDeletedHandler>();
        services.AddScoped<IDomainEventHandler<CommitReferencedItem>, CommitReferencedItemHandler>();
        services.AddScoped<IDomainEventHandler<PullRequestReferencedItem>, PullRequestReferencedItemHandler>();
        services.AddScoped<IDomainEventHandler<RunFinished>, RunFinishedHandler>();
        services.AddScoped<IDomainEventHandler<RunMentionRefused>, RunMentionRefusedHandler>();
        services.AddScoped<IDomainEventHandler<ItemChanged>, ItemChangedRealtimeHandler>();
        services.AddScoped<IDomainEventHandler<ItemsBulkUpdated>, ItemsBulkUpdatedRealtimeHandler>();
        services.AddScoped<IDomainEventHandler<WorkItemsDeleted>, WorkItemsDeletedRealtimeHandler>();
        services.AddHostedService<AttachmentCleanupService>();
        services.AddHostedService<StaleClaimReleaseService>();
        services.AddHostedService<SprintEndingReminderService>();
        services.AddHostedService<CsvImportWorker>();
        services.AddSingleton<JiraImportWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<JiraImportWorker>());
        services.AddSingleton<ArchiveWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ArchiveWorker>());
        return services;
    }
    public static IEndpointRouteBuilder MapWorkItemsEndpoints(this IEndpointRouteBuilder api)
    { api.MapWorkflowEndpoints(); api.MapItemWatchEndpoints(); api.MapSprintEndpoints(); api.MapRetroEndpoints(); api.MapRetroTemplateEndpoints(); api.MapBoardEndpoints(); api.MapWorkItemEndpoints(); api.MapCsvImportExportEndpoints(); api.MapJiraImportEndpoints(); api.MapArchiveEndpoints(); api.MapPortfolioEndpoints(); api.MapLabelEndpoints(); api.MapItemTemplateEndpoints(); api.MapSavedViewEndpoints(); api.MapCommentEndpoints(); api.MapAttachmentEndpoints(); api.MapItemRelationsEndpoints(); api.MapGitHubBranchEndpoints(); api.MapSearchEndpoints(); api.MapAgentActivityEndpoints(); return api; }
}

internal sealed class WorkItemsTeamUsage(WorkItemsDbContext db) : ITeamUsage
{
    public Task<bool> HasItemsAsync(Guid teamId, CancellationToken cancellationToken = default) =>
        db.Items.AnyAsync(x => x.TeamId == teamId, cancellationToken);
}
