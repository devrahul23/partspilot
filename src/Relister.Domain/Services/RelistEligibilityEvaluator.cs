using Relister.Domain.Entities;
using Relister.Domain.Enums;

namespace Relister.Domain.Services;

public sealed record EligibilityContext(
    Listing Listing,
    EbayAccount Account,
    InventoryPolicyMode PolicyMode,
    InventoryCsvImport? LatestCsvImport,
    IReadOnlyList<InventoryCsvRow> MatchingCsvRows,
    SkuMapping? SkuMapping,
    int CsvMaxAgeHours,
    bool HasActiveOperation,
    bool IsGlobalPaused,
    bool IsTenantPaused,
    bool IsDailyCapReached,
    DateTimeOffset Now);

public sealed record EligibilityEvaluationResult(
    bool IsEligible,
    InventoryPolicyMode PolicyApplied,
    Guid? InventoryCsvImportId,
    int ProposedQuantity,
    IReadOnlyList<EligibilityIssue> Blockers,
    IReadOnlyList<EligibilityIssue> Warnings);

/// <summary>
/// Deterministic fail-closed eligibility evaluator implementing v0.4 Sections 5.2 and 9.
/// </summary>
public static class RelistEligibilityEvaluator
{
    public static EligibilityEvaluationResult Evaluate(EligibilityContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var blockers = new List<EligibilityIssue>();
        var warnings = new List<EligibilityIssue>();
        var listing = ctx.Listing;

        if (ctx.IsGlobalPaused)
        {
            blockers.Add(new("GLOBAL_PAUSED", "Relisting is currently paused globally by platform operations."));
        }

        if (ctx.IsTenantPaused)
        {
            blockers.Add(new("TENANT_PAUSED", "Relisting is paused for this workspace."));
        }

        if (ctx.IsDailyCapReached)
        {
            blockers.Add(new("DAILY_CAP_REACHED", "Daily operation safety cap has been reached for this workspace."));
        }

        if (ctx.Account.Status != EbayAccountStatus.Active)
        {
            blockers.Add(new("EBAY_ACCOUNT_NOT_ACTIVE", $"Connected eBay account is in '{ctx.Account.Status}' status; reconnect required."));
        }

        if (ctx.HasActiveOperation)
        {
            blockers.Add(new("ACTIVE_OPERATION_EXISTS", "An active relist operation already exists for this listing."));
        }

        if (listing.Status != ListingStatus.Ended)
        {
            blockers.Add(new("LISTING_NOT_ENDED", $"Listing status is '{listing.Status}', not 'Ended'."));
        }

        if (listing.HasVariations || listing.Format != ListingFormat.FixedPrice)
        {
            blockers.Add(new(
                "UNSUPPORTED_LISTING_FORMAT",
                $"MVP supports single-SKU FixedPrice listings only (observed format='{listing.Format}', hasVariations={listing.HasVariations})."));
        }

        if (string.IsNullOrWhiteSpace(listing.Sku))
        {
            blockers.Add(new("MISSING_LISTING_SKU", "Listing is missing a seller SKU required for safe identification."));
        }

        if (listing.Price <= 0 || string.IsNullOrWhiteSpace(listing.Currency) || string.IsNullOrWhiteSpace(listing.MarketplaceId))
        {
            blockers.Add(new("INVALID_LISTING_COMMERCIAL_DATA", "Listing price, currency, or marketplace ID is missing or invalid."));
        }

        if (listing.HasFitment)
        {
            warnings.Add(new(
                "FITMENT_PRESERVATION_CHECK",
                "Listing has vehicle fitment/compatibility data. Confirm the selected eBay relist adapter preserves fitment."));
        }

        if (listing.ManagementSource == EbayManagementSource.ThirdPartyTool)
        {
            warnings.Add(new(
                "THIRD_PARTY_MANAGED_LISTING",
                "Listing appears managed by a third-party tool; verify capability adapter path before automating."));
        }

        int proposedQuantity = listing.Quantity;
        Guid? importId = null;

        if (ctx.PolicyMode == InventoryPolicyMode.EbayOnly)
        {
            warnings.Add(new(
                "EBAY_ONLY_POLICY",
                "No inventory CSV configured. Approval uses observed eBay quantity and does not prove physical warehouse stock."));

            if (listing.Quantity <= 0)
            {
                blockers.Add(new("INVALID_EBAY_QUANTITY", "Observed eBay listing quantity must be greater than zero."));
            }
        }
        else
        {
            // Fail-closed CSV policy (v0.4 Section 9)
            if (ctx.LatestCsvImport is null || !string.Equals(ctx.LatestCsvImport.Status, "Valid", StringComparison.OrdinalIgnoreCase))
            {
                blockers.Add(new("CSV_MISSING_OR_INVALID", "Fail-closed CSV policy is active, but no valid inventory CSV import exists."));
            }
            else
            {
                importId = ctx.LatestCsvImport.ImportId;
                var maxAge = TimeSpan.FromHours(Math.Max(1, ctx.CsvMaxAgeHours));
                if (ctx.Now - ctx.LatestCsvImport.ImportedAt > maxAge)
                {
                    blockers.Add(new(
                        "CSV_STALE",
                        $"Latest CSV import is older than the {ctx.CsvMaxAgeHours}-hour freshness window."));
                }

                if (ctx.SkuMapping is null || !string.Equals(ctx.SkuMapping.Status, "Active", StringComparison.OrdinalIgnoreCase))
                {
                    blockers.Add(new("CSV_SKU_UNMAPPED", "No active SKU mapping links this eBay SKU to an inventory CSV SKU."));
                }
                else
                {
                    if (ctx.MatchingCsvRows.Count == 0)
                    {
                        blockers.Add(new("CSV_SKU_NOT_FOUND", $"Mapped inventory SKU '{ctx.SkuMapping.InventorySku}' was not found in the latest CSV."));
                    }
                    else if (ctx.MatchingCsvRows.Count > 1)
                    {
                        blockers.Add(new("CSV_SKU_AMBIGUOUS", $"Mapped inventory SKU '{ctx.SkuMapping.InventorySku}' appears multiple times in the latest CSV."));
                    }
                    else
                    {
                        var csvQty = ctx.MatchingCsvRows[0].Quantity;
                        proposedQuantity = csvQty;
                        if (csvQty <= 0)
                        {
                            blockers.Add(new("CSV_ZERO_OR_INVALID_STOCK", $"CSV available quantity for '{ctx.SkuMapping.InventorySku}' is {csvQty}; relist blocked."));
                        }
                    }
                }
            }
        }

        return new EligibilityEvaluationResult(
            IsEligible: blockers.Count == 0,
            PolicyApplied: ctx.PolicyMode,
            InventoryCsvImportId: importId,
            ProposedQuantity: proposedQuantity,
            Blockers: blockers,
            Warnings: warnings);
    }
}
