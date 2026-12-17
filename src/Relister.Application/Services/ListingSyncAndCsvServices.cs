using System.Text.Json;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;
using Relister.Domain.Services;

namespace Relister.Application.Services;

public sealed class ListingSyncService
{
    private readonly IRelisterRepository _repo;
    private readonly IEbayListingOperations _ebay;
    private readonly ITokenVault _vault;
    private readonly IClock _clock;

    public ListingSyncService(
        IRelisterRepository repo,
        IEbayListingOperations ebay,
        ITokenVault vault,
        IClock clock)
    {
        _repo = repo;
        _ebay = ebay;
        _vault = vault;
        _clock = clock;
    }

    public async Task<int> SyncPrimaryAccountAsync(Guid tenantId, CancellationToken ct)
    {
        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct)
            ?? throw new RelistWorkflowException("EBAY_NOT_CONNECTED", "Connect an eBay seller account before syncing.", 400);

        if (account.Status != EbayAccountStatus.Active)
        {
            throw new RelistWorkflowException("EBAY_ACCOUNT_NOT_ACTIVE", "Connected eBay account requires reconnection.", 409);
        }

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);

        // Fetch listings and recent sold orders (last 14 days) in parallel so Sync eBay finishes in one pass.
        var syncTask = _ebay.SyncListingsAsync(tokenResult.AccessToken, ct);
        var soldTask = SafeGetSoldLinesAsync(tokenResult.AccessToken, ct);
        await Task.WhenAll(syncTask, soldTask);

        var synced = syncTask.Result;
        var soldLines = soldTask.Result;

        await _repo.UpsertSyncedListingsAsync(tenantId, account.EbayAccountId, synced, _clock.UtcNow, ct);
        if (soldLines.Count > 0)
        {
            await _repo.ApplySoldOrdersAsync(tenantId, account.EbayAccountId, soldLines, _clock.UtcNow, ct);
        }

        return synced.Count;
    }

    private async Task<IReadOnlyList<EbaySoldLineItem>> SafeGetSoldLinesAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            return await _ebay.GetRecentSoldLineItemsAsync(accessToken, _clock.UtcNow.AddDays(-14), ct);
        }
        catch
        {
            return Array.Empty<EbaySoldLineItem>();
        }
    }

    public async Task<SoldOrderSyncResultDto> SyncSoldOrdersAsync(Guid tenantId, int lookbackDays, CancellationToken ct)
    {
        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct)
            ?? throw new RelistWorkflowException("EBAY_NOT_CONNECTED", "Connect an eBay seller account before syncing sold orders.", 400);

        if (account.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
        {
            throw new RelistWorkflowException("EBAY_ACCOUNT_NOT_ACTIVE", "Connected eBay account requires reconnection.", 409);
        }

        var days = Math.Clamp(lookbackDays, 1, 90);
        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
        var soldLines = await _ebay.GetRecentSoldLineItemsAsync(tokenResult.AccessToken, _clock.UtcNow.AddDays(-days), ct);
        return await _repo.ApplySoldOrdersAsync(tenantId, account.EbayAccountId, soldLines, _clock.UtcNow, ct);
    }

    public async Task<EbayOrdersSummaryDto> GetRecentOrdersAsync(Guid tenantId, int lookbackDays, CancellationToken ct)
    {
        var days = Math.Clamp(lookbackDays, 1, 90);
        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        if (account is null || account.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
        {
            return new EbayOrdersSummaryDto(0, 0, 0, 0, 0m, "USD", days, Array.Empty<EbayOrderDto>());
        }

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
        var orders = await _ebay.GetRecentOrdersAsync(tokenResult.AccessToken, _clock.UtcNow.AddDays(-days), 100, ct);

        int needsShipping = 0, shipped = 0, cancelled = 0;
        decimal revenue = 0m;
        var currency = orders.FirstOrDefault()?.Currency ?? "USD";

        foreach (var o in orders)
        {
            var isCancelled = string.Equals(o.CancelState, "CANCELED", StringComparison.OrdinalIgnoreCase);
            if (isCancelled)
            {
                cancelled++;
                continue;
            }

            revenue += o.TotalAmount;
            if (string.Equals(o.FulfillmentStatus, "FULFILLED", StringComparison.OrdinalIgnoreCase))
            {
                shipped++;
            }
            else
            {
                needsShipping++;
            }
        }

        return new EbayOrdersSummaryDto(
            TotalOrders: orders.Count,
            NeedsShippingCount: needsShipping,
            ShippedCount: shipped,
            CancelledCount: cancelled,
            TotalRevenue: revenue,
            Currency: currency,
            LookbackDays: days,
            Orders: orders);
    }
}

public sealed class InventoryCsvService
{
    private readonly IRelisterRepository _repo;
    private readonly IClock _clock;

    public InventoryCsvService(IRelisterRepository repo, IClock clock)
    {
        _repo = repo;
        _clock = clock;
    }

    public async Task<InventoryCsvImportDto> ImportCsvAsync(
        Guid tenantId,
        Guid userId,
        string untrustedFileName,
        string csvContent,
        long byteLength,
        CancellationToken ct)
    {
        var validation = CsvSafetyValidator.ValidateAndParse(csvContent, byteLength);
        if (!validation.IsValid)
        {
            throw new RelistWorkflowException("INVALID_CSV", string.Join(" ", validation.Errors), 400);
        }

        var now = _clock.UtcNow;
        var importId = Guid.NewGuid();
        var safeFileName = Path.GetFileName(untrustedFileName);
        if (string.IsNullOrWhiteSpace(safeFileName) || CsvSafetyValidator.IsPotentialFormula(safeFileName))
        {
            safeFileName = "inventory-upload.csv";
        }

        var import = new InventoryCsvImport
        {
            ImportId = importId,
            TenantId = tenantId,
            FileName = safeFileName,
            ImportedAt = now,
            Status = "Valid",
            RowCount = validation.Rows.Count,
            ValidationSummary = validation.Warnings.Count > 0
                ? string.Join("; ", validation.Warnings.Take(5))
                : "All rows validated.",
            CreatedAt = now,
            UpdatedAt = now
        };

        var rows = validation.Rows.Select(r => new InventoryCsvRow
        {
            RowId = Guid.NewGuid(),
            TenantId = tenantId,
            ImportId = importId,
            Sku = r.Sku,
            Quantity = r.Quantity
        }).ToList();

        // Auto-create exact 1:1 SKU mappings for any newly seen SKUs
        var existingMappings = await _repo.GetSkuMappingsAsync(tenantId, ct);
        var existingSet = existingMappings.Select(m => m.EbaySku).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var autoMappings = rows
            .Select(r => r.Sku)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(sku => !existingSet.Contains(sku))
            .Select(sku => new SkuMapping
            {
                MappingId = Guid.NewGuid(),
                TenantId = tenantId,
                EbaySku = sku,
                InventorySku = sku,
                Status = "Active",
                CreatedAt = now,
                UpdatedAt = now
            })
            .ToList();

        var audit = new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "InventoryCsvImported",
            EntityType = "InventoryCsvImport",
            EntityId = importId.ToString("N"),
            At = now,
            DetailsJson = JsonSerializer.Serialize(new { rowCount = rows.Count, autoMapped = autoMappings.Count })
        };

        await _repo.SaveCsvImportAsync(import, rows, autoMappings, audit, ct);

        return new InventoryCsvImportDto(
            import.ImportId,
            import.FileName,
            import.ImportedAt,
            import.Status,
            import.RowCount,
            import.ValidationSummary);
    }
}
