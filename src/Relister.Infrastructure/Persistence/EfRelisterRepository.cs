using Microsoft.EntityFrameworkCore;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;
using Relister.Domain.Services;

namespace Relister.Infrastructure.Persistence;

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public sealed class EfRelisterRepository : IRelisterRepository
{
    private readonly RelisterDbContext _db;

    public EfRelisterRepository(RelisterDbContext db)
    {
        _db = db;
    }

    public async Task<TenantLimit> GetOrCreateTenantLimitAsync(Guid tenantId, CancellationToken ct)
    {
        var existing = await _db.TenantLimits.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (existing is not null)
        {
            return existing;
        }

        var now = DateTimeOffset.UtcNow;
        var created = new TenantLimit
        {
            TenantId = tenantId,
            DailyOperationCap = 50,
            DailyCreateCap = 500,
            DailyReviseCap = 1000,
            DailyRelistCap = 50,
            DailyDelistCap = 100,
            TenantPause = false,
            CsvMaxAgeHours = 24,
            InventoryPolicy = InventoryPolicyMode.EbayOnly,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.TenantLimits.Add(created);
        await _db.SaveChangesAsync(ct);
        return created;
    }

    public async Task<TenantLimit> UpdateTenantLimitsAsync(
        Guid tenantId,
        Guid userId,
        int dailyCreateCap,
        int dailyReviseCap,
        int dailyRelistCap,
        int dailyDelistCap,
        int csvMaxAgeHours,
        bool tenantPause,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var limit = await GetOrCreateTenantLimitAsync(tenantId, ct);
        limit.DailyCreateCap = dailyCreateCap;
        limit.DailyReviseCap = dailyReviseCap;
        limit.DailyRelistCap = dailyRelistCap;
        limit.DailyOperationCap = dailyRelistCap;
        limit.DailyDelistCap = dailyDelistCap;
        limit.CsvMaxAgeHours = csvMaxAgeHours;
        limit.TenantPause = tenantPause;
        limit.UpdatedAt = now;

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "SafetyLimitsUpdated",
            EntityType = "TenantLimit",
            EntityId = tenantId.ToString("N"),
            At = now,
            DetailsJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                dailyCreateCap,
                dailyReviseCap,
                dailyRelistCap,
                dailyDelistCap,
                csvMaxAgeHours,
                tenantPause
            })
        });

        await _db.SaveChangesAsync(ct);
        return limit;
    }

    public async Task<bool> IsGlobalPausedAsync(CancellationToken ct)
    {
        var flag = await _db.SystemFlags.AsNoTracking()
            .FirstOrDefaultAsync(x => x.FlagKey == "GlobalPause", ct);
        return flag?.IsEnabled == true;
    }

    public Task<int> CountDailyOperationsAsync(Guid tenantId, DateTimeOffset sinceUtc, CancellationToken ct) =>
        _db.ListingOperations.IgnoreQueryFilters()
            .CountAsync(x => x.TenantId == tenantId && x.CreatedAt >= sinceUtc && x.Action == OperationAction.Relist, ct);

    public Task<int> CountDailyOperationsByActionAsync(Guid tenantId, DateTimeOffset sinceUtc, OperationAction[] actions, CancellationToken ct) =>
        _db.ListingOperations.IgnoreQueryFilters()
            .CountAsync(x => x.TenantId == tenantId && x.CreatedAt >= sinceUtc && actions.Contains(x.Action), ct);

    public Task<EbayAccount?> GetEbayAccountAsync(Guid tenantId, Guid ebayAccountId, CancellationToken ct) =>
        _db.EbayAccounts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.EbayAccountId == ebayAccountId, ct);

    public Task<EbayAccount?> GetPrimaryEbayAccountAsync(Guid tenantId, CancellationToken ct) =>
        _db.EbayAccounts.IgnoreQueryFilters()
            .OrderByDescending(x => x.Status == EbayAccountStatus.Active)
            .ThenByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);

    public Task<Listing?> GetListingAsync(Guid tenantId, Guid listingId, CancellationToken ct) =>
        _db.Listings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ListingId == listingId, ct);

    public async Task<IReadOnlyList<Listing>> GetListingsAsync(Guid tenantId, ListingStatus? status, string? search, CancellationToken ct)
    {
        var query = _db.Listings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId);

        // Scope listings to the currently active eBay store when connected so switching stores never mixes catalogs.
        // When disconnected, keep showing the most recent store's listings in read-only archive mode.
        var primaryAccount = await GetPrimaryEbayAccountAsync(tenantId, ct);
        if (primaryAccount is not null)
        {
            query = query.Where(x => x.EbayAccountId == primaryAccount.EbayAccountId);
        }

        if (status.HasValue)
        {
            query = query.Where(x => x.Status == status.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(x =>
                x.Title.Contains(term) ||
                x.EbayItemId.Contains(term) ||
                (x.Sku != null && x.Sku.Contains(term)));
        }

        return await query
            .OrderByDescending(x => x.Status == ListingStatus.Ended)
            .ThenByDescending(x => x.LastSyncedAt)
            .ToListAsync(ct);
    }

    public async Task<PagedListingsQueryResult> GetListingsPagedAsync(
        Guid tenantId,
        ListingStatus status,
        int page,
        int pageSize,
        string? tab,
        string? search,
        string? sort,
        CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 200);

        var baseQuery = _db.Listings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status == status);

        var primaryAccount = await GetPrimaryEbayAccountAsync(tenantId, ct);
        if (primaryAccount is not null)
        {
            baseQuery = baseQuery.Where(x => x.EbayAccountId == primaryAccount.EbayAccountId);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            baseQuery = baseQuery.Where(x =>
                x.Title.Contains(term) ||
                x.EbayItemId.Contains(term) ||
                (x.Sku != null && x.Sku.Contains(term)));
        }

        // Fast SQL aggregate counts for KPI cards & tab badges (zero row materialization!)
        var allCount = await baseQuery.CountAsync(ct);
        var fitmentCount = await baseQuery.CountAsync(x => x.HasFitment, ct);
        var lowStockCount = await baseQuery.CountAsync(x => x.Quantity <= 5, ct);
        var withPhotosCount = status == ListingStatus.Active
            ? await _db.ListingSnapshots.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.TenantId == tenantId && baseQuery.Any(l => l.ListingId == s.ListingId) && s.SnapshotJson.Contains("\"ImageUrls\":[\"http"))
                .Select(s => s.ListingId)
                .Distinct()
                .CountAsync(ct)
            : 0;

        var filteredQuery = (tab ?? "all").ToLowerInvariant() switch
        {
            "fitment" => baseQuery.Where(x => x.HasFitment),
            "lowstock" => baseQuery.Where(x => x.Quantity <= 5),
            _ => baseQuery
        };

        var filteredCount = (tab ?? "all").ToLowerInvariant() switch
        {
            "fitment" => fitmentCount,
            "lowstock" => lowStockCount,
            _ => allCount
        };

        var ordered = (sort ?? "newest").ToLowerInvariant() switch
        {
            "price_asc" => filteredQuery.OrderBy(x => x.Price).ThenBy(x => x.ListingId),
            "price_desc" => filteredQuery.OrderByDescending(x => x.Price).ThenBy(x => x.ListingId),
            "qty_asc" => filteredQuery.OrderBy(x => x.Quantity).ThenByDescending(x => x.LastSyncedAt),
            "title_asc" => filteredQuery.OrderBy(x => x.Title).ThenBy(x => x.ListingId),
            _ => filteredQuery.OrderByDescending(x => x.LastSyncedAt).ThenByDescending(x => x.UpdatedAt)
        };

        var items = await ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedListingsQueryResult(
            items,
            page,
            pageSize,
            filteredCount,
            allCount,
            fitmentCount,
            lowStockCount,
            withPhotosCount);
    }

    public async Task<IReadOnlyList<ListingLookupItem>> LookupListingsByIdentifiersAsync(
        Guid tenantId,
        IReadOnlyList<string> itemIds,
        IReadOnlyList<string> skus,
        CancellationToken ct)
    {
        if (itemIds.Count == 0 && skus.Count == 0)
        {
            return Array.Empty<ListingLookupItem>();
        }

        var query = _db.Listings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId);

        var primaryAccount = await GetPrimaryEbayAccountAsync(tenantId, ct);
        if (primaryAccount is not null)
        {
            query = query.Where(x => x.EbayAccountId == primaryAccount.EbayAccountId);
        }

        if (itemIds.Count > 0 && skus.Count > 0)
        {
            query = query.Where(x => itemIds.Contains(x.EbayItemId) || (x.Sku != null && skus.Contains(x.Sku)));
        }
        else if (itemIds.Count > 0)
        {
            query = query.Where(x => itemIds.Contains(x.EbayItemId));
        }
        else
        {
            query = query.Where(x => x.Sku != null && skus.Contains(x.Sku));
        }

        return await query
            .Select(x => new ListingLookupItem(
                x.ListingId,
                x.EbayAccountId,
                x.EbayItemId,
                x.Sku,
                x.Status,
                x.Price,
                x.Currency,
                x.Quantity,
                x.ManagementSource,
                x.MarketplaceId,
                x.Title))
            .ToListAsync(ct);
    }

    public Task<bool> HasActiveOperationForListingAsync(Guid tenantId, Guid listingId, OperationAction action, CancellationToken ct) =>
        _db.ListingOperations.IgnoreQueryFilters()
            .AnyAsync(x =>
                x.TenantId == tenantId &&
                x.ListingId == listingId &&
                x.Action == action &&
                x.State != OperationState.Succeeded &&
                x.State != OperationState.Failed &&
                x.State != OperationState.Skipped &&
                x.State != OperationState.Cancelled,
                ct);

    public Task<ListingOperation?> GetOperationByIdempotencyKeyAsync(Guid tenantId, string idempotencyKey, CancellationToken ct) =>
        _db.ListingOperations.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, ct);

    public Task<ListingOperation?> GetOperationAsync(Guid tenantId, Guid operationId, CancellationToken ct) =>
        _db.ListingOperations.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.OperationId == operationId, ct);

    public async Task<IReadOnlyList<ListingOperation>> GetOperationsAsync(Guid tenantId, int page, int pageSize, CancellationToken ct) =>
        await _db.ListingOperations.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.CreatedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

    public Task<int> CountOperationsAsync(Guid tenantId, CancellationToken ct) =>
        _db.ListingOperations.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId, ct);

    public async Task<IReadOnlyList<OperationEvent>> GetOperationEventsAsync(Guid tenantId, Guid operationId, CancellationToken ct) =>
        await _db.OperationEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OperationId == operationId)
            .OrderBy(x => x.At)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ListingOperation>> GetOperationsForListingAsync(Guid tenantId, Guid listingId, int limit, CancellationToken ct) =>
        await _db.ListingOperations.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ListingId == listingId)
            .OrderByDescending(x => x.CreatedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync(ct);

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<OperationEvent>>> GetOperationEventsByOperationIdsAsync(
        Guid tenantId,
        IReadOnlyList<Guid> operationIds,
        CancellationToken ct)
    {
        if (operationIds.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<OperationEvent>>();
        }

        var rows = await _db.OperationEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && operationIds.Contains(x.OperationId))
            .OrderBy(x => x.At)
            .ToListAsync(ct);

        return rows
            .GroupBy(x => x.OperationId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<OperationEvent>)g.ToList());
    }

    public Task<InventoryCsvImport?> GetLatestCsvImportAsync(Guid tenantId, CancellationToken ct) =>
        _db.InventoryCsvImports.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.ImportedAt)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<InventoryCsvRow>> GetCsvRowsForSkuAsync(Guid tenantId, Guid importId, string inventorySku, CancellationToken ct) =>
        await _db.InventoryCsvRows.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ImportId == importId && x.Sku == inventorySku)
            .ToListAsync(ct);

    public Task<SkuMapping?> GetSkuMappingAsync(Guid tenantId, string ebaySku, CancellationToken ct) =>
        _db.SkuMappings.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.EbaySku == ebaySku, ct);

    public async Task<IReadOnlyList<SkuMapping>> GetSkuMappingsAsync(Guid tenantId, CancellationToken ct) =>
        await _db.SkuMappings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderBy(x => x.EbaySku)
            .ToListAsync(ct);

    public async Task<PagedResult<SkuMapping>> GetSkuMappingsPagedAsync(Guid tenantId, int page, int pageSize, string? search, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 200);

        var query = _db.SkuMappings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(x => x.EbaySku.Contains(term) || x.InventorySku.Contains(term));
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderBy(x => x.EbaySku)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedResult<SkuMapping>(items, page, pageSize, total);
    }

    public async Task<OperationExecutionContext?> GetOperationExecutionContextAsync(Guid operationId, CancellationToken ct)
    {
        var op = await _db.ListingOperations.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.OperationId == operationId, ct);
        if (op is null) return null;

        var listing = await _db.Listings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == op.TenantId && x.ListingId == op.ListingId, ct);
        var account = await _db.EbayAccounts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == op.TenantId && x.EbayAccountId == op.EbayAccountId, ct);

        return listing is null || account is null
            ? null
            : new OperationExecutionContext(op, listing, account);
    }

    public async Task<bool> TryClaimOperationForExecutionAsync(Guid operationId, DateTimeOffset now, CancellationToken ct)
    {
        // Atomic compare-and-set transition: Queued -> Running (only when retry time has arrived)
        var rowsAffected = await _db.ListingOperations.IgnoreQueryFilters()
            .Where(x => x.OperationId == operationId
                && x.State == OperationState.Queued
                && (x.NextRetryAt == null || x.NextRetryAt <= now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.State, OperationState.Running)
                .SetProperty(x => x.NextRetryAt, (DateTimeOffset?)null)
                .SetProperty(x => x.UpdatedAt, now)
                .SetProperty(x => x.RowVersion, x => x.RowVersion + 1),
                ct);

        if (rowsAffected == 1)
        {
            DetachTrackedOperation(operationId);
        }

        return rowsAffected == 1;
    }

    private void DetachTrackedOperation(Guid operationId)
    {
        var tracked = _db.ChangeTracker.Entries<ListingOperation>()
            .FirstOrDefault(e => e.Entity.OperationId == operationId);
        if (tracked is not null)
        {
            tracked.State = EntityState.Detached;
        }
    }

    public async Task<bool> TryCancelOperationAsync(Guid tenantId, Guid operationId, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var existing = await _db.ListingOperations.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.OperationId == operationId, ct);
        if (existing is null) return false;

        var rowsAffected = await _db.ListingOperations.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId
                && x.OperationId == operationId
                && (x.State == OperationState.PendingApproval
                    || x.State == OperationState.Approved
                    || x.State == OperationState.Queued))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.State, OperationState.Cancelled)
                .SetProperty(x => x.NextRetryAt, (DateTimeOffset?)null)
                .SetProperty(x => x.UpdatedAt, now)
                .SetProperty(x => x.RowVersion, x => x.RowVersion + 1),
                ct);

        if (rowsAffected != 1) return false;

        DetachTrackedOperation(operationId);

        _db.OperationEvents.Add(new OperationEvent
        {
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            OperationId = operationId,
            FromState = existing.State,
            ToState = OperationState.Cancelled,
            At = now,
            DetailJson = "{\"cancelledBySeller\":true}"
        });

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "OperationCancelled",
            EntityType = "ListingOperation",
            EntityId = operationId.ToString("N"),
            At = now
        });

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<Guid>> GetDueRetryOperationIdsAsync(DateTimeOffset now, int batchSize, CancellationToken ct) =>
        await _db.ListingOperations.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.State == OperationState.Queued && x.NextRetryAt != null && x.NextRetryAt <= now)
            .OrderBy(x => x.NextRetryAt)
            .Take(batchSize)
            .Select(x => x.OperationId)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<Guid>> GetActiveEbayAccountTenantIdsAsync(CancellationToken ct) =>
        await _db.EbayAccounts.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == EbayAccountStatus.Active)
            .Select(x => x.TenantId)
            .Distinct()
            .ToListAsync(ct);

    public async Task<IReadOnlyList<WebhookEvent>> ClaimUnprocessedWebhookEventsAsync(int batchSize, CancellationToken ct) =>
        await _db.WebhookEvents.AsNoTracking()
            .Where(x => x.ProcessedAt == null && x.SignatureValid)
            .OrderBy(x => x.ReceivedAt)
            .Take(batchSize)
            .ToListAsync(ct);

    public async Task ProcessWebhookAccountDeletionAsync(Guid webhookRowId, Guid? tenantId, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        if (tenantId.HasValue)
        {
            var accounts = await _db.EbayAccounts.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId.Value)
                .ToListAsync(ct);
            foreach (var acc in accounts)
            {
                acc.Status = EbayAccountStatus.Disconnected;
                acc.EncryptedRefreshToken = string.Empty;
                acc.UpdatedAt = now;
                _db.AuditLogs.Add(new AuditLog
                {
                    AuditLogId = Guid.NewGuid(),
                    TenantId = acc.TenantId,
                    Action = "EbayAccountDeletionWebhookProcessed",
                    EntityType = "EbayAccount",
                    EntityId = acc.EbayAccountId.ToString("N"),
                    At = now
                });
            }
        }

        await _db.WebhookEvents
            .Where(x => x.WebhookEventRowId == webhookRowId && x.ProcessedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProcessedAt, now), ct);

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task SetTenantPauseAsync(Guid tenantId, bool paused, DateTimeOffset now, CancellationToken ct)
    {
        var limit = await GetOrCreateTenantLimitAsync(tenantId, ct);
        limit.TenantPause = paused;
        limit.UpdatedAt = now;
        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            Action = paused ? "TenantPaused" : "TenantResumed",
            EntityType = "TenantLimit",
            EntityId = tenantId.ToString("N"),
            At = now
        });
        await _db.SaveChangesAsync(ct);
    }

    public async Task AnonymizeAndDeleteAccountAsync(Guid tenantId, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        var tenant = await _db.Tenants.FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (tenant is not null)
        {
            tenant.Name = $"Deleted-{tenantId:N}";
            tenant.Status = "Deleted";
            tenant.UpdatedAt = now;
        }

        var users = await _db.Users.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ToListAsync(ct);
        foreach (var u in users)
        {
            u.Email = $"deleted-{u.UserId:N}@anonymized.local";
            u.PasswordHash = string.Empty;
            u.UpdatedAt = now;
        }

        var accounts = await _db.EbayAccounts.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ToListAsync(ct);
        foreach (var acc in accounts)
        {
            acc.EncryptedRefreshToken = string.Empty;
            acc.Status = EbayAccountStatus.Disconnected;
            acc.UpdatedAt = now;
        }

        await _db.RefreshTokens
            .Where(x => x.TenantId == tenantId && x.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "AccountDeletedAndAnonymized",
            EntityType = "Tenant",
            EntityId = tenantId.ToString("N"),
            At = now
        });

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ListingLineage>> GetLineagesAsync(Guid tenantId, CancellationToken ct) =>
        await _db.ListingLineages.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

    public async Task AddOperationWithOutboxAsync(
        ListingOperation operation,
        OperationEvent initialEvent,
        OutboxMessage outboxMessage,
        AuditLog auditLog,
        CancellationToken ct)
    {
        operation.RowVersion = 1;
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        _db.ListingOperations.Add(operation);
        await _db.SaveChangesAsync(ct);

        _db.OperationEvents.Add(initialEvent);
        _db.OutboxMessages.Add(outboxMessage);
        _db.AuditLogs.Add(auditLog);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task RecordOperationTransitionAsync(
        ListingOperation operation,
        OperationEvent transitionEvent,
        AuditLog? auditLog = null,
        ListingLineage? lineage = null,
        OutboxMessage? outboxMessage = null,
        CancellationToken ct = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        operation.RowVersion += 1;
        _db.ListingOperations.Update(operation);
        _db.OperationEvents.Add(transitionEvent);
        if (auditLog is not null) _db.AuditLogs.Add(auditLog);
        if (lineage is not null) _db.ListingLineages.Add(lineage);
        if (outboxMessage is not null) _db.OutboxMessages.Add(outboxMessage);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<OutboxMessage>> ClaimUndispatchedOutboxAsync(int batchSize, CancellationToken ct) =>
        await _db.OutboxMessages.AsNoTracking()
            .Where(x => x.DispatchedAt == null)
            .OrderBy(x => x.CreatedAt)
            .Take(batchSize)
            .ToListAsync(ct);

    public async Task MarkOutboxDispatchedAsync(Guid outboxId, DateTimeOffset dispatchedAt, CancellationToken ct)
    {
        await _db.OutboxMessages
            .Where(x => x.Id == outboxId && x.DispatchedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DispatchedAt, dispatchedAt), ct);
    }

    public async Task UpsertSyncedListingsAsync(
        Guid tenantId,
        Guid ebayAccountId,
        IReadOnlyList<EbaySyncedListing> syncedListings,
        DateTimeOffset syncedAt,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        var existing = await _db.Listings.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.EbayAccountId == ebayAccountId)
            .ToDictionaryAsync(x => x.EbayItemId, StringComparer.Ordinal, ct);

        var existingBySku = existing.Values
            .Where(x => !string.IsNullOrWhiteSpace(x.Sku))
            .GroupBy(x => x.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var snapshotsToAdd = new List<ListingSnapshot>(syncedListings.Count);

        foreach (var item in syncedListings)
        {
            if (!existing.TryGetValue(item.EbayItemId, out var entity)
                && !string.IsNullOrWhiteSpace(item.Sku))
            {
                existingBySku.TryGetValue(item.Sku!, out entity);
            }

            if (entity is not null)
            {
                entity.EbayItemId = item.EbayItemId;
                entity.Sku = item.Sku;
                entity.MarketplaceId = item.MarketplaceId;
                entity.CategoryId = item.CategoryId;
                entity.Title = item.Title;
                entity.Price = item.Price;
                entity.Currency = item.Currency;
                entity.Quantity = item.Quantity;
                entity.Status = item.Status;
                entity.Format = item.Format;
                entity.ManagementSource = item.ManagementSource;
                entity.HasVariations = item.HasVariations;
                entity.HasFitment = item.HasFitment;
                entity.EndedAt = item.EndedAt;
                entity.LastSyncedAt = syncedAt;
                entity.UpdatedAt = syncedAt;
                entity.RowVersion += 1;
            }
            else
            {
                entity = new Listing
                {
                    ListingId = Guid.NewGuid(),
                    TenantId = tenantId,
                    EbayAccountId = ebayAccountId,
                    EbayItemId = item.EbayItemId,
                    Sku = item.Sku,
                    MarketplaceId = item.MarketplaceId,
                    CategoryId = item.CategoryId,
                    Title = item.Title,
                    Price = item.Price,
                    Currency = item.Currency,
                    Quantity = item.Quantity,
                    Status = item.Status,
                    Format = item.Format,
                    ManagementSource = item.ManagementSource,
                    HasVariations = item.HasVariations,
                    HasFitment = item.HasFitment,
                    EndedAt = item.EndedAt,
                    LastSyncedAt = syncedAt,
                    CreatedAt = syncedAt,
                    UpdatedAt = syncedAt,
                    RowVersion = 1
                };
                _db.Listings.Add(entity);
            }

            snapshotsToAdd.Add(new ListingSnapshot
            {
                SnapshotId = Guid.NewGuid(),
                TenantId = tenantId,
                ListingId = entity.ListingId,
                SnapshotJson = item.SanitizedSnapshotJson,
                CapturedAt = syncedAt,
                CreatedAt = syncedAt,
                UpdatedAt = syncedAt
            });
        }

        // Clean up orphaned INV-* unpublished draft placeholders that have no operations referencing them
        var syncedItemIds = syncedListings.Select(x => x.EbayItemId).ToHashSet(StringComparer.Ordinal);
        var orphanDraftIds = existing.Values
            .Where(x => x.EbayItemId.StartsWith("INV-", StringComparison.OrdinalIgnoreCase) && !syncedItemIds.Contains(x.EbayItemId))
            .Select(x => x.ListingId)
            .ToList();
        if (orphanDraftIds.Count > 0)
        {
            var referencedIds = await _db.ListingOperations.IgnoreQueryFilters()
                .Where(o => o.TenantId == tenantId && orphanDraftIds.Contains(o.ListingId))
                .Select(o => o.ListingId)
                .Distinct()
                .ToListAsync(ct);
            var safeDeleteIds = orphanDraftIds.Except(referencedIds).ToList();
            if (safeDeleteIds.Count > 0)
            {
                await _db.ListingSnapshots.IgnoreQueryFilters()
                    .Where(s => s.TenantId == tenantId && safeDeleteIds.Contains(s.ListingId))
                    .ExecuteDeleteAsync(ct);
                await _db.Listings.IgnoreQueryFilters()
                    .Where(l => l.TenantId == tenantId && safeDeleteIds.Contains(l.ListingId))
                    .ExecuteDeleteAsync(ct);
            }
        }

        // Save Listings first so SQL Server FK_ListingSnapshots_Listings is satisfied before inserting snapshots
        await _db.SaveChangesAsync(ct);

        _db.ListingSnapshots.AddRange(snapshotsToAdd);
        var account = await _db.EbayAccounts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.EbayAccountId == ebayAccountId, ct);
        if (account is not null)
        {
            account.LastSyncAt = syncedAt;
            account.UpdatedAt = syncedAt;
        }

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<SoldOrderSyncResultDto> ApplySoldOrdersAsync(
        Guid tenantId,
        Guid ebayAccountId,
        IReadOnlyList<EbaySoldLineItem> soldItems,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (soldItems.Count == 0)
        {
            return new SoldOrderSyncResultDto(0, 0, 0, 0);
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var listings = await _db.Listings.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.EbayAccountId == ebayAccountId)
            .ToListAsync(ct);

        var byItemId = listings
            .GroupBy(x => x.EbayItemId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var bySku = listings
            .Where(x => !string.IsNullOrWhiteSpace(x.Sku))
            .GroupBy(x => x.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var candidateKeys = soldItems
            .Select(s => $"sold:{s.OrderId}:{s.LegacyItemId ?? s.Sku}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existingKeys = await _db.ListingOperations.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && candidateKeys.Contains(x.IdempotencyKey))
            .Select(x => x.IdempotencyKey)
            .ToListAsync(ct);
        var processedSet = new HashSet<string>(existingKeys, StringComparer.OrdinalIgnoreCase);

        int markedSold = 0;
        int decremented = 0;
        int alreadyProcessed = 0;
        var eventsToAdd = new List<OperationEvent>();
        var auditsToAdd = new List<AuditLog>();

        foreach (var sold in soldItems)
        {
            var idemKey = $"sold:{sold.OrderId}:{sold.LegacyItemId ?? sold.Sku}";
            if (!processedSet.Add(idemKey))
            {
                alreadyProcessed++;
                continue;
            }

            Listing? target = null;
            if (!string.IsNullOrWhiteSpace(sold.LegacyItemId))
            {
                byItemId.TryGetValue(sold.LegacyItemId.Trim(), out target);
            }
            if (target is null && !string.IsNullOrWhiteSpace(sold.Sku))
            {
                bySku.TryGetValue(sold.Sku.Trim(), out target);
            }

            if (target is null || target.Status != ListingStatus.Active) continue;

            var oldQty = target.Quantity;
            var newQty = Math.Max(0, oldQty - sold.QuantitySold);
            target.Quantity = newQty;
            target.UpdatedAt = now;
            target.LastSyncedAt = now;
            target.RowVersion += 1;

            if (newQty <= 0)
            {
                target.Status = ListingStatus.Ended;
                target.EndedAt = sold.SoldAt;
                markedSold++;
            }
            else
            {
                decremented++;
            }

            var opId = Guid.NewGuid();
            var detailJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                action = "SoldOnEbay",
                orderId = sold.OrderId,
                ebayItemId = target.EbayItemId,
                sku = target.Sku,
                quantitySold = sold.QuantitySold,
                remainingQuantity = newQty,
                summary = newQty <= 0
                    ? $"Sold on eBay Order {sold.OrderId} (Qty {oldQty} → 0 · Marked Ended)"
                    : $"Sold on eBay Order {sold.OrderId} (Qty {oldQty} → {newQty})"
            });

            _db.ListingOperations.Add(new ListingOperation
            {
                OperationId = opId,
                TenantId = tenantId,
                ListingId = target.ListingId,
                EbayAccountId = ebayAccountId,
                Action = newQty <= 0 ? OperationAction.Delist : OperationAction.Revise,
                State = OperationState.Succeeded,
                IdempotencyKey = idemKey,
                RequestHash = opId.ToString("N"),
                PreviewHash = opId.ToString("N"),
                Attempts = 1,
                ExternalIdsJson = detailJson,
                RowVersion = 1,
                CreatedAt = now,
                UpdatedAt = now
            });

            eventsToAdd.Add(new OperationEvent
            {
                EventId = Guid.NewGuid(),
                TenantId = tenantId,
                OperationId = opId,
                FromState = OperationState.Running,
                ToState = OperationState.Succeeded,
                At = now,
                DetailJson = detailJson
            });

            auditsToAdd.Add(new AuditLog
            {
                AuditLogId = Guid.NewGuid(),
                TenantId = tenantId,
                Action = "ListingSoldOnEbay",
                EntityType = "Listing",
                EntityId = target.ListingId.ToString("N"),
                At = now,
                DetailsJson = detailJson
            });
        }

        // Save Listings + ListingOperations before OperationEvents (SQL Server FK order)
        await _db.SaveChangesAsync(ct);

        if (eventsToAdd.Count > 0) _db.OperationEvents.AddRange(eventsToAdd);
        if (auditsToAdd.Count > 0) _db.AuditLogs.AddRange(auditsToAdd);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new SoldOrderSyncResultDto(soldItems.Count, markedSold, decremented, alreadyProcessed);
    }

    public async Task SaveCsvImportAsync(
        InventoryCsvImport import,
        IReadOnlyList<InventoryCsvRow> rows,
        IReadOnlyList<SkuMapping> autoMappings,
        AuditLog auditLog,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        _db.InventoryCsvImports.Add(import);
        await _db.SaveChangesAsync(ct);

        _db.InventoryCsvRows.AddRange(rows);
        if (autoMappings.Count > 0) _db.SkuMappings.AddRange(autoMappings);
        _db.AuditLogs.Add(auditLog);

        // Automatically switch tenant policy to FailClosedCsv once seller uploads a CSV
        var limit = await GetOrCreateTenantLimitAsync(import.TenantId, ct);
        limit.InventoryPolicy = InventoryPolicyMode.FailClosedCsv;
        limit.UpdatedAt = import.ImportedAt;

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task UpsertEbayAccountAsync(EbayAccount account, AuditLog auditLog, CancellationToken ct)
    {
        var existing = await _db.EbayAccounts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == account.TenantId && x.EbayUserId == account.EbayUserId, ct);

        if (existing is not null)
        {
            existing.EncryptedRefreshToken = account.EncryptedRefreshToken;
            existing.KeyVersion = account.KeyVersion;
            existing.Scopes = account.Scopes;
            existing.Status = account.Status;
            existing.UpdatedAt = account.UpdatedAt;
        }
        else
        {
            _db.EbayAccounts.Add(account);
        }

        _db.AuditLogs.Add(auditLog);
        await _db.SaveChangesAsync(ct);
    }

    public Task<EbayAccount?> FindActiveEbayAccountInOtherTenantAsync(
        Guid currentTenantId,
        string ebayUserId,
        CancellationToken ct)
    {
        var normalized = ebayUserId.Trim().ToLowerInvariant();
        return _db.EbayAccounts.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.TenantId != currentTenantId
                     && x.Status == EbayAccountStatus.Active
                     && x.EbayUserId.ToLower() == normalized,
                ct);
    }

    public async Task<SkuMapping?> UpdateSkuMappingAsync(
        Guid tenantId,
        Guid mappingId,
        string inventorySku,
        string status,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var mapping = await _db.SkuMappings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.MappingId == mappingId, ct);
        if (mapping is null) return null;

        mapping.InventorySku = inventorySku.Trim();
        mapping.Status = status.Trim();
        mapping.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return mapping;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetLatestSnapshotsForListingsAsync(
        Guid tenantId,
        IReadOnlyList<Guid> listingIds,
        CancellationToken ct)
    {
        if (listingIds.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        var rows = await _db.ListingSnapshots.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && listingIds.Contains(x.ListingId))
            .OrderByDescending(x => x.CapturedAt)
            .Select(x => new { x.ListingId, x.SnapshotJson })
            .ToListAsync(ct);

        var result = new Dictionary<Guid, string>();
        foreach (var row in rows)
        {
            result.TryAdd(row.ListingId, row.SnapshotJson);
        }

        return result;
    }

    public async Task<Listing> CreateListingAsync(
        Listing listing,
        ListingSnapshot snapshot,
        ListingOperation operation,
        OperationEvent opEvent,
        AuditLog auditLog,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            // Upsert if this eBay Item ID was already persisted for this account (prevents UQ_Listings_Tenant_Account_Item conflicts on retry)
            var existing = await _db.Listings.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x =>
                    x.TenantId == listing.TenantId
                    && x.EbayAccountId == listing.EbayAccountId
                    && x.EbayItemId == listing.EbayItemId, ct);

            Listing persisted;
            if (existing is not null)
            {
                existing.Sku = listing.Sku;
                existing.CategoryId = listing.CategoryId;
                existing.Title = listing.Title;
                existing.Price = listing.Price;
                existing.Currency = listing.Currency;
                existing.Quantity = listing.Quantity;
                existing.Status = listing.Status;
                existing.ManagementSource = listing.ManagementSource;
                existing.HasFitment = listing.HasFitment;
                existing.LastSyncedAt = listing.LastSyncedAt;
                existing.UpdatedAt = listing.UpdatedAt;
                existing.RowVersion += 1;
                persisted = existing;

                snapshot.ListingId = existing.ListingId;
                operation.ListingId = existing.ListingId;
                auditLog.EntityId = existing.ListingId.ToString("N");
            }
            else
            {
                _db.Listings.Add(listing);
                persisted = listing;
            }

            // 1. Persist Listing first (satisfies FK_ListingSnapshots_Listings & FK_ListingOperations_Listings)
            await _db.SaveChangesAsync(ct);

            // 2. Persist Snapshot & ListingOperation (satisfies FK_OperationEvents_Ops)
            _db.ListingSnapshots.Add(snapshot);
            _db.ListingOperations.Add(operation);
            await _db.SaveChangesAsync(ct);

            // 3. Persist OperationEvent & AuditLog
            _db.OperationEvents.Add(opEvent);
            _db.AuditLogs.Add(auditLog);
            await _db.SaveChangesAsync(ct);

            await tx.CommitAsync(ct);
            return persisted;
        }
        catch
        {
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<Listing?> UpdateListingAsync(
        Guid tenantId,
        Guid listingId,
        Guid userId,
        string title,
        decimal price,
        int quantity,
        string? sku,
        string? categoryId,
        bool? hasFitment,
        string? snapshotJson,
        string changeSummaryJson,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var listing = await _db.Listings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ListingId == listingId, ct);
        if (listing is null) return null;

        listing.Title = title.Trim();
        listing.Price = price;
        listing.Quantity = quantity;
        if (!string.IsNullOrWhiteSpace(sku)) listing.Sku = sku.Trim();
        if (!string.IsNullOrWhiteSpace(categoryId)) listing.CategoryId = categoryId.Trim();
        if (hasFitment.HasValue) listing.HasFitment = hasFitment.Value;
        listing.UpdatedAt = now;
        listing.RowVersion += 1;

        if (!string.IsNullOrWhiteSpace(snapshotJson))
        {
            _db.ListingSnapshots.Add(new ListingSnapshot
            {
                SnapshotId = Guid.NewGuid(),
                TenantId = tenantId,
                ListingId = listingId,
                SnapshotJson = snapshotJson,
                CapturedAt = now,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        var opId = Guid.NewGuid();
        _db.ListingOperations.Add(new ListingOperation
        {
            OperationId = opId,
            TenantId = tenantId,
            ListingId = listingId,
            EbayAccountId = listing.EbayAccountId,
            Action = OperationAction.Revise,
            State = OperationState.Succeeded,
            IdempotencyKey = $"revise:{listingId:N}:{opId:N}",
            RequestHash = opId.ToString("N"),
            PreviewHash = opId.ToString("N"),
            ApprovedBy = userId,
            ApprovedAt = now,
            Attempts = 1,
            ExternalIdsJson = changeSummaryJson,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        });

        // Save Listing + Snapshot + ListingOperation before OperationEvent (FK_OperationEvents_Ops)
        await _db.SaveChangesAsync(ct);

        _db.OperationEvents.Add(new OperationEvent
        {
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            OperationId = opId,
            FromState = OperationState.Approved,
            ToState = OperationState.Succeeded,
            At = now,
            DetailJson = changeSummaryJson
        });

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "ListingEdited",
            EntityType = "Listing",
            EntityId = listingId.ToString("N"),
            At = now,
            DetailsJson = changeSummaryJson
        });

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return listing;
    }

    public async Task<Listing?> DelistListingAsync(
        Guid tenantId,
        Guid listingId,
        Guid userId,
        string reason,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var listing = await _db.Listings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ListingId == listingId, ct);
        if (listing is null) return null;

        listing.Status = ListingStatus.Ended;
        listing.EndedAt = now;
        listing.UpdatedAt = now;
        listing.RowVersion += 1;

        var opId = Guid.NewGuid();
        var detailJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            action = "Delist",
            sku = listing.Sku,
            ebayItemId = listing.EbayItemId,
            reason
        });

        _db.ListingOperations.Add(new ListingOperation
        {
            OperationId = opId,
            TenantId = tenantId,
            ListingId = listingId,
            EbayAccountId = listing.EbayAccountId,
            Action = OperationAction.Delist,
            State = OperationState.Succeeded,
            IdempotencyKey = $"delist:{listingId:N}:{opId:N}",
            RequestHash = opId.ToString("N"),
            PreviewHash = opId.ToString("N"),
            ApprovedBy = userId,
            ApprovedAt = now,
            Attempts = 1,
            ExternalIdsJson = detailJson,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        });

        // Save Listing + ListingOperation before OperationEvent (FK_OperationEvents_Ops)
        await _db.SaveChangesAsync(ct);

        _db.OperationEvents.Add(new OperationEvent
        {
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            OperationId = opId,
            FromState = OperationState.Approved,
            ToState = OperationState.Succeeded,
            At = now,
            DetailJson = detailJson
        });

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "ListingDelisted",
            EntityType = "Listing",
            EntityId = listingId.ToString("N"),
            At = now,
            DetailsJson = detailJson
        });

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return listing;
    }

    public async Task RecordFailedDelistOperationAsync(
        Guid tenantId,
        Guid listingId,
        Guid ebayAccountId,
        Guid userId,
        string? sku,
        string ebayItemId,
        string reason,
        string failureCode,
        string failureReason,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var opId = Guid.NewGuid();
        var detailJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            action = "Delist",
            sku,
            ebayItemId,
            reason,
            failureCode,
            failureReason
        });

        _db.ListingOperations.Add(new ListingOperation
        {
            OperationId = opId,
            TenantId = tenantId,
            ListingId = listingId,
            EbayAccountId = ebayAccountId,
            Action = OperationAction.Delist,
            State = OperationState.Failed,
            IdempotencyKey = $"delist-fail:{listingId:N}:{opId:N}",
            RequestHash = opId.ToString("N"),
            PreviewHash = opId.ToString("N"),
            ApprovedBy = userId,
            ApprovedAt = now,
            Attempts = 1,
            ExternalIdsJson = detailJson,
            FailureCode = failureCode.Length > 128 ? failureCode[..128] : failureCode,
            FailureReason = failureReason.Length > 1000 ? failureReason[..1000] : failureReason,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        });

        await _db.SaveChangesAsync(ct);

        _db.OperationEvents.Add(new OperationEvent
        {
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            OperationId = opId,
            FromState = OperationState.Running,
            ToState = OperationState.Failed,
            At = now,
            DetailJson = detailJson
        });

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "ListingDelistFailed",
            EntityType = "Listing",
            EntityId = listingId.ToString("N"),
            At = now,
            DetailsJson = detailJson
        });

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task MarkListingRelistedAsync(
        Guid tenantId,
        Guid listingId,
        string? newEbayItemId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var listing = await _db.Listings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ListingId == listingId, ct);
        if (listing is null) return;

        listing.Status = ListingStatus.Active;
        listing.EndedAt = null;
        if (!string.IsNullOrWhiteSpace(newEbayItemId))
        {
            listing.EbayItemId = newEbayItemId.Trim();
        }
        listing.LastSyncedAt = now;
        listing.UpdatedAt = now;
        listing.RowVersion += 1;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<DashboardSummaryDto> GetDashboardSummaryAsync(Guid tenantId, DateTimeOffset todayStartUtc, CancellationToken ct)
    {
        var account = await GetPrimaryEbayAccountAsync(tenantId, ct);
        var limit = await GetOrCreateTenantLimitAsync(tenantId, ct);
        var globalPaused = await IsGlobalPausedAsync(ct);

        var listingQuery = _db.Listings.IgnoreQueryFilters().Where(x => x.TenantId == tenantId);
        if (account is not null)
        {
            listingQuery = listingQuery.Where(x => x.EbayAccountId == account.EbayAccountId);
        }

        var totalListings = await listingQuery.CountAsync(ct);
        var endedCount = await listingQuery.CountAsync(x => x.Status == ListingStatus.Ended, ct);
        var opsSucceeded = await _db.ListingOperations.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId && x.State == OperationState.Succeeded, ct);
        var opsFailed = await _db.ListingOperations.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId && x.State == OperationState.Failed, ct);
        var opsReconcile = await _db.ListingOperations.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId && x.State == OperationState.RequiresReconciliation, ct);
        var dailyUsed = await CountDailyOperationsAsync(tenantId, todayStartUtc, ct);

        return new DashboardSummaryDto(
            account?.LastSyncAt,
            totalListings,
            endedCount,
            0, // Computed by API via RelistWorkflowService when needed
            0,
            opsSucceeded,
            opsFailed,
            opsReconcile,
            limit.DailyRelistCap > 0 ? limit.DailyRelistCap : limit.DailyOperationCap,
            dailyUsed,
            limit.TenantPause,
            globalPaused);
    }

    public async Task<ListingHealthDto> GetListingHealthAsync(Guid tenantId, CancellationToken ct)
    {
        var account = await GetPrimaryEbayAccountAsync(tenantId, ct);
        var baseQuery = _db.Listings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId);
        if (account is not null)
        {
            baseQuery = baseQuery.Where(x => x.EbayAccountId == account.EbayAccountId);
        }

        var activeQuery = baseQuery.Where(x => x.Status == ListingStatus.Active);
        var activeCount = await activeQuery.CountAsync(ct);
        var endedCount = await baseQuery.CountAsync(x => x.Status == ListingStatus.Ended, ct);

        if (activeCount == 0)
        {
            return new ListingHealthDto(0, endedCount, 100, 0, 0, 0, 0, 0);
        }

        var missingFitment = await activeQuery.CountAsync(x => !x.HasFitment, ct);
        var lowStock = await activeQuery.CountAsync(x => x.Quantity > 0 && x.Quantity <= 5, ct);
        var outOfStock = await activeQuery.CountAsync(x => x.Quantity <= 0, ct);

        var withPhotos = await _db.ListingSnapshots.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && activeQuery.Any(l => l.ListingId == s.ListingId) && s.SnapshotJson.Contains("\"ImageUrls\":[\"http"))
            .Select(s => s.ListingId)
            .Distinct()
            .CountAsync(ct);

        var withPartNumbers = await _db.ListingSnapshots.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId
                && activeQuery.Any(l => l.ListingId == s.ListingId)
                && (s.SnapshotJson.Contains("\"ManufacturerPartNumber\":\"") || s.SnapshotJson.Contains("\"OemPartNumber\":\""))
                && !(s.SnapshotJson.Contains("\"ManufacturerPartNumber\":\"\"") && s.SnapshotJson.Contains("\"OemPartNumber\":\"\"")))
            .Select(s => s.ListingId)
            .Distinct()
            .CountAsync(ct);

        var missingPhotos = Math.Max(0, activeCount - withPhotos);
        var missingPartNumbers = Math.Max(0, activeCount - withPartNumbers);

        // Weighted health score (photos 40%, part numbers 35%, stock > 0 15%, fitment 10%)
        double photoScore = 40.0 * (activeCount - missingPhotos) / activeCount;
        double mpnScore = 35.0 * (activeCount - missingPartNumbers) / activeCount;
        double stockScore = 15.0 * (activeCount - outOfStock) / activeCount;
        double fitmentScore = 10.0 * (activeCount - missingFitment) / activeCount;
        var healthScore = Math.Clamp((int)Math.Round(photoScore + mpnScore + stockScore + fitmentScore), 0, 100);

        return new ListingHealthDto(
            activeCount,
            endedCount,
            healthScore,
            missingPhotos,
            missingFitment,
            missingPartNumbers,
            lowStock,
            outOfStock);
    }

    public async Task<IReadOnlyList<BulkImportBatchSummaryDto>> GetBulkImportBatchesAsync(Guid tenantId, int limit, CancellationToken ct)
    {
        var raw = await _db.BulkImportBatches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.UpdatedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(x => new
            {
                x.BatchId, x.FileName, x.Status, x.TotalRows, x.ValidRows, x.BlockedRows,
                x.PushedRows, x.FailedRows, x.CreatedAt, x.UpdatedAt, x.InfoPreamble
            })
            .ToListAsync(ct);

        return raw.Select(x => new BulkImportBatchSummaryDto(
            x.BatchId, x.FileName, x.Status, x.TotalRows, x.ValidRows, x.BlockedRows,
            x.PushedRows, x.FailedRows, x.CreatedAt, x.UpdatedAt, ExtractPausedReason(x.InfoPreamble)))
            .ToList();
    }

    public async Task<BulkImportBatchDetailDto?> GetBulkImportBatchDetailAsync(Guid tenantId, Guid batchId, CancellationToken ct)
    {
        var batch = await _db.BulkImportBatches.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.BatchId == batchId, ct);
        if (batch is null) return null;

        var rows = await _db.BulkImportRows.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.BatchId == batchId)
            .OrderBy(x => x.RowNumber)
            .Select(r => new BulkImportRowDto(
                r.RowId,
                r.RowNumber,
                r.Sku,
                r.CellsJson,
                r.FitmentJson,
                r.ValidationErrorsJson,
                r.PushState,
                r.PushError,
                r.PushTimestamp,
                r.CreatedEbayItemId,
                r.IsDeleted))
            .ToListAsync(ct);

        return new BulkImportBatchDetailDto(
            batch.BatchId,
            batch.FileName,
            batch.InfoPreamble,
            batch.ColumnsJson,
            batch.Status,
            batch.TotalRows,
            batch.ValidRows,
            batch.BlockedRows,
            batch.PushedRows,
            batch.FailedRows,
            batch.CreatedAt,
            batch.UpdatedAt,
            rows);
    }

    public async Task<PagedResult<BulkImportRowDto>> GetBulkImportRowsPagedAsync(
        Guid tenantId,
        Guid batchId,
        int page,
        int pageSize,
        string? filter,
        string? search,
        CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 500);

        var query = _db.BulkImportRows.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.BatchId == batchId && !x.IsDeleted);

        query = (filter ?? "all").ToLowerInvariant() switch
        {
            "ready" or "valid" => query.Where(x => x.ValidationErrorsJson == "[]" && x.PushState != "pushed"),
            "blocked" => query.Where(x => x.ValidationErrorsJson != "[]"),
            "pushed" => query.Where(x => x.PushState == "pushed"),
            "failed" or "push_failed" => query.Where(x => x.PushState == "failed"),
            "issues" => query.Where(x => x.ValidationErrorsJson != "[]" || x.PushState == "failed"),
            _ => query
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(x =>
                (x.Sku != null && x.Sku.Contains(term)) ||
                x.CellsJson.Contains(term));
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderBy(x => x.RowNumber)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new BulkImportRowDto(
                r.RowId,
                r.RowNumber,
                r.Sku,
                r.CellsJson,
                r.FitmentJson,
                r.ValidationErrorsJson,
                r.PushState,
                r.PushError,
                r.PushTimestamp,
                r.CreatedEbayItemId,
                r.IsDeleted))
            .ToListAsync(ct);

        return new PagedResult<BulkImportRowDto>(items, page, pageSize, total);
    }

    public async Task<bool> SetBulkImportBatchStatusAsync(Guid tenantId, Guid batchId, string status, DateTimeOffset now, CancellationToken ct, string? pausedReason = null)
    {
        var batch = await _db.BulkImportBatches.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.BatchId == batchId, ct);
        if (batch is null) return false;

        batch.Status = status;
        batch.InfoPreamble = UpsertPausedReason(batch.InfoPreamble, string.Equals(status, "Paused", StringComparison.OrdinalIgnoreCase) ? pausedReason : null);
        batch.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private const string PauseMarker = " | #PAUSE=";

    private static string? ExtractPausedReason(string? preamble)
    {
        if (string.IsNullOrWhiteSpace(preamble)) return null;
        var idx = preamble.IndexOf(PauseMarker, StringComparison.Ordinal);
        if (idx < 0) return null;
        var val = preamble[(idx + PauseMarker.Length)..].Trim();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    private static string? UpsertPausedReason(string? existingPreamble, string? pausedReason)
    {
        var basePart = existingPreamble ?? string.Empty;
        var idx = basePart.IndexOf(PauseMarker, StringComparison.Ordinal);
        if (idx >= 0) basePart = basePart[..idx];
        basePart = basePart.Trim();

        if (string.IsNullOrWhiteSpace(pausedReason))
        {
            return string.IsNullOrWhiteSpace(basePart) ? null : basePart;
        }

        var cleanReason = pausedReason.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var maxReasonLen = Math.Max(40, 480 - basePart.Length - PauseMarker.Length);
        if (cleanReason.Length > maxReasonLen) cleanReason = cleanReason[..maxReasonLen];
        return string.IsNullOrWhiteSpace(basePart)
            ? $"{PauseMarker.TrimStart()}{cleanReason}"
            : $"{basePart}{PauseMarker}{cleanReason}";
    }

    public async Task<(string? InfoPreamble, string ColumnsJson, string FileName, string Status)?> GetBulkImportBatchMetaAsync(
        Guid tenantId,
        Guid batchId,
        CancellationToken ct)
    {
        var b = await _db.BulkImportBatches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.BatchId == batchId)
            .Select(x => new { x.InfoPreamble, x.ColumnsJson, x.FileName, x.Status })
            .FirstOrDefaultAsync(ct);
        return b is null ? null : (b.InfoPreamble, b.ColumnsJson, b.FileName, b.Status);
    }

    public async Task<IReadOnlyList<BulkImportRowDto>> GetPendingBulkImportRowsChunkAsync(
        Guid tenantId,
        Guid batchId,
        int take,
        bool includeFailed,
        CancellationToken ct)
    {
        var q = _db.BulkImportRows.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.TenantId == tenantId
                && r.BatchId == batchId
                && !r.IsDeleted
                && r.ValidationErrorsJson == "[]");

        q = includeFailed
            ? q.Where(r => r.PushState != "pushed")
            : q.Where(r => r.PushState == "pending");

        return await q
            .OrderBy(r => r.RowNumber)
            .Take(Math.Clamp(take, 1, 500))
            .Select(r => new BulkImportRowDto(
                r.RowId,
                r.RowNumber,
                r.Sku,
                r.CellsJson,
                r.FitmentJson,
                r.ValidationErrorsJson,
                r.PushState,
                r.PushError,
                r.PushTimestamp,
                r.CreatedEbayItemId,
                r.IsDeleted))
            .ToListAsync(ct);
    }

    public Task<int> CountPendingBulkImportRowsAsync(Guid tenantId, Guid batchId, bool includeFailed, CancellationToken ct)
    {
        var q = _db.BulkImportRows.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.TenantId == tenantId
                && r.BatchId == batchId
                && !r.IsDeleted
                && r.ValidationErrorsJson == "[]");

        q = includeFailed
            ? q.Where(r => r.PushState != "pushed")
            : q.Where(r => r.PushState == "pending");

        return q.CountAsync(ct);
    }

    public async Task<BulkImportBatchSummaryDto> CreateStreamingBulkBatchHeaderAsync(
        Guid tenantId,
        Guid userId,
        string fileName,
        string? infoPreamble,
        string columnsJson,
        string status,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var batchId = Guid.NewGuid();
        var batch = new BulkImportBatch
        {
            BatchId = batchId,
            TenantId = tenantId,
            FileName = string.IsNullOrWhiteSpace(fileName) ? "upload.csv" : fileName.Trim(),
            InfoPreamble = infoPreamble,
            ColumnsJson = columnsJson,
            Status = status,
            TotalRows = 0,
            ValidRows = 0,
            BlockedRows = 0,
            PushedRows = 0,
            FailedRows = 0,
            CreatedBy = userId,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.BulkImportBatches.Add(batch);
        await _db.SaveChangesAsync(ct);

        return new BulkImportBatchSummaryDto(
            batch.BatchId, batch.FileName, batch.Status,
            0, 0, 0, 0, 0, batch.CreatedAt, batch.UpdatedAt);
    }

    public async Task AppendBulkImportRowsChunkAsync(
        Guid tenantId,
        Guid batchId,
        IReadOnlyList<SaveBulkImportRowInput> rows,
        CancellationToken ct)
    {
        if (rows.Count == 0) return;

        var prevDetect = _db.ChangeTracker.AutoDetectChangesEnabled;
        try
        {
            _db.ChangeTracker.AutoDetectChangesEnabled = false;
            var entities = rows.Select(r => new BulkImportRow
            {
                RowId = r.RowId.HasValue && r.RowId.Value != Guid.Empty ? r.RowId.Value : Guid.NewGuid(),
                TenantId = tenantId,
                BatchId = batchId,
                RowNumber = r.RowNumber,
                Sku = r.Sku,
                CellsJson = r.CellsJson,
                FitmentJson = r.FitmentJson,
                ValidationErrorsJson = r.ValidationErrorsJson,
                PushState = string.IsNullOrWhiteSpace(r.PushState) ? "pending" : r.PushState,
                PushError = r.PushError,
                PushTimestamp = r.PushTimestamp,
                CreatedEbayItemId = r.CreatedEbayItemId,
                IsDeleted = r.IsDeleted
            }).ToList();

            _db.BulkImportRows.AddRange(entities);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
        }
        finally
        {
            _db.ChangeTracker.AutoDetectChangesEnabled = prevDetect;
        }
    }

    public async Task FinalizeStreamingBulkBatchCountsAsync(
        Guid tenantId,
        Guid batchId,
        int totalRows,
        int validRows,
        int blockedRows,
        int pushedRows,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await _db.BulkImportBatches.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.BatchId == batchId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.TotalRows, totalRows)
                .SetProperty(x => x.ValidRows, validRows)
                .SetProperty(x => x.BlockedRows, blockedRows)
                .SetProperty(x => x.PushedRows, pushedRows)
                .SetProperty(x => x.UpdatedAt, now),
                ct);
    }

    public async Task<BulkImportBatchDetailDto> CreateBulkImportBatchAsync(
        Guid tenantId,
        Guid userId,
        SaveBulkImportBatchRequest request,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var batchId = Guid.NewGuid();
        var batch = new BulkImportBatch
        {
            BatchId = batchId,
            TenantId = tenantId,
            FileName = string.IsNullOrWhiteSpace(request.FileName) ? "upload.csv" : request.FileName.Trim(),
            InfoPreamble = request.InfoPreamble,
            ColumnsJson = request.ColumnsJson,
            Status = string.IsNullOrWhiteSpace(request.Status) ? "Draft" : request.Status.Trim(),
            TotalRows = request.TotalRows,
            ValidRows = request.ValidRows,
            BlockedRows = request.BlockedRows,
            PushedRows = request.PushedRows,
            FailedRows = request.FailedRows,
            CreatedBy = userId,
            CreatedAt = now,
            UpdatedAt = now
        };

        var rowEntities = request.Rows.Select(r => new BulkImportRow
        {
            RowId = r.RowId.HasValue && r.RowId.Value != Guid.Empty ? r.RowId.Value : Guid.NewGuid(),
            TenantId = tenantId,
            BatchId = batchId,
            RowNumber = r.RowNumber,
            Sku = r.Sku,
            CellsJson = r.CellsJson,
            FitmentJson = r.FitmentJson,
            ValidationErrorsJson = r.ValidationErrorsJson,
            PushState = string.IsNullOrWhiteSpace(r.PushState) ? "pending" : r.PushState,
            PushError = r.PushError,
            PushTimestamp = r.PushTimestamp,
            CreatedEbayItemId = r.CreatedEbayItemId,
            IsDeleted = r.IsDeleted
        }).ToList();

        _db.BulkImportBatches.Add(batch);
        await _db.SaveChangesAsync(ct);

        _db.BulkImportRows.AddRange(rowEntities);
        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "BulkCsvBatchCreated",
            EntityType = "BulkImportBatch",
            EntityId = batchId.ToString("N"),
            At = now,
            DetailsJson = System.Text.Json.JsonSerializer.Serialize(new { batch.FileName, batch.TotalRows, batch.ValidRows, batch.BlockedRows })
        });

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return (await GetBulkImportBatchDetailAsync(tenantId, batchId, ct))!;
    }

    public async Task<BulkImportBatchDetailDto?> UpdateBulkImportBatchAsync(
        Guid tenantId,
        Guid userId,
        Guid batchId,
        SaveBulkImportBatchRequest request,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var batch = await _db.BulkImportBatches.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.BatchId == batchId, ct);
        if (batch is null) return null;

        batch.FileName = string.IsNullOrWhiteSpace(request.FileName) ? batch.FileName : request.FileName.Trim();
        batch.InfoPreamble = request.InfoPreamble;
        batch.ColumnsJson = request.ColumnsJson;
        batch.Status = string.IsNullOrWhiteSpace(request.Status) ? batch.Status : request.Status.Trim();
        batch.TotalRows = request.TotalRows;
        batch.ValidRows = request.ValidRows;
        batch.BlockedRows = request.BlockedRows;
        batch.PushedRows = request.PushedRows;
        batch.FailedRows = request.FailedRows;
        batch.UpdatedAt = now;

        await _db.BulkImportRows.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.BatchId == batchId)
            .ExecuteDeleteAsync(ct);

        var rowEntities = request.Rows.Select(r => new BulkImportRow
        {
            RowId = r.RowId.HasValue && r.RowId.Value != Guid.Empty ? r.RowId.Value : Guid.NewGuid(),
            TenantId = tenantId,
            BatchId = batchId,
            RowNumber = r.RowNumber,
            Sku = r.Sku,
            CellsJson = r.CellsJson,
            FitmentJson = r.FitmentJson,
            ValidationErrorsJson = r.ValidationErrorsJson,
            PushState = string.IsNullOrWhiteSpace(r.PushState) ? "pending" : r.PushState,
            PushError = r.PushError,
            PushTimestamp = r.PushTimestamp,
            CreatedEbayItemId = r.CreatedEbayItemId,
            IsDeleted = r.IsDeleted
        }).ToList();

        _db.BulkImportRows.AddRange(rowEntities);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return await GetBulkImportBatchDetailAsync(tenantId, batchId, ct);
    }

    public async Task<bool> UpdateBulkImportRowResultAsync(
        Guid tenantId,
        Guid batchId,
        Guid rowId,
        UpdateBulkImportRowResultRequest request,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var row = await _db.BulkImportRows.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.BatchId == batchId && x.RowId == rowId, ct);
        if (row is null) return false;

        var oldState = row.PushState ?? "pending";
        var newState = string.IsNullOrWhiteSpace(request.PushState) ? "pending" : request.PushState;
        var isRowValid = row.ValidationErrorsJson == "[]" && !row.IsDeleted;

        row.PushState = newState;
        row.PushError = request.PushError is { Length: > 990 } ? request.PushError[..990] : request.PushError;
        row.PushTimestamp = request.PushTimestamp ?? now;
        row.CreatedEbayItemId = request.CreatedEbayItemId;

        // O(1) incremental counter update on BulkImportBatch (zero 100k-row scan!)
        if (!row.IsDeleted && !string.Equals(oldState, newState, StringComparison.OrdinalIgnoreCase))
        {
            var batch = await _db.BulkImportBatches.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.BatchId == batchId, ct);
            if (batch is not null)
            {
                if (string.Equals(oldState, "pushed", StringComparison.OrdinalIgnoreCase)) batch.PushedRows = Math.Max(0, batch.PushedRows - 1);
                if (string.Equals(oldState, "failed", StringComparison.OrdinalIgnoreCase)) batch.FailedRows = Math.Max(0, batch.FailedRows - 1);
                if (isRowValid && !string.Equals(oldState, "pushed", StringComparison.OrdinalIgnoreCase)) batch.ValidRows = Math.Max(0, batch.ValidRows - 1);

                if (string.Equals(newState, "pushed", StringComparison.OrdinalIgnoreCase)) batch.PushedRows += 1;
                if (string.Equals(newState, "failed", StringComparison.OrdinalIgnoreCase)) batch.FailedRows += 1;
                if (isRowValid && !string.Equals(newState, "pushed", StringComparison.OrdinalIgnoreCase)) batch.ValidRows += 1;

                if (!string.Equals(batch.Status, "Running", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(batch.Status, "Queued", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(batch.Status, "Paused", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(batch.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    batch.Status = batch.PushedRows == batch.TotalRows && batch.TotalRows > 0
                        ? "Completed"
                        : batch.PushedRows > 0 || batch.FailedRows > 0
                            ? "Partial"
                            : "Draft";
                }
                batch.UpdatedAt = now;
            }
        }

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> DeleteBulkImportBatchAsync(Guid tenantId, Guid userId, Guid batchId, DateTimeOffset now, CancellationToken ct)
    {
        var batch = await _db.BulkImportBatches.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.BatchId == batchId, ct);
        if (batch is null) return false;

        // Fast set-based delete for 100k rows instead of EF change-tracked cascade
        await _db.BulkImportRows.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.BatchId == batchId)
            .ExecuteDeleteAsync(ct);

        _db.BulkImportBatches.Remove(batch);
        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "BulkCsvBatchDeleted",
            EntityType = "BulkImportBatch",
            EntityId = batchId.ToString("N"),
            At = now
        });

        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<BulkImportBatchSummaryDto?> GetBulkImportBatchSummaryAsync(Guid tenantId, Guid batchId, CancellationToken ct)
    {
        var x = await _db.BulkImportBatches.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.TenantId == tenantId && b.BatchId == batchId)
            .Select(b => new
            {
                b.BatchId, b.FileName, b.Status, b.TotalRows, b.ValidRows, b.BlockedRows,
                b.PushedRows, b.FailedRows, b.CreatedAt, b.UpdatedAt, b.InfoPreamble
            })
            .FirstOrDefaultAsync(ct);

        return x is null
            ? null
            : new BulkImportBatchSummaryDto(
                x.BatchId, x.FileName, x.Status, x.TotalRows, x.ValidRows, x.BlockedRows,
                x.PushedRows, x.FailedRows, x.CreatedAt, x.UpdatedAt, ExtractPausedReason(x.InfoPreamble));
    }

    public async Task<(Guid TenantId, Guid UserId, Guid BatchId)?> GetNextQueuedBulkImportBatchAsync(CancellationToken ct)
    {
        var next = await _db.BulkImportBatches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == "Queued" || x.Status == "Running")
            .OrderBy(x => x.UpdatedAt)
            .Select(x => new { x.TenantId, x.CreatedBy, x.BatchId })
            .FirstOrDefaultAsync(ct);
        return next is null ? null : (next.TenantId, next.CreatedBy, next.BatchId);
    }

    public async Task<int> ResetFailedBulkImportRowsToPendingAsync(Guid tenantId, Guid batchId, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        // Set-based SQL update — handles 50k+ failed rows in milliseconds without loading entities into RAM
        var resetCount = await _db.BulkImportRows.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.BatchId == batchId && !x.IsDeleted && x.PushState == "failed")
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.PushState, "pending")
                .SetProperty(x => x.PushError, (string?)null),
                ct);

        await _db.BulkImportBatches.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.BatchId == batchId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.FailedRows, 0)
                .SetProperty(x => x.Status, "Queued")
                .SetProperty(x => x.UpdatedAt, now),
                ct);

        await tx.CommitAsync(ct);
        return resetCount;
    }

    public async Task<HashSet<string>> GetActiveListingSkusAsync(Guid tenantId, CancellationToken ct)
    {
        var query = _db.Listings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status == ListingStatus.Active && x.Sku != null && x.Sku != "");

        var primary = await GetPrimaryEbayAccountAsync(tenantId, ct);
        if (primary is not null)
        {
            query = query.Where(x => x.EbayAccountId == primary.EbayAccountId);
        }

        var skus = await query.Select(x => x.Sku!).ToListAsync(ct);
        return new HashSet<string>(skus, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<FitmentCompatibilityCacheEntry?> GetFitmentCacheAsync(
        string categoryTreeId,
        string categoryId,
        string propertyName,
        string filterHash,
        DateTimeOffset now,
        CancellationToken ct) =>
        await _db.FitmentCompatibilityCacheEntries.AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.CategoryTreeId == categoryTreeId &&
                x.CategoryId == categoryId &&
                x.PropertyName == propertyName &&
                x.FilterHash == filterHash &&
                x.ExpiresAt > now, ct);

    public async Task UpsertFitmentCacheAsync(FitmentCompatibilityCacheEntry entry, CancellationToken ct)
    {
        var existing = await _db.FitmentCompatibilityCacheEntries
            .FirstOrDefaultAsync(x =>
                x.CategoryTreeId == entry.CategoryTreeId &&
                x.CategoryId == entry.CategoryId &&
                x.PropertyName == entry.PropertyName &&
                x.FilterHash == entry.FilterHash, ct);

        if (existing is null)
        {
            _db.FitmentCompatibilityCacheEntries.Add(entry);
        }
        else
        {
            existing.FilterJson = entry.FilterJson;
            existing.ValuesJson = entry.ValuesJson;
            existing.FetchedAt = entry.FetchedAt;
            existing.ExpiresAt = entry.ExpiresAt;
        }

        await _db.SaveChangesAsync(ct);
    }

    public async Task<CategoryConditionPolicyCacheEntry?> GetCategoryConditionPolicyCacheAsync(
        string marketplaceId,
        string categoryId,
        DateTimeOffset now,
        CancellationToken ct) =>
        await _db.CategoryConditionPolicyCacheEntries.AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.MarketplaceId == marketplaceId &&
                x.CategoryId == categoryId &&
                x.ExpiresAt > now, ct);

    public async Task UpsertCategoryConditionPolicyCacheAsync(CategoryConditionPolicyCacheEntry entry, CancellationToken ct)
    {
        var existing = await _db.CategoryConditionPolicyCacheEntries
            .FirstOrDefaultAsync(x =>
                x.MarketplaceId == entry.MarketplaceId &&
                x.CategoryId == entry.CategoryId, ct);

        if (existing is null)
        {
            _db.CategoryConditionPolicyCacheEntries.Add(entry);
        }
        else
        {
            existing.ItemConditionRequired = entry.ItemConditionRequired;
            existing.AllowedConditionsJson = entry.AllowedConditionsJson;
            existing.FetchedAt = entry.FetchedAt;
            existing.ExpiresAt = entry.ExpiresAt;
        }

        await _db.SaveChangesAsync(ct);
    }
}
