namespace Relister.Domain.Enums;

/// <summary>
/// Observed listing status on eBay.
/// </summary>
public enum ListingStatus
{
    Unknown = 0,
    Active = 1,
    Ended = 2,
    Relisted = 3
}

/// <summary>
/// Listing format classification used for capability and eligibility gating.
/// </summary>
public enum ListingFormat
{
    Unknown = 0,
    FixedPrice = 1,
    MultiVariation = 2,
    Auction = 3,
    Classified = 4
}

/// <summary>
/// Indicates how a listing was originally created/managed on eBay.
/// Third-party tools commonly use Trading API or Sell Inventory API.
/// </summary>
public enum EbayManagementSource
{
    Unknown = 0,
    InventoryApi = 1,
    TradingApi = 2,
    ThirdPartyTool = 3,
    GraphQlListingApi = 4,
    SellFeedLms = 5
}

/// <summary>
/// Operation type supported by the relister engine.
/// </summary>
public enum OperationAction
{
    Relist = 1,
    Create = 2,
    Revise = 3,
    Delist = 4,
    BulkUpload = 5
}

/// <summary>
/// Authoritative operation state stored in SQL.
/// </summary>
public enum OperationState
{
    PendingApproval = 1,
    Approved = 2,
    Queued = 3,
    Running = 4,
    Verifying = 5,
    Succeeded = 6,
    Failed = 7,
    Skipped = 8,
    RequiresReconciliation = 9,
    Cancelled = 10
}

/// <summary>
/// Status of a connected eBay seller account.
/// </summary>
public enum EbayAccountStatus
{
    Active = 1,
    Revoked = 2,
    Error = 3,
    Disconnected = 4
}

/// <summary>
/// Inventory safety policy applied during eligibility and relist preview.
/// </summary>
public enum InventoryPolicyMode
{
    EbayOnly = 1,
    FailClosedCsv = 2
}

public sealed record EligibilityIssue(string Code, string Message);
