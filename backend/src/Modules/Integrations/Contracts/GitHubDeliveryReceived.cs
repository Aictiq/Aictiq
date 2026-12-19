using Aictiq.SharedKernel.Domain;

namespace Aictiq.Modules.Integrations.Contracts;

/// <summary>
/// Durable notification that a verified GitHub delivery is available in the inbox.
/// The inbox is tenant-isolated, so the event names the organization that owns the
/// delivery: the handler reads it as that tenant, and RLS still refuses a delivery of
/// another one. A message from before the organization was carried has none and is
/// skipped; reprocessing the delivery sends a new one.
/// </summary>
public sealed record GitHubDeliveryReceived(string DeliveryId, Guid? OrganizationId = null) : DomainEvent, IIntegrationEvent;
