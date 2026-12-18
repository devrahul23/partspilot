using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;

namespace Relister.Application.Abstractions;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public interface ITenantContext
{
    Guid? TenantId { get; }
    Guid? UserId { get; }
    bool IsAuthenticated { get; }
}

public sealed record ProtectedSecret(string Ciphertext, int KeyVersion);

public interface ITokenVault
{
    int CurrentKeyVersion { get; }
    ProtectedSecret Protect(string plaintext);
    string Unprotect(string ciphertext, int keyVersion);
}

public interface IOperationQueue
{
    Task EnqueueExecuteOperationAsync(Guid operationId, CancellationToken ct);
}

public sealed record EbayOAuthTokenResult(
    string EbayUserId,
    string AccessToken,
    string RefreshToken,
    DateTimeOffset AccessTokenExpiresAt,
    string Scopes);

public sealed record EbaySyncedListing(
    string EbayItemId,
    string? Sku,
    string MarketplaceId,
    string CategoryId,
    string Title,
    decimal Price,
    string Currency,
    int Quantity,
    ListingStatus Status,
    ListingFormat Format,
    EbayManagementSource ManagementSource,
    bool HasVariations,
    bool HasFitment,
    DateTimeOffset? EndedAt,
    string SanitizedSnapshotJson);

public sealed record EbayRelistCommand(
    Guid OperationId,
    string EbayItemId,
    string? Sku,
    string MarketplaceId,
    decimal Price,
    string Currency,
    int Quantity,
    EbayManagementSource ManagementSource,
    bool PreserveFitment);

public enum EbayRelistOutcomeKind
{
    Succeeded = 1,
    FailedKnown = 2,
    AmbiguousTimeout = 3,
    RateLimited = 4,
    TokenRevoked = 5
}

public sealed record EbayRelistResult(
    EbayRelistOutcomeKind Outcome,
    string? NewEbayItemId,
    string? ExternalRequestId,
    string? ExternalTaskId,
    string? ErrorCode,
    string? SanitizedErrorMessage);

public sealed record EbayObservedState(
    bool Found,
    ListingStatus Status,
    string? ActiveItemId,
    int Quantity,
    decimal? Price,
    bool IsAmbiguous = false,
    string? RawSummary = null);

public sealed record EbayPolicyItem(
    string PolicyId,
    string Name,
    string? Description = null,
    bool? ReturnsAccepted = null,
    int? ReturnPeriodDays = null,
    string? ReturnShippingCostPayer = null)
{
    public bool IsPaFreeReturnsCompliant =>
        ReturnsAccepted == true
        && ReturnPeriodDays >= 30
        && string.Equals(ReturnShippingCostPayer, "SELLER", StringComparison.OrdinalIgnoreCase);
}

public sealed record EbayConditionOption(string ConditionId, string ConditionDescription);

public sealed record EbayCategoryConditionPolicy(
    string MarketplaceId,
    string CategoryId,
    bool ItemConditionRequired,
    IReadOnlyList<EbayConditionOption> AllowedConditions);

public sealed record EbayCompatibilityPolicy(
    string MarketplaceId,
    string CategoryId,
    string CompatibilityType);

public sealed record EbayCompatibilityValuesResult(
    string CategoryTreeId,
    string CategoryId,
    string PropertyName,
    IReadOnlyList<string> Values);

public sealed record EbayMediaUploadResult(
    string? ImageUrl,
    string? LocationHeader,
    int HttpStatusCode);

public sealed record EbayRateLimitEntry(
    string ApiName,
    string ResourceName,
    int Limit,
    int Remaining,
    int TimeWindowSeconds,
    DateTimeOffset? ResetAt);

public sealed record EbayCategorySuggestion(
    string CategoryId,
    string CategoryName,
    string CategoryTreeId,
    string AncestorPath);

public sealed record EbayCategoryAspect(
    string Name,
    bool Required,
    string Usage,
    IReadOnlyList<string> SampleValues);

public sealed record EbayBusinessPoliciesResult(
    IReadOnlyList<EbayPolicyItem> FulfillmentPolicies,
    IReadOnlyList<EbayPolicyItem> PaymentPolicies,
    IReadOnlyList<EbayPolicyItem> ReturnPolicies);

public sealed record EbaySellerBootstrapResult(
    string MerchantLocationKey,
    bool LocationReady,
    bool PoliciesOptedIn,
    string? FulfillmentPolicyId,
    string? PaymentPolicyId,
    string? ReturnPolicyId,
    string Message);

public sealed record EbayCreateListingCommand(
    string Sku,
    string Title,
    string? Subtitle,
    string MarketplaceId,
    string CategoryId,
    string ConditionId,
    string? ConditionDescription,
    decimal Price,
    string Currency,
    int Quantity,
    string? Description,
    string Brand,
    IReadOnlyDictionary<string, string[]> Aspects,
    IReadOnlyList<string> ImageUrls,
    decimal? WeightLbs,
    decimal? PackageLengthIn,
    decimal? PackageWidthIn,
    decimal? PackageDepthIn,
    string? FulfillmentPolicyId,
    string? PaymentPolicyId,
    string? ReturnPolicyId,
    IReadOnlyList<FitmentEntryDto>? FitmentVehicles = null,
    string? MerchantLocationKey = null,
    string? Upc = null,
    string? Ean = null,
    string? Epid = null,
    string? SecondaryCategoryId = null,
    IReadOnlyList<string>? StoreCategoryNames = null,
    bool BestOfferEnabled = false,
    decimal? BestOfferAutoAcceptPrice = null,
    decimal? MinimumBestOfferPrice = null);

public sealed record EbayReviseListingCommand(
    string EbayItemId,
    string? Sku,
    string MarketplaceId,
    string Title,
    decimal Price,
    string Currency,
    int Quantity,
    EbayManagementSource ManagementSource,
    string? OfferId = null,
    IReadOnlyList<string>? ImageUrls = null,
    string? Description = null,
    string? Subtitle = null,
    string? ConditionId = null,
    string? ConditionDescription = null,
    IReadOnlyDictionary<string, string[]>? Aspects = null,
    decimal? WeightLbs = null,
    decimal? PackageLengthIn = null,
    decimal? PackageWidthIn = null,
    decimal? PackageDepthIn = null);

public sealed record EbayDelistCommand(
    string EbayItemId,
    string? Sku,
    string Reason,
    EbayManagementSource ManagementSource,
    string? OfferId = null);

public sealed record EbayActionResult(
    EbayRelistOutcomeKind Outcome,
    string? EbayItemId,
    string? OfferId,
    string? ExternalRequestId,
    string? ErrorCode,
    string? SanitizedErrorMessage);

public sealed record EbayFeedTaskStatus(
    string TaskId,
    string FeedType,
    string Status,
    string? ResultSummary = null,
    string? ResultCsvContent = null);

public sealed record EbaySoldLineItem(
    string OrderId,
    string? LegacyItemId,
    string? Sku,
    int QuantitySold,
    DateTimeOffset SoldAt,
    string? Title = null);

public sealed record SoldOrderSyncResultDto(
    int OrdersChecked,
    int ListingsMarkedSold,
    int ListingsDecremented,
    int AlreadyProcessed);

public interface IEbayListingOperations
{
    string BuildAuthorizationUrl(string state, string redirectUri);
    string? BuildListingUrl(string ebayItemId);
    Task<EbayOAuthTokenResult> ExchangeAuthorizationCodeAsync(string code, string redirectUri, CancellationToken ct);
    Task<EbayOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct);
    Task RevokeTokenAsync(string refreshToken, CancellationToken ct);
    Task<EbayBusinessPoliciesResult> GetBusinessPoliciesAsync(string accessToken, string marketplaceId, CancellationToken ct);
    Task<EbaySellerBootstrapResult> EnsureSellerSetupAsync(string accessToken, CancellationToken ct);
    Task<IReadOnlyList<EbaySyncedListing>> SyncListingsAsync(string accessToken, CancellationToken ct);
    Task<IReadOnlyList<EbaySoldLineItem>> GetRecentSoldLineItemsAsync(string accessToken, DateTimeOffset sinceUtc, CancellationToken ct);
    Task<IReadOnlyList<EbayOrderDto>> GetRecentOrdersAsync(string accessToken, DateTimeOffset sinceUtc, int limit, CancellationToken ct);
    Task<EbayObservedState> GetCurrentListingStateAsync(string accessToken, string ebayItemId, EbayManagementSource source, CancellationToken ct);
    Task<EbayActionResult> CreateListingOnEbayAsync(string accessToken, EbayCreateListingCommand command, CancellationToken ct);
    Task<IReadOnlyDictionary<string, EbayActionResult>> BulkCreateListingsOnEbayAsync(string accessToken, IReadOnlyList<EbayCreateListingCommand> commands, CancellationToken ct);
    Task<EbayActionResult> ReviseListingOnEbayAsync(string accessToken, EbayReviseListingCommand command, CancellationToken ct);
    Task<EbayActionResult> DelistListingOnEbayAsync(string accessToken, EbayDelistCommand command, CancellationToken ct);
    Task<IReadOnlyDictionary<string, EbayActionResult>> BulkDelistListingsOnEbayAsync(string accessToken, IReadOnlyList<EbayDelistCommand> commands, CancellationToken ct);
    Task<EbayRelistResult> RelistListingAsync(string accessToken, EbayRelistCommand command, CancellationToken ct);
    Task<IReadOnlyDictionary<string, EbayRelistResult>> BulkRelistListingsOnEbayAsync(string accessToken, IReadOnlyList<EbayRelistCommand> commands, CancellationToken ct);
    Task<EbayObservedState> VerifyListingAsync(string accessToken, string ebayItemId, string? newItemId, string? externalTaskId, EbayManagementSource source, CancellationToken ct);
    Task<EbayFeedTaskStatus> SubmitCsvFeedTaskAsync(string accessToken, string csvContent, CancellationToken ct);
    Task<EbayFeedTaskStatus> GetCsvFeedTaskStatusAsync(string accessToken, string taskId, CancellationToken ct);
    Task<EbayMediaUploadResult> CreateImageFromUrlAsync(string accessToken, string sourceImageUrl, CancellationToken ct);
    Task<EbayCategoryConditionPolicy?> GetItemConditionPolicyAsync(string accessToken, string marketplaceId, string categoryId, CancellationToken ct);
    Task<EbayCompatibilityPolicy?> GetAutomotivePartsCompatibilityPolicyAsync(string accessToken, string marketplaceId, string categoryId, CancellationToken ct);
    Task<EbayCompatibilityValuesResult> GetCompatibilityPropertyValuesAsync(string accessToken, string categoryTreeId, string categoryId, string compatibilityProperty, IReadOnlyDictionary<string, string>? filter, CancellationToken ct);
    Task<IReadOnlyList<EbayRateLimitEntry>> GetRateLimitsAsync(string accessToken, string? apiName, CancellationToken ct);
    Task<IReadOnlyList<EbayCategorySuggestion>> GetCategorySuggestionsAsync(string accessToken, string query, string categoryTreeId, CancellationToken ct);
    Task<IReadOnlyList<EbayCategoryAspect>> GetItemAspectsForCategoryAsync(string accessToken, string categoryTreeId, string categoryId, CancellationToken ct);
}

public sealed record OperationExecutionContext(
    ListingOperation Operation,
    Listing Listing,
    EbayAccount Account);

public sealed record PagedListingsQueryResult(
    IReadOnlyList<Listing> Items,
    int Page,
    int PageSize,
    int FilteredCount,
    int AllCount,
    int FitmentCount,
    int LowStockCount,
    int WithPhotosCount);

public sealed record ListingLookupItem(
    Guid ListingId,
    Guid EbayAccountId,
    string EbayItemId,
    string? Sku,
    ListingStatus Status,
    decimal Price,
    string Currency,
    int Quantity,
    EbayManagementSource ManagementSource,
    string MarketplaceId,
    string Title);

public interface IRelisterRepository
{
    Task<TenantLimit> GetOrCreateTenantLimitAsync(Guid tenantId, CancellationToken ct);
    Task<TenantLimit> UpdateTenantLimitsAsync(Guid tenantId, Guid userId, int dailyCreateCap, int dailyReviseCap, int dailyRelistCap, int dailyDelistCap, int csvMaxAgeHours, bool tenantPause, DateTimeOffset now, CancellationToken ct);
    Task<bool> IsGlobalPausedAsync(CancellationToken ct);
    Task<int> CountDailyOperationsAsync(Guid tenantId, DateTimeOffset sinceUtc, CancellationToken ct);
    Task<int> CountDailyOperationsByActionAsync(Guid tenantId, DateTimeOffset sinceUtc, OperationAction[] actions, CancellationToken ct);
    Task<EbayAccount?> GetEbayAccountAsync(Guid tenantId, Guid ebayAccountId, CancellationToken ct);
    Task<EbayAccount?> GetPrimaryEbayAccountAsync(Guid tenantId, CancellationToken ct);
    Task<Listing?> GetListingAsync(Guid tenantId, Guid listingId, CancellationToken ct);
    Task<IReadOnlyList<Listing>> GetListingsAsync(Guid tenantId, ListingStatus? status, string? search, CancellationToken ct);
    Task<PagedListingsQueryResult> GetListingsPagedAsync(Guid tenantId, ListingStatus status, int page, int pageSize, string? tab, string? search, string? sort, CancellationToken ct);
    Task<IReadOnlyList<ListingLookupItem>> LookupListingsByIdentifiersAsync(Guid tenantId, IReadOnlyList<string> itemIds, IReadOnlyList<string> skus, CancellationToken ct);
    Task<bool> HasActiveOperationForListingAsync(Guid tenantId, Guid listingId, OperationAction action, CancellationToken ct);
    Task<ListingOperation?> GetOperationByIdempotencyKeyAsync(Guid tenantId, string idempotencyKey, CancellationToken ct);
    Task<ListingOperation?> GetOperationAsync(Guid tenantId, Guid operationId, CancellationToken ct);
    Task<IReadOnlyList<ListingOperation>> GetOperationsAsync(Guid tenantId, int page, int pageSize, CancellationToken ct);
    Task<int> CountOperationsAsync(Guid tenantId, CancellationToken ct);
    Task<IReadOnlyList<OperationEvent>> GetOperationEventsAsync(Guid tenantId, Guid operationId, CancellationToken ct);
    Task<IReadOnlyList<ListingOperation>> GetOperationsForListingAsync(Guid tenantId, Guid listingId, int limit, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<OperationEvent>>> GetOperationEventsByOperationIdsAsync(Guid tenantId, IReadOnlyList<Guid> operationIds, CancellationToken ct);
    Task<InventoryCsvImport?> GetLatestCsvImportAsync(Guid tenantId, CancellationToken ct);
    Task<IReadOnlyList<InventoryCsvRow>> GetCsvRowsForSkuAsync(Guid tenantId, Guid importId, string inventorySku, CancellationToken ct);
    Task<SkuMapping?> GetSkuMappingAsync(Guid tenantId, string ebaySku, CancellationToken ct);
    Task<IReadOnlyList<SkuMapping>> GetSkuMappingsAsync(Guid tenantId, CancellationToken ct);
    Task<PagedResult<SkuMapping>> GetSkuMappingsPagedAsync(Guid tenantId, int page, int pageSize, string? search, CancellationToken ct);

    /// <summary>
    /// Loads operation + listing + account by opaque OperationId (for background worker).
    /// </summary>
    Task<OperationExecutionContext?> GetOperationExecutionContextAsync(Guid operationId, CancellationToken ct);

    /// <summary>
    /// Atomically transitions Queued -> Running using optimistic concurrency / row count check.
    /// Prevents double execution if an outbox message is dispatched more than once.
    /// </summary>
    Task<bool> TryClaimOperationForExecutionAsync(Guid operationId, DateTimeOffset now, CancellationToken ct);
    Task<bool> TryCancelOperationAsync(Guid tenantId, Guid operationId, Guid userId, DateTimeOffset now, CancellationToken ct);
    Task<IReadOnlyList<Guid>> GetDueRetryOperationIdsAsync(DateTimeOffset now, int batchSize, CancellationToken ct);
    Task<IReadOnlyList<Guid>> GetActiveEbayAccountTenantIdsAsync(CancellationToken ct);
    Task<IReadOnlyList<WebhookEvent>> ClaimUnprocessedWebhookEventsAsync(int batchSize, CancellationToken ct);
    Task ProcessWebhookAccountDeletionAsync(Guid webhookRowId, Guid? tenantId, DateTimeOffset now, CancellationToken ct);
    Task SetTenantPauseAsync(Guid tenantId, bool paused, DateTimeOffset now, CancellationToken ct);
    Task AnonymizeAndDeleteAccountAsync(Guid tenantId, Guid userId, DateTimeOffset now, CancellationToken ct);
    Task<IReadOnlyList<ListingLineage>> GetLineagesAsync(Guid tenantId, CancellationToken ct);

    Task AddOperationWithOutboxAsync(
        ListingOperation operation,
        OperationEvent initialEvent,
        OutboxMessage outboxMessage,
        AuditLog auditLog,
        CancellationToken ct);

    Task RecordOperationTransitionAsync(
        ListingOperation operation,
        OperationEvent transitionEvent,
        AuditLog? auditLog = null,
        ListingLineage? lineage = null,
        OutboxMessage? outboxMessage = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<OutboxMessage>> ClaimUndispatchedOutboxAsync(int batchSize, CancellationToken ct);
    Task MarkOutboxDispatchedAsync(Guid outboxId, DateTimeOffset dispatchedAt, CancellationToken ct);

    Task UpsertSyncedListingsAsync(Guid tenantId, Guid ebayAccountId, IReadOnlyList<EbaySyncedListing> syncedListings, DateTimeOffset syncedAt, CancellationToken ct);
    Task<SoldOrderSyncResultDto> ApplySoldOrdersAsync(Guid tenantId, Guid ebayAccountId, IReadOnlyList<EbaySoldLineItem> soldItems, DateTimeOffset now, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, string>> GetLatestSnapshotsForListingsAsync(Guid tenantId, IReadOnlyList<Guid> listingIds, CancellationToken ct);
    Task<Listing> CreateListingAsync(Listing listing, ListingSnapshot snapshot, ListingOperation operation, OperationEvent opEvent, AuditLog auditLog, CancellationToken ct);
    Task<Listing?> UpdateListingAsync(Guid tenantId, Guid listingId, Guid userId, string title, decimal price, int quantity, string? sku, string? categoryId, bool? hasFitment, string? snapshotJson, string changeSummaryJson, DateTimeOffset now, CancellationToken ct);
    Task<Listing?> DelistListingAsync(Guid tenantId, Guid listingId, Guid userId, string reason, DateTimeOffset now, CancellationToken ct);
    Task RecordFailedDelistOperationAsync(Guid tenantId, Guid listingId, Guid ebayAccountId, Guid userId, string? sku, string ebayItemId, string reason, string failureCode, string failureReason, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
    Task MarkListingRelistedAsync(Guid tenantId, Guid listingId, string? newEbayItemId, DateTimeOffset now, CancellationToken ct);
    Task SaveCsvImportAsync(InventoryCsvImport import, IReadOnlyList<InventoryCsvRow> rows, IReadOnlyList<SkuMapping> autoMappings, AuditLog auditLog, CancellationToken ct);
    Task UpsertEbayAccountAsync(EbayAccount account, AuditLog auditLog, CancellationToken ct);
    Task<EbayAccount?> FindActiveEbayAccountInOtherTenantAsync(Guid currentTenantId, string ebayUserId, CancellationToken ct);
    Task<SkuMapping?> UpdateSkuMappingAsync(Guid tenantId, Guid mappingId, string inventorySku, string status, DateTimeOffset now, CancellationToken ct);
    Task<DashboardSummaryDto> GetDashboardSummaryAsync(Guid tenantId, DateTimeOffset todayStartUtc, CancellationToken ct);
    Task<ListingHealthDto> GetListingHealthAsync(Guid tenantId, CancellationToken ct);

    Task<IReadOnlyList<BulkImportBatchSummaryDto>> GetBulkImportBatchesAsync(Guid tenantId, int limit, CancellationToken ct);
    Task<BulkImportBatchDetailDto?> GetBulkImportBatchDetailAsync(Guid tenantId, Guid batchId, CancellationToken ct);
    Task<PagedResult<BulkImportRowDto>> GetBulkImportRowsPagedAsync(Guid tenantId, Guid batchId, int page, int pageSize, string? filter, string? search, CancellationToken ct);
    Task<BulkImportBatchDetailDto> CreateBulkImportBatchAsync(Guid tenantId, Guid userId, SaveBulkImportBatchRequest request, DateTimeOffset now, CancellationToken ct);
    Task<BulkImportBatchDetailDto?> UpdateBulkImportBatchAsync(Guid tenantId, Guid userId, Guid batchId, SaveBulkImportBatchRequest request, DateTimeOffset now, CancellationToken ct);
    Task<BulkImportBatchSummaryDto?> GetBulkImportBatchSummaryAsync(Guid tenantId, Guid batchId, CancellationToken ct);
    Task<(string? InfoPreamble, string ColumnsJson, string FileName, string Status)?> GetBulkImportBatchMetaAsync(Guid tenantId, Guid batchId, CancellationToken ct);
    Task<IReadOnlyList<BulkImportRowDto>> GetPendingBulkImportRowsChunkAsync(Guid tenantId, Guid batchId, int take, bool includeFailed, CancellationToken ct);
    Task<int> CountPendingBulkImportRowsAsync(Guid tenantId, Guid batchId, bool includeFailed, CancellationToken ct);
    Task<BulkImportBatchSummaryDto> CreateStreamingBulkBatchHeaderAsync(Guid tenantId, Guid userId, string fileName, string? infoPreamble, string columnsJson, string status, DateTimeOffset now, CancellationToken ct);
    Task AppendBulkImportRowsChunkAsync(Guid tenantId, Guid batchId, IReadOnlyList<SaveBulkImportRowInput> rows, CancellationToken ct);
    Task FinalizeStreamingBulkBatchCountsAsync(Guid tenantId, Guid batchId, int totalRows, int validRows, int blockedRows, int pushedRows, DateTimeOffset now, CancellationToken ct);
    Task<(Guid TenantId, Guid UserId, Guid BatchId)?> GetNextQueuedBulkImportBatchAsync(CancellationToken ct);
    Task<int> ResetFailedBulkImportRowsToPendingAsync(Guid tenantId, Guid batchId, DateTimeOffset now, CancellationToken ct);
    Task<HashSet<string>> GetActiveListingSkusAsync(Guid tenantId, CancellationToken ct);
    Task<bool> UpdateBulkImportRowResultAsync(Guid tenantId, Guid batchId, Guid rowId, UpdateBulkImportRowResultRequest request, DateTimeOffset now, CancellationToken ct);
    Task<bool> SetBulkImportBatchStatusAsync(Guid tenantId, Guid batchId, string status, DateTimeOffset now, CancellationToken ct, string? pausedReason = null);
    Task<bool> DeleteBulkImportBatchAsync(Guid tenantId, Guid userId, Guid batchId, DateTimeOffset now, CancellationToken ct);

    // Cached eBay Metadata & Taxonomy lookups (prevents burning the 5,000 calls/day Taxonomy/Metadata quota)
    Task<FitmentCompatibilityCacheEntry?> GetFitmentCacheAsync(string categoryTreeId, string categoryId, string propertyName, string filterHash, DateTimeOffset now, CancellationToken ct);
    Task UpsertFitmentCacheAsync(FitmentCompatibilityCacheEntry entry, CancellationToken ct);
    Task<CategoryConditionPolicyCacheEntry?> GetCategoryConditionPolicyCacheAsync(string marketplaceId, string categoryId, DateTimeOffset now, CancellationToken ct);
    Task UpsertCategoryConditionPolicyCacheAsync(CategoryConditionPolicyCacheEntry entry, CancellationToken ct);
}

public sealed record EmailSendResult(bool Sent, string Mode, string Message);

public interface IEmailSender
{
    bool IsSmtpConfigured { get; }
    string PublicAppUrl { get; }
    Task<EmailSendResult> SendAsync(
        IReadOnlyList<string> toEmails,
        string subject,
        string htmlBody,
        string textBody,
        CancellationToken ct);
}

public enum ListingChangeEventType
{
    Created,
    Edited,
    Delisted,
    Relisted,
    BulkSummary
}

public sealed record ListingChangeNotification(
    Guid TenantId,
    Guid? ActorUserId,
    ListingChangeEventType EventType,
    string SubjectTag,
    string Title,
    string? EbayItemId = null,
    string? Sku = null,
    decimal? Price = null,
    string? Currency = null,
    int? Quantity = null,
    string? Summary = null,
    IReadOnlyList<FieldDiffDto>? Changes = null);

public interface IListingChangeNotifier
{
    Task NotifyListingChangedAsync(ListingChangeNotification notification, CancellationToken ct);
    Task<NotificationSettingsDto> GetSettingsAsync(Guid tenantId, CancellationToken ct);
    Task<NotificationSettingsDto> UpdateSettingsAsync(Guid tenantId, Guid userId, UpdateNotificationSettingsRequest request, CancellationToken ct);
    Task<EmailSendResult> SendTestEmailAsync(Guid tenantId, string fallbackEmail, CancellationToken ct);
}
