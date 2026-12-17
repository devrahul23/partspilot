using Relister.Domain.Enums;

namespace Relister.Contracts.Dtos;

public sealed record ListingDetailsDto(
    string? Subtitle,
    string? ConditionId,
    string? ConditionDescription,
    string? Description,
    string? Brand,
    string? ManufacturerPartNumber,
    string? OemPartNumber,
    string? InterchangePartNumber,
    string? PlacementOnVehicle,
    bool UniversalFitment,
    string? Warranty,
    string? Prop65Warning,
    IReadOnlyList<string> ImageUrls,
    decimal? WeightLbs,
    decimal? PackageLengthIn,
    decimal? PackageWidthIn,
    decimal? PackageDepthIn,
    int? DispatchTimeMax,
    string? ShippingProfileName,
    string? ReturnProfileName,
    string? PaymentProfileName,
    IReadOnlyList<FitmentEntryDto>? FitmentVehicles = null,
    string? DonorVin = null,
    string? Mileage = null,
    string? PartGrade = null,
    string? HollanderInterchange = null,
    string? StockNumber = null);

public sealed record ListingDto(
    Guid ListingId,
    Guid EbayAccountId,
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
    DateTimeOffset LastSyncedAt,
    bool IsEligible,
    IReadOnlyList<EligibilityIssue> Blockers,
    IReadOnlyList<EligibilityIssue> Warnings,
    IReadOnlyList<string>? ImageUrls = null,
    ListingDetailsDto? Details = null,
    string? EbayItemUrl = null);

public sealed record RelistPreviewResponse(
    Guid ListingId,
    string EbayItemId,
    string? Sku,
    string Title,
    decimal Price,
    string Currency,
    int ProposedQuantity,
    InventoryPolicyMode PolicyApplied,
    Guid? InventoryCsvImportId,
    bool IsEligible,
    IReadOnlyList<EligibilityIssue> Blockers,
    IReadOnlyList<EligibilityIssue> Warnings,
    string ExactActionSummary,
    string PreviewHash,
    DateTimeOffset PreviewedAt);

public sealed record RelistApprovalRequest(
    string PreviewHash,
    string? Notes = null);

public sealed record OperationEventDto(
    Guid EventId,
    OperationState? FromState,
    OperationState ToState,
    DateTimeOffset At,
    string? DetailJson);

public sealed record OperationDto(
    Guid OperationId,
    Guid ListingId,
    Guid EbayAccountId,
    string EbayItemId,
    OperationAction Action,
    OperationState State,
    int Attempts,
    DateTimeOffset? NextRetryAt,
    string? ExternalIdsJson,
    string? FailureCode,
    string? FailureReason,
    DateTimeOffset ApprovedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<OperationEventDto>? Events = null);

public sealed record InventoryCsvImportDto(
    Guid ImportId,
    string FileName,
    DateTimeOffset ImportedAt,
    string Status,
    int RowCount,
    string? ValidationSummary);

public sealed record SkuMappingDto(
    Guid MappingId,
    string EbaySku,
    string InventorySku,
    string Status,
    DateTimeOffset UpdatedAt);

public sealed record EbayConnectUrlResponse(string AuthorizationUrl, string State);

public sealed record EbayAccountDto(
    Guid EbayAccountId,
    string EbayUserId,
    EbayAccountStatus Status,
    string Scopes,
    DateTimeOffset? LastSyncAt);

public sealed record DashboardSummaryDto(
    DateTimeOffset? LastSyncAt,
    int TotalListings,
    int EndedCandidatesCount,
    int EligibleCandidatesCount,
    int BlockedCandidatesCount,
    int OperationsSucceeded,
    int OperationsFailed,
    int OperationsRequiresReconciliation,
    int DailyOperationCap,
    int DailyOperationsUsed,
    bool IsTenantPaused,
    bool IsGlobalPaused);

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int Total);

public sealed record LoginRequest(string Email, string Password);

public sealed record RegisterRequest(
    string WorkspaceName,
    string Email,
    string Password,
    string? InviteCode = null);

public sealed record RegistrationConfigDto(
    bool RegistrationEnabled,
    bool InviteCodeRequired,
    bool IsDevelopment);

public sealed record DeleteAccountRequest(string Password);

public sealed record TeamMemberDto(
    Guid UserId,
    string Email,
    string Role,
    DateTimeOffset CreatedAt,
    bool IsCurrentUser);

public sealed record AddTeamMemberRequest(
    string Email,
    string Password,
    string Role = "Operator");

public sealed record ForgotPasswordRequest(string Email);

public sealed record ForgotPasswordResponse(
    string Message,
    string? DevResetUrl = null);

public sealed record ResetPasswordRequest(
    string Token,
    string NewPassword);

public sealed record ChangePasswordRequest(
    string CurrentPassword,
    string NewPassword);

public sealed record ChangeEmailRequest(
    string NewEmail,
    string CurrentPassword);

public sealed record OwnerResetMemberPasswordRequest(string NewPassword);

public sealed record NotificationSettingsDto(
    bool EnableListingChangeEmails,
    bool NotifyOnCreate,
    bool NotifyOnEdit,
    bool NotifyOnDelist,
    bool NotifyOnRelist,
    bool NotifyOnBulkSummary,
    string RecipientEmails,
    bool SmtpConfigured);

public sealed record UpdateNotificationSettingsRequest(
    bool EnableListingChangeEmails,
    bool NotifyOnCreate,
    bool NotifyOnEdit,
    bool NotifyOnDelist,
    bool NotifyOnRelist,
    bool NotifyOnBulkSummary,
    string? RecipientEmails);

public sealed record TestEmailResponse(
    bool Sent,
    string Mode,
    string Message);

public sealed record EbayOrderLineItemDto(
    string LineItemId,
    string? LegacyItemId,
    string? Sku,
    string Title,
    int Quantity,
    decimal LineTotal,
    string Currency,
    string FulfillmentStatus,
    DateTimeOffset? ShipByDate,
    string? EbayItemUrl = null);

public sealed record EbayOrderDto(
    string OrderId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastModifiedAt,
    string FulfillmentStatus,
    string PaymentStatus,
    string CancelState,
    string BuyerUsername,
    decimal TotalAmount,
    string Currency,
    string? ShipToName,
    string? ShipToLocation,
    string? ShippingService,
    DateTimeOffset? ShipByDate,
    IReadOnlyList<EbayOrderLineItemDto> LineItems);

public sealed record EbayOrdersSummaryDto(
    int TotalOrders,
    int NeedsShippingCount,
    int ShippedCount,
    int CancelledCount,
    decimal TotalRevenue,
    string Currency,
    int LookbackDays,
    IReadOnlyList<EbayOrderDto> Orders);

public sealed record UpdateSkuMappingRequest(string InventorySku, string Status);

public sealed record LoginResponse(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    Guid UserId,
    Guid TenantId,
    string Email,
    string Role,
    string? TenantName = null);

public sealed record AccountDeletionChallengeResponse(string ChallengeResponse);

public sealed record FitmentEntryDto(
    string Year,
    string Make,
    string Model,
    string? Trim = null,
    string? Engine = null,
    string? Notes = null);

public sealed record CreateListingRequest(
    string Sku,
    string Title,
    string? Subtitle,
    string CategoryId,
    string ConditionId,
    string? ConditionDescription,
    decimal Price,
    string Currency,
    int Quantity,
    string? Description,
    string Brand,
    string? ManufacturerPartNumber,
    string? OemPartNumber,
    string? InterchangePartNumber,
    string? PlacementOnVehicle,
    bool UniversalFitment,
    string? Warranty,
    string? Prop65Warning,
    IReadOnlyList<string> ImageUrls,
    decimal? WeightLbs,
    decimal? PackageLengthIn,
    decimal? PackageWidthIn,
    decimal? PackageDepthIn,
    int DispatchTimeMax,
    string? ShippingProfileName,
    string? ReturnProfileName,
    string? PaymentProfileName,
    IReadOnlyList<FitmentEntryDto>? FitmentVehicles = null,
    string? Source = null,
    string? DonorVin = null,
    string? Mileage = null,
    string? PartGrade = null,
    string? HollanderInterchange = null,
    string? StockNumber = null,
    string? Upc = null,
    string? Ean = null,
    string? Epid = null,
    string? SecondaryCategoryId = null,
    IReadOnlyList<string>? StoreCategoryNames = null,
    bool BestOfferEnabled = false,
    decimal? BestOfferAutoAcceptPrice = null,
    decimal? MinimumBestOfferPrice = null,
    IReadOnlyDictionary<string, string[]>? ExtraAspects = null);

public sealed record DelistListingRequest(string? Reason = null);

public sealed record BulkDelistCsvRowRequest(
    int RowNumber,
    string? ItemId,
    string? Sku,
    string? Reason = null);

public sealed record BulkDelistCsvRequest(
    IReadOnlyList<BulkDelistCsvRowRequest> Rows,
    string? DefaultReason = null);

public sealed record BulkDelistCsvRowResultDto(
    int RowNumber,
    string? ItemId,
    string? Sku,
    string Status,
    string? Error,
    DateTimeOffset Timestamp);

public sealed record BulkDelistCsvResultDto(
    int Requested,
    int Delisted,
    int Skipped,
    int Failed,
    string? PausedReason,
    IReadOnlyList<BulkDelistCsvRowResultDto> Results);

public sealed record BulkPriceUpdateRequest(
    IReadOnlyList<Guid> ListingIds,
    string Mode, // "Percent", "FixedDelta", "SetExact"
    decimal Value);

public sealed record BulkStockUpdateRequest(
    IReadOnlyList<Guid> ListingIds,
    string Mode, // "SetExact", "Delta"
    int Value);

public sealed record BulkDelistRequest(
    IReadOnlyList<Guid> ListingIds,
    string? Reason = null);

public sealed record BulkActionResultDto(
    int Requested,
    int Succeeded,
    int Failed,
    IReadOnlyList<string> Errors);

public sealed record SafetyLimitsDto(
    int DailyCreateCap,
    int DailyReviseCap,
    int DailyRelistCap,
    int DailyDelistCap,
    int CreateUsedToday,
    int ReviseUsedToday,
    int RelistUsedToday,
    int DelistUsedToday,
    int CsvMaxAgeHours,
    InventoryPolicyMode InventoryPolicy,
    bool TenantPause,
    bool GlobalPause);

public sealed record UpdateSafetyLimitsRequest(
    int DailyCreateCap,
    int DailyReviseCap,
    int DailyRelistCap,
    int DailyDelistCap,
    int CsvMaxAgeHours,
    bool TenantPause);

public sealed record BulkImportRowDto(
    Guid RowId,
    int RowNumber,
    string? Sku,
    string CellsJson,
    string FitmentJson,
    string ValidationErrorsJson,
    string PushState,
    string? PushError,
    DateTimeOffset? PushTimestamp,
    string? CreatedEbayItemId,
    bool IsDeleted);

public sealed record BulkImportBatchSummaryDto(
    Guid BatchId,
    string FileName,
    string Status,
    int TotalRows,
    int ValidRows,
    int BlockedRows,
    int PushedRows,
    int FailedRows,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? PausedReason = null);

public sealed record BulkImportBatchDetailDto(
    Guid BatchId,
    string FileName,
    string? InfoPreamble,
    string ColumnsJson,
    string Status,
    int TotalRows,
    int ValidRows,
    int BlockedRows,
    int PushedRows,
    int FailedRows,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<BulkImportRowDto> Rows);

public sealed record SaveBulkImportRowInput(
    Guid? RowId,
    int RowNumber,
    string? Sku,
    string CellsJson,
    string FitmentJson,
    string ValidationErrorsJson,
    string PushState,
    string? PushError,
    DateTimeOffset? PushTimestamp,
    string? CreatedEbayItemId,
    bool IsDeleted);

public sealed record SaveBulkImportBatchRequest(
    string FileName,
    string? InfoPreamble,
    string ColumnsJson,
    string Status,
    int TotalRows,
    int ValidRows,
    int BlockedRows,
    int PushedRows,
    int FailedRows,
    IReadOnlyList<SaveBulkImportRowInput> Rows);

public sealed record UpdateBulkImportRowResultRequest(
    string PushState,
    string? PushError,
    DateTimeOffset? PushTimestamp,
    string? CreatedEbayItemId);

public sealed record FieldDiffDto(
    string Field,
    string? OldValue,
    string? NewValue);

public sealed record ListingHistoryEntryDto(
    Guid OperationId,
    string Action,
    string State,
    DateTimeOffset At,
    IReadOnlyList<FieldDiffDto> Changes,
    bool CanRevert,
    string? Summary);

public sealed record BulkBatchPushResultDto(
    Guid BatchId,
    string Status,
    int TotalProcessed,
    int Succeeded,
    int Failed,
    int RemainingPending,
    string? PausedReason = null);

public sealed record UpdateListingRequest(
    string Title,
    decimal Price,
    int Quantity,
    string? Sku = null,
    string? Subtitle = null,
    string? CategoryId = null,
    string? ConditionId = null,
    string? ConditionDescription = null,
    string? Description = null,
    string? Brand = null,
    string? ManufacturerPartNumber = null,
    string? OemPartNumber = null,
    string? InterchangePartNumber = null,
    string? PlacementOnVehicle = null,
    bool? UniversalFitment = null,
    string? Warranty = null,
    string? Prop65Warning = null,
    IReadOnlyList<string>? ImageUrls = null,
    decimal? WeightLbs = null,
    decimal? PackageLengthIn = null,
    decimal? PackageWidthIn = null,
    decimal? PackageDepthIn = null,
    int? DispatchTimeMax = null,
    string? ShippingProfileName = null,
    string? ReturnProfileName = null,
    string? PaymentProfileName = null,
    IReadOnlyList<FitmentEntryDto>? FitmentVehicles = null,
    string? DonorVin = null,
    string? Mileage = null,
    string? PartGrade = null,
    string? HollanderInterchange = null,
    string? StockNumber = null);

public sealed record VinDecodeResultDto(
    string Vin,
    string? Year,
    string? Make,
    string? Model,
    string? Trim,
    string? Engine,
    string? BodyClass,
    string? DriveType,
    string Summary);

public sealed record PagedListingsResultDto(
    IReadOnlyList<ListingDto> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int AllCount,
    int FitmentCount,
    int LowStockCount,
    int WithPhotosCount,
    int EligibleCount,
    int BlockedCount);

public sealed record StreamingBulkUploadResultDto(
    Guid BatchId,
    string FileName,
    string Mode,
    string Status,
    int TotalRows,
    int ValidRows,
    int BlockedRows,
    int MatchedListings,
    int AlreadyInTargetState,
    int NotFoundCount,
    bool WillUseFeedApiInProduction,
    string EngineHint);

public sealed record BulkBatchPreFlightDto(
    Guid BatchId,
    string FileName,
    string Mode,
    int TotalRows,
    int ReadyRows,
    int BlockedRows,
    int AlreadyPushedRows,
    int FailedRows,
    int EstimatedSeconds,
    string ExecutionStrategy);

public sealed record ListingHealthDto(
    int ActiveCount,
    int EndedCount,
    int HealthScore,
    int MissingPhotosCount,
    int MissingFitmentCount,
    int MissingPartNumbersCount,
    int LowStockCount,
    int OutOfStockCount);

public sealed record EbayRateLimitDto(
    string ApiName,
    string ResourceName,
    int Limit,
    int Remaining,
    int TimeWindowSeconds,
    DateTimeOffset ResetAt);

public sealed record EbayEnvironmentDto(
    string Environment,
    bool IsProduction,
    bool UseMock,
    bool FeedApiAvailable,
    string BulkEngineSummary);

public sealed record ProductionFeedSubmitResultDto(
    Guid BatchId,
    string Mode,
    int TotalRowsSubmitted,
    int FeedChunksSubmitted,
    IReadOnlyList<string> TaskIds,
    string Status,
    string Message);

public sealed record ProductionFeedTaskItemDto(
    string TaskId,
    string FeedType,
    string Status,
    string? SummaryJson,
    bool HasResultReport);

public sealed record ProductionFeedStatusResultDto(
    Guid BatchId,
    IReadOnlyList<ProductionFeedTaskItemDto> Tasks,
    int RowsUpdatedFromReport);
