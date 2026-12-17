using Relister.Domain.Enums;

namespace Relister.Domain.Entities;

public abstract class TenantEntity
{
    public Guid TenantId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class Tenant
{
    public Guid TenantId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = "Active";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class User : TenantEntity
{
    public Guid UserId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string Role { get; set; } = "Owner";
    public bool EmailVerified { get; set; }
    public bool MfaEnabled { get; set; }
    public int FailedLoginCount { get; set; }
    public DateTimeOffset? LockoutEnd { get; set; }
}

public sealed class RefreshToken
{
    public Guid RefreshTokenId { get; set; }
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedByTokenId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PasswordResetToken
{
    public Guid PasswordResetTokenId { get; set; }
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class WorkspaceNotificationSetting : TenantEntity
{
    public bool EnableListingChangeEmails { get; set; } = true;
    public bool NotifyOnCreate { get; set; } = true;
    public bool NotifyOnEdit { get; set; } = true;
    public bool NotifyOnDelist { get; set; } = true;
    public bool NotifyOnRelist { get; set; } = true;
    public bool NotifyOnBulkSummary { get; set; } = true;
    public string? RecipientEmails { get; set; }
}

public sealed class EbayAccount : TenantEntity
{
    public Guid EbayAccountId { get; set; }
    public string EbayUserId { get; set; } = string.Empty;
    public string EncryptedRefreshToken { get; set; } = string.Empty;
    public int KeyVersion { get; set; } = 1;
    public string Scopes { get; set; } = string.Empty;
    public EbayAccountStatus Status { get; set; } = EbayAccountStatus.Active;
    public DateTimeOffset? LastSyncAt { get; set; }
}

public sealed class Listing : TenantEntity
{
    public Guid ListingId { get; set; }
    public Guid EbayAccountId { get; set; }
    public string EbayItemId { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public string MarketplaceId { get; set; } = "EBAY_US";
    public string CategoryId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string Currency { get; set; } = "USD";
    public int Quantity { get; set; }
    public ListingStatus Status { get; set; } = ListingStatus.Unknown;
    public ListingFormat Format { get; set; } = ListingFormat.Unknown;
    public EbayManagementSource ManagementSource { get; set; } = EbayManagementSource.Unknown;
    public bool HasVariations { get; set; }
    public bool HasFitment { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public DateTimeOffset LastSyncedAt { get; set; }
    public long RowVersion { get; set; }
}

public sealed class ListingSnapshot : TenantEntity
{
    public Guid SnapshotId { get; set; }
    public Guid ListingId { get; set; }
    public string SnapshotJson { get; set; } = "{}";
    public DateTimeOffset CapturedAt { get; set; }
}

public sealed class InventoryCsvImport : TenantEntity
{
    public Guid ImportId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public DateTimeOffset ImportedAt { get; set; }
    public string Status { get; set; } = "Valid";
    public int RowCount { get; set; }
    public string? ValidationSummary { get; set; }
}

public sealed class InventoryCsvRow
{
    public Guid RowId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ImportId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public int Quantity { get; set; }
}

public sealed class SkuMapping : TenantEntity
{
    public Guid MappingId { get; set; }
    public string EbaySku { get; set; } = string.Empty;
    public string InventorySku { get; set; } = string.Empty;
    public string Status { get; set; } = "Active";
}

public sealed class ListingOperation : TenantEntity
{
    public Guid OperationId { get; set; }
    public Guid ListingId { get; set; }
    public Guid EbayAccountId { get; set; }
    public OperationAction Action { get; set; } = OperationAction.Relist;
    public OperationState State { get; set; } = OperationState.Approved;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string RequestHash { get; set; } = string.Empty;
    public string PreviewHash { get; set; } = string.Empty;
    public Guid ApprovedBy { get; set; }
    public DateTimeOffset ApprovedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public string? ExternalIdsJson { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureReason { get; set; }
    public long RowVersion { get; set; }
}

public sealed class OperationEvent
{
    public Guid EventId { get; set; }
    public Guid TenantId { get; set; }
    public Guid OperationId { get; set; }
    public OperationState? FromState { get; set; }
    public OperationState ToState { get; set; }
    public DateTimeOffset At { get; set; }
    public string? DetailJson { get; set; }
}

public sealed class ListingLineage
{
    public Guid LineageId { get; set; }
    public Guid TenantId { get; set; }
    public string OriginalItemId { get; set; } = string.Empty;
    public string NewItemId { get; set; } = string.Empty;
    public Guid OperationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class OutboxMessage
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Type { get; set; } = string.Empty;
    public Guid OperationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
}

public sealed class WebhookEvent
{
    public Guid WebhookEventRowId { get; set; }
    public string EventId { get; set; } = string.Empty;
    public Guid? TenantId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string PayloadHash { get; set; } = string.Empty;
    public DateTimeOffset ReceivedAt { get; set; }
    public bool SignatureValid { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
}

public sealed class TenantLimit : TenantEntity
{
    public int DailyOperationCap { get; set; } = 50;
    public int DailyCreateCap { get; set; } = 500;
    public int DailyReviseCap { get; set; } = 1000;
    public int DailyRelistCap { get; set; } = 50;
    public int DailyDelistCap { get; set; } = 100;
    public bool TenantPause { get; set; }
    public int CsvMaxAgeHours { get; set; } = 24;
    public InventoryPolicyMode InventoryPolicy { get; set; } = InventoryPolicyMode.EbayOnly;
}

public sealed class SystemFlag
{
    public string FlagKey { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Append-only audit log. Never store raw PII (emails, IPs, tokens) in DetailsJson.
/// </summary>
public sealed class AuditLog
{
    public Guid AuditLogId { get; set; }
    public Guid TenantId { get; set; }
    public Guid? UserId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public DateTimeOffset At { get; set; }
    public string? DetailsJson { get; set; }
}

public sealed class BulkImportBatch : TenantEntity
{
    public Guid BatchId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string? InfoPreamble { get; set; }
    public string ColumnsJson { get; set; } = "[]";
    public string Status { get; set; } = "Draft";
    public int TotalRows { get; set; }
    public int ValidRows { get; set; }
    public int BlockedRows { get; set; }
    public int PushedRows { get; set; }
    public int FailedRows { get; set; }
    public Guid CreatedBy { get; set; }
}

public sealed class BulkImportRow
{
    public Guid RowId { get; set; }
    public Guid TenantId { get; set; }
    public Guid BatchId { get; set; }
    public int RowNumber { get; set; }
    public string? Sku { get; set; }
    public string CellsJson { get; set; } = "{}";
    public string FitmentJson { get; set; } = "[]";
    public string ValidationErrorsJson { get; set; } = "[]";
    public string PushState { get; set; } = "pending";
    public string? PushError { get; set; }
    public DateTimeOffset? PushTimestamp { get; set; }
    public string? CreatedEbayItemId { get; set; }
    public bool IsDeleted { get; set; }
}

/// <summary>
/// Shared SQL cache for eBay Commerce Taxonomy API getCompatibilityPropertyValues (EBAY_MOTORS_US tree 100).
/// Prevents per-row live calls against eBay's 5,000 calls/day Taxonomy API quota.
/// Default TTL: 7 days (configurable via Ebay:Limits:FitmentCacheTtlHours).
/// </summary>
public sealed class FitmentCompatibilityCacheEntry
{
    public Guid CacheId { get; set; }
    public string CategoryTreeId { get; set; } = "100";
    public string CategoryId { get; set; } = string.Empty;
    public string PropertyName { get; set; } = string.Empty;
    public string FilterHash { get; set; } = string.Empty;
    public string FilterJson { get; set; } = "{}";
    public string ValuesJson { get; set; } = "[]";
    public DateTimeOffset FetchedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>
/// Shared SQL cache for eBay Sell Metadata API getItemConditionPolicies per (MarketplaceId, CategoryId).
/// Default TTL: 24 hours (configurable via Ebay:Limits:ConditionPolicyCacheTtlHours).
/// </summary>
public sealed class CategoryConditionPolicyCacheEntry
{
    public Guid CacheId { get; set; }
    public string MarketplaceId { get; set; } = "EBAY_MOTORS_US";
    public string CategoryId { get; set; } = string.Empty;
    public bool ItemConditionRequired { get; set; } = true;
    public string AllowedConditionsJson { get; set; } = "[]";
    public DateTimeOffset FetchedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
