using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;
using Relister.Domain.Services;

namespace Relister.Application.Services;

public sealed class RelistWorkflowException : Exception
{
    public string ErrorCode { get; }
    public int HttpStatus { get; }

    public RelistWorkflowException(string errorCode, string message, int httpStatus = 400)
        : base(message)
    {
        ErrorCode = errorCode;
        HttpStatus = httpStatus;
    }
}

/// <summary>
/// Core approval-first relist orchestration implementing v0.4 Section 8.
/// </summary>
public sealed class RelistWorkflowService
{
    private readonly IRelisterRepository _repo;
    private readonly IEbayListingOperations _ebay;
    private readonly ITokenVault _vault;
    private readonly IOperationQueue _queue;
    private readonly IClock _clock;
    private readonly ILogger<RelistWorkflowService> _logger;
    private readonly IListingChangeNotifier? _notifier;

    public RelistWorkflowService(
        IRelisterRepository repo,
        IEbayListingOperations ebay,
        ITokenVault vault,
        IOperationQueue queue,
        IClock clock,
        ILogger<RelistWorkflowService> logger,
        IListingChangeNotifier? notifier = null)
    {
        _repo = repo;
        _ebay = ebay;
        _vault = vault;
        _queue = queue;
        _clock = clock;
        _logger = logger;
        _notifier = notifier;
    }

    public async Task<IReadOnlyList<ListingDto>> GetListingsAsync(
        Guid tenantId,
        ListingStatus? status,
        string? search,
        CancellationToken ct)
    {
        var listings = await _repo.GetListingsAsync(tenantId, status, search, ct);
        if (listings.Count == 0)
        {
            return Array.Empty<ListingDto>();
        }

        var limit = await _repo.GetOrCreateTenantLimitAsync(tenantId, ct);
        var globalPaused = await _repo.IsGlobalPausedAsync(ct);
        var now = _clock.UtcNow;
        var dailyUsed = await _repo.CountDailyOperationsAsync(tenantId, new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero), ct);
        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        var latestCsv = limit.InventoryPolicy == InventoryPolicyMode.FailClosedCsv
            ? await _repo.GetLatestCsvImportAsync(tenantId, ct)
            : null;

        var snapshots = await _repo.GetLatestSnapshotsForListingsAsync(
            tenantId,
            listings.Select(x => x.ListingId).ToList(),
            ct);

        var results = new List<ListingDto>(listings.Count);
        foreach (var listing in listings)
        {
            var eval = await EvaluateListingAsync(
                tenantId, listing, account, limit, latestCsv, globalPaused, dailyUsed >= limit.DailyOperationCap, now, ct);

            var details = snapshots.TryGetValue(listing.ListingId, out var snapJson)
                ? ParseListingDetails(snapJson)
                : null;

            results.Add(new ListingDto(
                listing.ListingId,
                listing.EbayAccountId,
                listing.EbayItemId,
                listing.Sku,
                listing.MarketplaceId,
                listing.CategoryId,
                listing.Title,
                listing.Price,
                listing.Currency,
                listing.Quantity,
                listing.Status,
                listing.Format,
                listing.ManagementSource,
                listing.HasVariations,
                listing.HasFitment,
                listing.EndedAt,
                listing.LastSyncedAt,
                eval.IsEligible,
                eval.Blockers,
                eval.Warnings,
                details?.ImageUrls ?? Array.Empty<string>(),
                details,
                _ebay.BuildListingUrl(listing.EbayItemId)));
        }

        return results;
    }

    /// <summary>
    /// True SQL server-side pagination for Active &amp; Ended Listings (50k-100k+ catalog scale).
    /// Only materializes and hydrates snapshots for the requested page (e.g. 25 rows) instead of loading the entire table.
    /// </summary>
    public async Task<PagedListingsResultDto> GetListingsPagedAsync(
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
        var normalizedTab = (tab ?? "all").Trim().ToLowerInvariant();

        var limit = await _repo.GetOrCreateTenantLimitAsync(tenantId, ct);
        var globalPaused = await _repo.IsGlobalPausedAsync(ct);
        var now = _clock.UtcNow;
        var dailyUsed = await _repo.CountDailyOperationsAsync(tenantId, new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero), ct);
        var dailyCapReached = dailyUsed >= (limit.DailyRelistCap > 0 ? limit.DailyRelistCap : limit.DailyOperationCap);
        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        var latestCsv = limit.InventoryPolicy == InventoryPolicyMode.FailClosedCsv
            ? await _repo.GetLatestCsvImportAsync(tenantId, ct)
            : null;

        // Ended Listings 'eligible' / 'blocked' tabs require eligibility evaluation
        if (status == ListingStatus.Ended && normalizedTab is "eligible" or "blocked")
        {
            var allEnded = await _repo.GetListingsAsync(tenantId, ListingStatus.Ended, search, ct);
            var evaluated = new List<(Listing Listing, EligibilityEvaluationResult Eval)>(allEnded.Count);
            foreach (var l in allEnded)
            {
                var ev = await EvaluateListingAsync(tenantId, l, account, limit, latestCsv, globalPaused, dailyCapReached, now, ct);
                evaluated.Add((l, ev));
            }

            var eligibleAll = evaluated.Count(x => x.Eval.IsEligible);
            var blockedAll = evaluated.Count - eligibleAll;
            var fitmentAll = evaluated.Count(x => x.Listing.HasFitment);
            var lowStockAll = evaluated.Count(x => x.Listing.Quantity <= 5);

            var filtered = (normalizedTab == "eligible"
                ? evaluated.Where(x => x.Eval.IsEligible)
                : evaluated.Where(x => !x.Eval.IsEligible)).ToList();

            var pageSlice = filtered
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            var sliceSnapshots = pageSlice.Count > 0
                ? await _repo.GetLatestSnapshotsForListingsAsync(tenantId, pageSlice.Select(x => x.Listing.ListingId).ToList(), ct)
                : new Dictionary<Guid, string>();

            var mappedSlice = pageSlice.Select(x =>
            {
                var details = sliceSnapshots.TryGetValue(x.Listing.ListingId, out var snapJson)
                    ? ParseListingDetails(snapJson)
                    : null;
                return MapListingDto(x.Listing, x.Eval, details);
            }).ToList();

            return new PagedListingsResultDto(
                mappedSlice,
                page,
                pageSize,
                filtered.Count,
                allEnded.Count,
                fitmentAll,
                lowStockAll,
                0,
                eligibleAll,
                blockedAll);
        }

        // Fast SQL OFFSET/FETCH path (Active all/fitment/lowstock & Ended all/fitment) — constant O(pageSize) memory!
        var paged = await _repo.GetListingsPagedAsync(tenantId, status, page, pageSize, normalizedTab, search, sort, ct);
        var snapshots = paged.Items.Count > 0
            ? await _repo.GetLatestSnapshotsForListingsAsync(tenantId, paged.Items.Select(x => x.ListingId).ToList(), ct)
            : new Dictionary<Guid, string>();

        var items = new List<ListingDto>(paged.Items.Count);
        int pageEligible = 0;
        foreach (var listing in paged.Items)
        {
            var eval = await EvaluateListingAsync(
                tenantId, listing, account, limit, latestCsv, globalPaused, dailyCapReached, now, ct);
            if (eval.IsEligible) pageEligible++;

            var details = snapshots.TryGetValue(listing.ListingId, out var snapJson)
                ? ParseListingDetails(snapJson)
                : null;

            items.Add(MapListingDto(listing, eval, details));
        }

        int eligibleCount = 0;
        int blockedCount = 0;
        if (status == ListingStatus.Ended)
        {
            if (globalPaused || limit.TenantPause || dailyCapReached || account is null || account.Status != EbayAccountStatus.Active)
            {
                eligibleCount = 0;
                blockedCount = paged.AllCount;
            }
            else if (paged.AllCount <= pageSize && normalizedTab == "all")
            {
                eligibleCount = pageEligible;
                blockedCount = paged.AllCount - pageEligible;
            }
            else
            {
                // Estimate cleanly or compute exact count when ended catalog is small (<2000)
                if (paged.AllCount <= 2000)
                {
                    var allEnded = await _repo.GetListingsAsync(tenantId, ListingStatus.Ended, search, ct);
                    foreach (var l in allEnded)
                    {
                        var ev = await EvaluateListingAsync(tenantId, l, account, limit, latestCsv, globalPaused, dailyCapReached, now, ct);
                        if (ev.IsEligible) eligibleCount++;
                        else blockedCount++;
                    }
                }
                else
                {
                    eligibleCount = pageEligible;
                    blockedCount = Math.Max(0, paged.AllCount - pageEligible);
                }
            }
        }

        return new PagedListingsResultDto(
            items,
            paged.Page,
            paged.PageSize,
            paged.FilteredCount,
            paged.AllCount,
            paged.FitmentCount,
            paged.LowStockCount,
            paged.WithPhotosCount,
            eligibleCount,
            blockedCount);
    }

    private ListingDto MapListingDto(Listing listing, EligibilityEvaluationResult eval, ListingDetailsDto? details) =>
        new(
            listing.ListingId,
            listing.EbayAccountId,
            listing.EbayItemId,
            listing.Sku,
            listing.MarketplaceId,
            listing.CategoryId,
            listing.Title,
            listing.Price,
            listing.Currency,
            listing.Quantity,
            listing.Status,
            listing.Format,
            listing.ManagementSource,
            listing.HasVariations,
            listing.HasFitment,
            listing.EndedAt,
            listing.LastSyncedAt,
            eval.IsEligible,
            eval.Blockers,
            eval.Warnings,
            details?.ImageUrls ?? Array.Empty<string>(),
            details,
            _ebay.BuildListingUrl(listing.EbayItemId));

    public async Task<RelistPreviewResponse> BuildPreviewAsync(Guid tenantId, Guid listingId, CancellationToken ct)
    {
        var listing = await _repo.GetListingAsync(tenantId, listingId, ct)
            ?? throw new RelistWorkflowException("LISTING_NOT_FOUND", "Listing was not found.", 404);

        var account = await _repo.GetEbayAccountAsync(tenantId, listing.EbayAccountId, ct)
            ?? throw new RelistWorkflowException("EBAY_ACCOUNT_NOT_FOUND", "Connected eBay account was not found.", 404);

        var limit = await _repo.GetOrCreateTenantLimitAsync(tenantId, ct);
        var globalPaused = await _repo.IsGlobalPausedAsync(ct);
        var now = _clock.UtcNow;
        var dailyUsed = await _repo.CountDailyOperationsAsync(tenantId, new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero), ct);
        var latestCsv = limit.InventoryPolicy == InventoryPolicyMode.FailClosedCsv
            ? await _repo.GetLatestCsvImportAsync(tenantId, ct)
            : null;

        var eval = await EvaluateListingAsync(
            tenantId, listing, account, limit, latestCsv, globalPaused, dailyUsed >= limit.DailyOperationCap, now, ct);

        var previewHash = PreviewHashCalculator.Compute(
            tenantId,
            account.EbayAccountId,
            listing.ListingId,
            listing.EbayItemId,
            OperationAction.Relist,
            listing.Price,
            listing.Currency,
            eval.ProposedQuantity,
            listing.RowVersion,
            eval.PolicyApplied,
            eval.InventoryCsvImportId);

        var summary = eval.IsEligible
            ? $"Relist eBay item {listing.EbayItemId} (SKU {listing.Sku}) at {listing.Price:F2} {listing.Currency} with quantity {eval.ProposedQuantity}."
            : $"Blocked from relisting ({eval.Blockers[0].Code}): {eval.Blockers[0].Message}";

        return new RelistPreviewResponse(
            listing.ListingId,
            listing.EbayItemId,
            listing.Sku,
            listing.Title,
            listing.Price,
            listing.Currency,
            eval.ProposedQuantity,
            eval.PolicyApplied,
            eval.InventoryCsvImportId,
            eval.IsEligible,
            eval.Blockers,
            eval.Warnings,
            summary,
            previewHash,
            now);
    }

    public async Task<OperationDto> ApproveRelistAsync(
        Guid tenantId,
        Guid userId,
        Guid listingId,
        RelistApprovalRequest request,
        string? clientIdempotencyKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PreviewHash))
        {
            throw new RelistWorkflowException("PREVIEW_HASH_REQUIRED", "PreviewHash is required for approval.", 400);
        }

        // Check client request idempotency first if header provided
        var effectiveKey = string.IsNullOrWhiteSpace(clientIdempotencyKey)
            ? $"{tenantId:N}:{listingId:N}:relist:{request.PreviewHash}"
            : $"{tenantId:N}:{clientIdempotencyKey.Trim()}";

        var existing = await _repo.GetOperationByIdempotencyKeyAsync(tenantId, effectiveKey, ct);
        if (existing is not null)
        {
            var listingForExisting = await _repo.GetListingAsync(tenantId, existing.ListingId, ct);
            var existingEvents = await _repo.GetOperationEventsAsync(tenantId, existing.OperationId, ct);
            return MapOperation(existing, listingForExisting?.EbayItemId ?? string.Empty, existingEvents);
        }

        var preview = await BuildPreviewAsync(tenantId, listingId, ct);
        if (!string.Equals(preview.PreviewHash, request.PreviewHash, StringComparison.Ordinal))
        {
            throw new RelistWorkflowException(
                "STALE_PREVIEW",
                "Listing or inventory state changed since preview; please review an updated preview before approving.",
                409);
        }

        if (!preview.IsEligible)
        {
            throw new RelistWorkflowException(
                preview.Blockers[0].Code,
                preview.Blockers[0].Message,
                422);
        }

        var listing = await _repo.GetListingAsync(tenantId, listingId, ct)!;
        var now = _clock.UtcNow;
        var operationId = Guid.NewGuid();
        var requestFingerprint = ComputeRequestFingerprint(tenantId, listing!.EbayAccountId, listingId, preview.ProposedQuantity, listing.Price);

        var operation = new ListingOperation
        {
            OperationId = operationId,
            TenantId = tenantId,
            ListingId = listingId,
            EbayAccountId = listing.EbayAccountId,
            Action = OperationAction.Relist,
            State = OperationState.Approved,
            IdempotencyKey = effectiveKey,
            RequestHash = requestFingerprint,
            PreviewHash = preview.PreviewHash,
            ApprovedBy = userId,
            ApprovedAt = now,
            Attempts = 0,
            CreatedAt = now,
            UpdatedAt = now
        };

        var approvedEvent = new OperationEvent
        {
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            OperationId = operationId,
            FromState = OperationState.PendingApproval,
            ToState = OperationState.Approved,
            At = now,
            DetailJson = JsonSerializer.Serialize(new { preview.ProposedQuantity, preview.PolicyApplied })
        };

        var queuedEvent = OperationStateMachine.Transition(operation, OperationState.Queued, now);

        var outbox = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Type = "ExecuteRelist",
            OperationId = operationId,
            CreatedAt = now
        };

        var audit = new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "RelistApproved",
            EntityType = "ListingOperation",
            EntityId = operationId.ToString("N"),
            At = now,
            DetailsJson = JsonSerializer.Serialize(new { listingId, preview.PreviewHash, preview.ProposedQuantity })
        };

        // Persist Approved -> Queued + Outbox in a single transaction
        await _repo.AddOperationWithOutboxAsync(operation, queuedEvent, outbox, audit, ct);
        var events = await _repo.GetOperationEventsAsync(tenantId, operationId, ct);

        return MapOperation(operation, listing.EbayItemId, events);
    }

    /// <summary>
    /// Worker execution path (v0.4 Section 8.3).
    /// Loads context by opaque OperationId and derives TenantId strictly from persisted SQL state.
    /// </summary>
    public async Task ExecuteOperationAsync(Guid operationId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var claimed = await _repo.TryClaimOperationForExecutionAsync(operationId, now, ct);
        if (!claimed)
        {
            _logger.LogInformation("Operation {OperationId} was not in Queued state or already claimed.", operationId);
            return;
        }

        var ctx = await _repo.GetOperationExecutionContextAsync(operationId, ct);
        if (ctx is null)
        {
            _logger.LogWarning("Operation {OperationId} claimed but execution context missing.", operationId);
            return;
        }

        var op = ctx.Operation;
        var listing = ctx.Listing;
        var account = ctx.Account;

        op.Attempts += 1;

        var runningEvent = new OperationEvent
        {
            EventId = Guid.NewGuid(),
            TenantId = op.TenantId,
            OperationId = op.OperationId,
            FromState = OperationState.Queued,
            ToState = OperationState.Running,
            At = now,
            DetailJson = JsonSerializer.Serialize(new { attempt = op.Attempts })
        };
        await _repo.RecordOperationTransitionAsync(op, runningEvent, ct: ct);

        if (account.Status != EbayAccountStatus.Active)
        {
            await FailOperationAsync(op, "EBAY_ACCOUNT_NOT_ACTIVE", "eBay account is not active.", ct);
            return;
        }

        string accessToken;
        try
        {
            var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
            var refreshed = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
            accessToken = refreshed.AccessToken;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Token refresh failed for OperationId {OperationId}, TenantId {TenantId}", op.OperationId, op.TenantId);
            await FailOperationAsync(op, "TOKEN_REFRESH_FAILED", "Failed to obtain valid eBay access token; reconnect may be required.", ct);
            return;
        }

        // Check eBay current state BEFORE relisting so already-active items are not duplicated.
        // Sell Inventory API looks up offers by SKU, while GraphQL/Trading looks up by numeric ItemID.
        var lookupId = listing.ManagementSource == EbayManagementSource.InventoryApi && !string.IsNullOrWhiteSpace(listing.Sku)
            ? listing.Sku!
            : listing.EbayItemId;
        var preCheck = await _ebay.GetCurrentListingStateAsync(accessToken, lookupId, listing.ManagementSource, ct);
        if (preCheck.Found && preCheck.Status == ListingStatus.Active)
        {
            var verifyEvt = OperationStateMachine.Transition(op, OperationState.Verifying, _clock.UtcNow, "{\"reason\":\"AlreadyActiveOnEbay\"}");
            await _repo.RecordOperationTransitionAsync(op, verifyEvt, ct: ct);

            var activeId = preCheck.ActiveItemId ?? listing.EbayItemId;
            op.ExternalIdsJson = JsonSerializer.Serialize(new
            {
                action = "Relist",
                alreadyActive = true,
                newEbayItemId = activeId,
                summary = $"Verified active on eBay (Item {activeId})"
            });
            var succeedEvt = OperationStateMachine.Transition(op, OperationState.Succeeded, _clock.UtcNow, "{\"alreadyActive\":true}");
            var lineage = preCheck.ActiveItemId is not null && preCheck.ActiveItemId != listing.EbayItemId
                ? new ListingLineage
                {
                    LineageId = Guid.NewGuid(),
                    TenantId = op.TenantId,
                    OriginalItemId = listing.EbayItemId,
                    NewItemId = preCheck.ActiveItemId,
                    OperationId = op.OperationId,
                    CreatedAt = _clock.UtcNow
                }
                : null;
            await _repo.RecordOperationTransitionAsync(op, succeedEvt, lineage: lineage, ct: ct);
            await _repo.MarkListingRelistedAsync(op.TenantId, listing.ListingId, preCheck.ActiveItemId, _clock.UtcNow, ct);
            return;
        }

        var relistResult = await _ebay.RelistListingAsync(
            accessToken,
            new EbayRelistCommand(
                op.OperationId,
                listing.EbayItemId,
                listing.Sku,
                listing.MarketplaceId,
                listing.Price,
                listing.Currency,
                listing.Quantity,
                listing.ManagementSource,
                listing.HasFitment),
            ct);

        op.ExternalIdsJson = JsonSerializer.Serialize(new
        {
            relistResult.ExternalRequestId,
            relistResult.ExternalTaskId,
            relistResult.NewEbayItemId
        });

        // Never blindly retry on ambiguous/timeout outcome (v0.4 Section 8.3 & 8.4).
        if (relistResult.Outcome is EbayRelistOutcomeKind.AmbiguousTimeout)
        {
            op.FailureCode = relistResult.ErrorCode ?? "AMBIGUOUS_TIMEOUT";
            op.FailureReason = relistResult.SanitizedErrorMessage ?? "eBay request timed out; external verification required before retry.";
            var recEvt = OperationStateMachine.Transition(op, OperationState.RequiresReconciliation, _clock.UtcNow);
            await _repo.RecordOperationTransitionAsync(op, recEvt, ct: ct);
            return;
        }

        if (relistResult.Outcome is EbayRelistOutcomeKind.RateLimited && op.Attempts < 3)
        {
            var jitterSeconds = Random.Shared.Next(5, 20);
            var delaySeconds = (int)(Math.Pow(2, op.Attempts) * 30) + jitterSeconds;
            var retryAt = _clock.UtcNow.AddSeconds(delaySeconds);
            op.NextRetryAt = retryAt;
            op.FailureCode = relistResult.ErrorCode ?? "EBAY_429";
            op.FailureReason = $"Rate limited by eBay; retry scheduled for {retryAt:O}.";
            var retryEvt = OperationStateMachine.Transition(
                op,
                OperationState.Queued,
                _clock.UtcNow,
                JsonSerializer.Serialize(new { retryAt, attempt = op.Attempts }));
            await _repo.RecordOperationTransitionAsync(op, retryEvt, ct: ct);
            return;
        }

        if (relistResult.Outcome is not EbayRelistOutcomeKind.Succeeded)
        {
            await FailOperationAsync(
                op,
                relistResult.ErrorCode ?? relistResult.Outcome.ToString().ToUpperInvariant(),
                relistResult.SanitizedErrorMessage ?? "eBay relist rejected.",
                ct);
            return;
        }

        var verifyingEvt = OperationStateMachine.Transition(op, OperationState.Verifying, _clock.UtcNow);
        await _repo.RecordOperationTransitionAsync(op, verifyingEvt, ct: ct);

        var verifyNewId = listing.ManagementSource == EbayManagementSource.InventoryApi && !string.IsNullOrWhiteSpace(listing.Sku)
            ? listing.Sku
            : relistResult.NewEbayItemId;

        var verified = await _ebay.VerifyListingAsync(
            accessToken,
            lookupId,
            verifyNewId,
            relistResult.ExternalTaskId,
            listing.ManagementSource,
            ct);

        if (verified.IsAmbiguous)
        {
            op.FailureCode = "VERIFY_AMBIGUOUS";
            op.FailureReason = "Verification returned an ambiguous result; manual/reconcile check required.";
            var recEvt = OperationStateMachine.Transition(op, OperationState.RequiresReconciliation, _clock.UtcNow);
            await _repo.RecordOperationTransitionAsync(op, recEvt, ct: ct);
            return;
        }

        if (!verified.Found || verified.Status != ListingStatus.Active)
        {
            await FailOperationAsync(op, "VERIFICATION_NOT_ACTIVE", "eBay relist call returned, but resulting listing is not active.", ct);
            return;
        }

        var finalItemId = verified.ActiveItemId ?? relistResult.NewEbayItemId;
        var doneEvt = OperationStateMachine.Transition(op, OperationState.Succeeded, _clock.UtcNow);
        var finalLineage = !string.IsNullOrWhiteSpace(finalItemId) && finalItemId != listing.EbayItemId
            ? new ListingLineage
            {
                LineageId = Guid.NewGuid(),
                TenantId = op.TenantId,
                OriginalItemId = listing.EbayItemId,
                NewItemId = finalItemId!,
                OperationId = op.OperationId,
                CreatedAt = _clock.UtcNow
            }
            : null;

        await _repo.RecordOperationTransitionAsync(op, doneEvt, lineage: finalLineage, ct: ct);
        await _repo.MarkListingRelistedAsync(op.TenantId, listing.ListingId, finalItemId, _clock.UtcNow, ct);

        if (_notifier is not null)
        {
            await _notifier.NotifyListingChangedAsync(new ListingChangeNotification(
                TenantId: op.TenantId,
                ActorUserId: op.ApprovedBy,
                EventType: ListingChangeEventType.Relisted,
                SubjectTag: "Relisted",
                Title: listing.Title,
                EbayItemId: finalItemId ?? listing.EbayItemId,
                Sku: listing.Sku,
                Price: listing.Price,
                Currency: listing.Currency,
                Quantity: listing.Quantity,
                Summary: !string.IsNullOrWhiteSpace(finalItemId) && finalItemId != listing.EbayItemId
                    ? $"Original Item ID {listing.EbayItemId} relisted as new Item ID {finalItemId}."
                    : $"Relisted Item ID {listing.EbayItemId} back to Active on eBay."), ct);
        }
    }

    public async Task<OperationDto> ReconcileOperationAsync(Guid tenantId, Guid userId, Guid operationId, bool approveRetryIfNotExecuted, CancellationToken ct)
    {
        var op = await _repo.GetOperationAsync(tenantId, operationId, ct)
            ?? throw new RelistWorkflowException("OPERATION_NOT_FOUND", "Operation not found.", 404);

        if (op.State != OperationState.RequiresReconciliation)
        {
            throw new RelistWorkflowException("INVALID_OPERATION_STATE", $"Operation is in '{op.State}', not 'RequiresReconciliation'.", 409);
        }

        var listing = await _repo.GetListingAsync(tenantId, op.ListingId, ct)
            ?? throw new RelistWorkflowException("LISTING_NOT_FOUND", "Listing not found.", 404);
        var account = await _repo.GetEbayAccountAsync(tenantId, op.EbayAccountId, ct)
            ?? throw new RelistWorkflowException("EBAY_ACCOUNT_NOT_FOUND", "eBay account not found.", 404);

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var token = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
        var state = await _ebay.GetCurrentListingStateAsync(token.AccessToken, listing.EbayItemId, listing.ManagementSource, ct);

        var now = _clock.UtcNow;
        if (state.IsAmbiguous)
        {
            throw new RelistWorkflowException("RECONCILIATION_STILL_AMBIGUOUS", "eBay state check is still ambiguous; try again shortly.", 503);
        }

        if (state.Found && state.Status == ListingStatus.Active)
        {
            op.FailureCode = null;
            op.FailureReason = null;
            var evt = OperationStateMachine.Transition(op, OperationState.Succeeded, now, "{\"reconciled\":\"ConfirmedActiveOnEbay\"}");
            var audit = new AuditLog
            {
                AuditLogId = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = userId,
                Action = "OperationReconciledSucceeded",
                EntityType = "ListingOperation",
                EntityId = op.OperationId.ToString("N"),
                At = now
            };
            await _repo.RecordOperationTransitionAsync(op, evt, auditLog: audit, ct: ct);
        }
        else if (approveRetryIfNotExecuted)
        {
            op.FailureCode = null;
            op.FailureReason = null;
            var evt = OperationStateMachine.Transition(op, OperationState.Queued, now, "{\"reconciled\":\"ConfirmedNotExecuted_Requeued\"}");
            var newOutbox = new OutboxMessage
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Type = "ExecuteRelist",
                OperationId = op.OperationId,
                CreatedAt = now
            };
            var audit = new AuditLog
            {
                AuditLogId = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = userId,
                Action = "OperationReconciledRequeued",
                EntityType = "ListingOperation",
                EntityId = op.OperationId.ToString("N"),
                At = now
            };
            await _repo.RecordOperationTransitionAsync(op, evt, auditLog: audit, outboxMessage: newOutbox, ct: ct);
        }
        else
        {
            op.FailureCode = "RECONCILED_NOT_EXECUTED";
            op.FailureReason = "Confirmed action did not take effect on eBay.";
            var evt = OperationStateMachine.Transition(op, OperationState.Failed, now);
            await _repo.RecordOperationTransitionAsync(op, evt, ct: ct);
        }

        var events = await _repo.GetOperationEventsAsync(tenantId, op.OperationId, ct);
        return MapOperation(op, listing.EbayItemId, events);
    }

    public async Task<ListingDto> CreateListingFromUiAsync(
        Guid tenantId,
        Guid userId,
        CreateListingRequest request,
        CancellationToken ct)
    {
        var isCsv = string.Equals(request.Source, "BulkCsv", StringComparison.OrdinalIgnoreCase);
        await EnforceActionGuardrailsAsync(tenantId, isCsv ? OperationAction.BulkUpload : OperationAction.Create, 1, ct);

        var now = _clock.UtcNow;
        var cachedConditionPolicy = await _repo.GetCategoryConditionPolicyCacheAsync("EBAY_MOTORS_US", request.CategoryId.Trim(), now, ct);
        if (cachedConditionPolicy is not null)
        {
            var allowed = JsonSerializer.Deserialize<List<EbayConditionOption>>(cachedConditionPolicy.AllowedConditionsJson);
            if (allowed is { Count: > 0 } && !allowed.Any(c => string.Equals(c.ConditionId, request.ConditionId, StringComparison.Ordinal)))
            {
                var allowedList = string.Join(", ", allowed.Select(c => $"{c.ConditionId} ({c.ConditionDescription})"));
                throw new RelistWorkflowException(
                    "INVALID_CATEGORY_CONDITION",
                    $"ConditionId '{request.ConditionId}' is not allowed for eBay category {request.CategoryId} per Metadata API getItemConditionPolicies. Allowed: {allowedList}.",
                    422);
            }
        }

        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct)
            ?? throw new RelistWorkflowException("EBAY_NOT_CONNECTED", "Connect an eBay seller account before creating a listing.", 400);

        if (account.Status != EbayAccountStatus.Active)
        {
            throw new RelistWorkflowException("EBAY_ACCOUNT_NOT_ACTIVE", "Connected eBay account is not active. Please reconnect.", 409);
        }

        // Publish live to eBay (Mock in UseMock=true, real eBay Sandbox/Production Sell Inventory API when UseMock=false)
        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);

        var policies = await _ebay.GetBusinessPoliciesAsync(tokenResult.AccessToken, "EBAY_US", ct);
        string? fulfillmentPolicyId = ResolvePolicyId(policies.FulfillmentPolicies, request.ShippingProfileName);
        string? paymentPolicyId = ResolvePolicyId(policies.PaymentPolicies, request.PaymentProfileName);
        string? returnPolicyId = ResolvePolicyId(policies.ReturnPolicies, request.ReturnProfileName);
        string merchantLocationKey = "benzeen-warehouse";

        if (string.IsNullOrWhiteSpace(fulfillmentPolicyId)
            || string.IsNullOrWhiteSpace(paymentPolicyId)
            || string.IsNullOrWhiteSpace(returnPolicyId))
        {
            var bootstrap = await _ebay.EnsureSellerSetupAsync(tokenResult.AccessToken, ct);
            merchantLocationKey = bootstrap.MerchantLocationKey;
            fulfillmentPolicyId ??= bootstrap.FulfillmentPolicyId;
            paymentPolicyId ??= bootstrap.PaymentPolicyId;
            returnPolicyId ??= bootstrap.ReturnPolicyId;
        }

        var createCmd = BuildCreateListingCommand(request, fulfillmentPolicyId, paymentPolicyId, returnPolicyId, merchantLocationKey);

        var ebayResult = await _ebay.CreateListingOnEbayAsync(tokenResult.AccessToken, createCmd, ct);
        if (ebayResult.Outcome != EbayRelistOutcomeKind.Succeeded)
        {
            var status = ebayResult.Outcome == EbayRelistOutcomeKind.RateLimited ? 429 : 400;
            throw new RelistWorkflowException(
                ebayResult.ErrorCode ?? "EBAY_CREATE_FAILED",
                $"eBay rejected creating listing: {ebayResult.SanitizedErrorMessage ?? "Unknown eBay error."}",
                status);
        }

        var entity = await PersistCreatedListingAsync(tenantId, userId, account.EbayAccountId, request, ebayResult, now, ct);
        return (await GetListingsAsync(tenantId, null, entity.EbayItemId, ct)).First();
    }

    private static EbayCreateListingCommand BuildCreateListingCommand(
        CreateListingRequest request,
        string? fulfillmentPolicyId,
        string? paymentPolicyId,
        string? returnPolicyId,
        string merchantLocationKey)
    {
        var aspects = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (request.ExtraAspects is { Count: > 0 })
        {
            foreach (var kv in request.ExtraAspects)
            {
                var vals = kv.Value?.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (!string.IsNullOrWhiteSpace(kv.Key) && vals is { Length: > 0 })
                {
                    aspects[kv.Key.Trim()] = vals;
                }
            }
        }
        void AddAspect(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) aspects[name] = [value.Trim()];
        }
        AddAspect("Brand", request.Brand);
        AddAspect("Manufacturer Part Number", request.ManufacturerPartNumber);
        AddAspect("OE/OEM Part Number", request.OemPartNumber);
        AddAspect("Interchange Part Number", request.InterchangePartNumber);
        AddAspect("Placement on Vehicle", request.PlacementOnVehicle);
        AddAspect("Manufacturer Warranty", request.Warranty);
        AddAspect("Hollander Interchange", request.HollanderInterchange);
        AddAspect("Donor Vehicle VIN", request.DonorVin);
        AddAspect("Mileage", request.Mileage);
        AddAspect("Part Quality Grade", request.PartGrade);
        AddAspect("Stock Number", request.StockNumber);
        AddAspect("California Prop 65 Warning", request.Prop65Warning);
        if (request.UniversalFitment) AddAspect("Universal Fitment", "Yes");

        return new EbayCreateListingCommand(
            Sku: request.Sku.Trim(),
            Title: request.Title.Trim(),
            Subtitle: string.IsNullOrWhiteSpace(request.Subtitle) ? null : request.Subtitle.Trim(),
            MarketplaceId: "EBAY_MOTORS_US",
            CategoryId: request.CategoryId.Trim(),
            ConditionId: request.ConditionId.Trim(),
            ConditionDescription: string.IsNullOrWhiteSpace(request.ConditionDescription) ? null : request.ConditionDescription.Trim(),
            Price: request.Price,
            Currency: request.Currency.Trim().ToUpperInvariant(),
            Quantity: request.Quantity,
            Description: string.IsNullOrWhiteSpace(request.Description) ? request.Title.Trim() : request.Description.Trim(),
            Brand: request.Brand.Trim(),
            Aspects: aspects,
            ImageUrls: request.ImageUrls,
            WeightLbs: request.WeightLbs,
            PackageLengthIn: request.PackageLengthIn,
            PackageWidthIn: request.PackageWidthIn,
            PackageDepthIn: request.PackageDepthIn,
            FulfillmentPolicyId: fulfillmentPolicyId,
            PaymentPolicyId: paymentPolicyId,
            ReturnPolicyId: returnPolicyId,
            FitmentVehicles: request.FitmentVehicles,
            MerchantLocationKey: merchantLocationKey,
            Upc: request.Upc,
            Ean: request.Ean,
            Epid: request.Epid,
            SecondaryCategoryId: request.SecondaryCategoryId,
            StoreCategoryNames: request.StoreCategoryNames,
            BestOfferEnabled: request.BestOfferEnabled,
            BestOfferAutoAcceptPrice: request.BestOfferAutoAcceptPrice,
            MinimumBestOfferPrice: request.MinimumBestOfferPrice);
    }

    private async Task<Listing> PersistCreatedListingAsync(
        Guid tenantId,
        Guid userId,
        Guid ebayAccountId,
        CreateListingRequest request,
        EbayActionResult ebayResult,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var listingId = Guid.NewGuid();
        var itemId = !string.IsNullOrWhiteSpace(ebayResult.EbayItemId)
            ? ebayResult.EbayItemId
            : $"UI-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var hasFitment = request.FitmentVehicles is { Count: > 0 };

        var entity = new Listing
        {
            ListingId = listingId,
            TenantId = tenantId,
            EbayAccountId = ebayAccountId,
            EbayItemId = itemId,
            Sku = request.Sku.Trim(),
            MarketplaceId = "EBAY_MOTORS_US",
            CategoryId = request.CategoryId.Trim(),
            Title = request.Title.Trim(),
            Price = request.Price,
            Currency = request.Currency.Trim().ToUpperInvariant(),
            Quantity = request.Quantity,
            Status = ListingStatus.Active,
            Format = ListingFormat.FixedPrice,
            ManagementSource = EbayManagementSource.InventoryApi,
            HasVariations = false,
            HasFitment = hasFitment,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            RowVersion = 1
        };

        var snapshot = new ListingSnapshot
        {
            SnapshotId = Guid.NewGuid(),
            TenantId = tenantId,
            ListingId = listingId,
            SnapshotJson = JsonSerializer.Serialize(request),
            CapturedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };

        var isCsvSource = string.Equals(request.Source, "BulkCsv", StringComparison.OrdinalIgnoreCase);
        var opId = Guid.NewGuid();
        var opDetailJson = JsonSerializer.Serialize(new
        {
            source = isCsvSource ? "BulkCsv" : "UiForm",
            entity.Sku,
            entity.CategoryId,
            entity.Price,
            entity.Quantity,
            ebayItemId = itemId,
            offerId = ebayResult.OfferId,
            externalRequestId = ebayResult.ExternalRequestId,
            imageCount = request.ImageUrls.Count,
            hasFitment
        });

        var operation = new ListingOperation
        {
            OperationId = opId,
            TenantId = tenantId,
            ListingId = listingId,
            EbayAccountId = ebayAccountId,
            Action = isCsvSource ? OperationAction.BulkUpload : OperationAction.Create,
            State = OperationState.Succeeded,
            IdempotencyKey = $"create:{listingId:N}",
            RequestHash = opId.ToString("N"),
            PreviewHash = opId.ToString("N"),
            ApprovedBy = userId,
            ApprovedAt = now,
            Attempts = 1,
            ExternalIdsJson = opDetailJson,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };

        var opEvent = new OperationEvent
        {
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            OperationId = opId,
            FromState = OperationState.Approved,
            ToState = OperationState.Succeeded,
            At = now,
            DetailJson = opDetailJson
        };

        var audit = new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = isCsvSource ? "ListingCreatedFromCsv" : "ListingCreatedFromUi",
            EntityType = "Listing",
            EntityId = listingId.ToString("N"),
            At = now,
            DetailsJson = opDetailJson
        };

        await _repo.CreateListingAsync(entity, snapshot, operation, opEvent, audit, ct);

        if (!isCsvSource && _notifier is not null)
        {
            await _notifier.NotifyListingChangedAsync(new ListingChangeNotification(
                TenantId: tenantId,
                ActorUserId: userId,
                EventType: ListingChangeEventType.Created,
                SubjectTag: "Created",
                Title: entity.Title,
                EbayItemId: entity.EbayItemId,
                Sku: entity.Sku,
                Price: entity.Price,
                Currency: entity.Currency,
                Quantity: entity.Quantity,
                Summary: $"New product listed in category {entity.CategoryId} via {entity.ManagementSource}."), ct);
        }

        return entity;
    }

    public async Task<ListingDto> UpdateListingFromUiAsync(
        Guid tenantId,
        Guid userId,
        Guid listingId,
        UpdateListingRequest request,
        CancellationToken ct)
    {
        await EnforceActionGuardrailsAsync(tenantId, OperationAction.Revise, 1, ct);
        return await UpdateListingInternalAsync(tenantId, userId, listingId, request, ct);
    }

    private async Task<ListingDto> UpdateListingInternalAsync(
        Guid tenantId,
        Guid userId,
        Guid listingId,
        UpdateListingRequest request,
        CancellationToken ct,
        string? note = null)
    {
        var current = await _repo.GetListingAsync(tenantId, listingId, ct)
            ?? throw new RelistWorkflowException("LISTING_NOT_FOUND", "Listing was not found.", 404);

        var snapshots = await _repo.GetLatestSnapshotsForListingsAsync(tenantId, new[] { listingId }, ct);
        var existing = snapshots.TryGetValue(listingId, out var rawJson) ? ParseListingDetails(rawJson) : null;

        var merged = new ListingDetailsDto(
            Subtitle: request.Subtitle ?? existing?.Subtitle,
            ConditionId: request.ConditionId ?? existing?.ConditionId ?? "3000",
            ConditionDescription: request.ConditionDescription ?? existing?.ConditionDescription,
            Description: request.Description ?? existing?.Description,
            Brand: request.Brand ?? existing?.Brand,
            ManufacturerPartNumber: request.ManufacturerPartNumber ?? existing?.ManufacturerPartNumber,
            OemPartNumber: request.OemPartNumber ?? existing?.OemPartNumber,
            InterchangePartNumber: request.InterchangePartNumber ?? existing?.InterchangePartNumber,
            PlacementOnVehicle: request.PlacementOnVehicle ?? existing?.PlacementOnVehicle,
            UniversalFitment: request.UniversalFitment ?? existing?.UniversalFitment ?? false,
            Warranty: request.Warranty ?? existing?.Warranty,
            Prop65Warning: request.Prop65Warning ?? existing?.Prop65Warning,
            ImageUrls: request.ImageUrls ?? existing?.ImageUrls ?? Array.Empty<string>(),
            WeightLbs: request.WeightLbs ?? existing?.WeightLbs,
            PackageLengthIn: request.PackageLengthIn ?? existing?.PackageLengthIn,
            PackageWidthIn: request.PackageWidthIn ?? existing?.PackageWidthIn,
            PackageDepthIn: request.PackageDepthIn ?? existing?.PackageDepthIn,
            DispatchTimeMax: request.DispatchTimeMax ?? existing?.DispatchTimeMax ?? 1,
            ShippingProfileName: request.ShippingProfileName ?? existing?.ShippingProfileName,
            ReturnProfileName: request.ReturnProfileName ?? existing?.ReturnProfileName,
            PaymentProfileName: request.PaymentProfileName ?? existing?.PaymentProfileName,
            FitmentVehicles: request.FitmentVehicles ?? existing?.FitmentVehicles,
            DonorVin: request.DonorVin ?? existing?.DonorVin,
            Mileage: request.Mileage ?? existing?.Mileage,
            PartGrade: request.PartGrade ?? existing?.PartGrade,
            HollanderInterchange: request.HollanderInterchange ?? existing?.HollanderInterchange,
            StockNumber: request.StockNumber ?? existing?.StockNumber);

        var newTitle = request.Title.Trim();
        var newSku = !string.IsNullOrWhiteSpace(request.Sku) ? request.Sku.Trim() : current.Sku;
        var newCategory = !string.IsNullOrWhiteSpace(request.CategoryId) ? request.CategoryId.Trim() : current.CategoryId;

        if (current.Status == ListingStatus.Active)
        {
            var account = await _repo.GetEbayAccountAsync(tenantId, current.EbayAccountId, ct)
                ?? await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
            if (account is null || account.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
            {
                throw new RelistWorkflowException(
                    "EBAY_NOT_CONNECTED",
                    "Your eBay account is disconnected. Reconnect your eBay seller account before modifying active listings.",
                    400);
            }

            {
                var reviseAspects = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                void AddReviseAspect(string name, string? val)
                {
                    if (!string.IsNullOrWhiteSpace(val)) reviseAspects[name] = [val.Trim()];
                }
                AddReviseAspect("Brand", merged.Brand);
                AddReviseAspect("Manufacturer Part Number", merged.ManufacturerPartNumber);
                AddReviseAspect("OE/OEM Part Number", merged.OemPartNumber);
                AddReviseAspect("Interchange Part Number", merged.InterchangePartNumber);
                AddReviseAspect("Placement on Vehicle", merged.PlacementOnVehicle);
                AddReviseAspect("Universal Fitment", merged.UniversalFitment ? "Yes" : "No");
                AddReviseAspect("Manufacturer Warranty", merged.Warranty);
                AddReviseAspect("California Prop 65 Warning", merged.Prop65Warning);
                AddReviseAspect("Donor Vehicle VIN", merged.DonorVin);
                AddReviseAspect("Mileage", merged.Mileage);
                AddReviseAspect("Grade", merged.PartGrade);
                AddReviseAspect("Hollander Interchange", merged.HollanderInterchange);
                AddReviseAspect("Stock Number", merged.StockNumber);

                var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
                var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
                var revRes = await _ebay.ReviseListingOnEbayAsync(
                    tokenResult.AccessToken,
                    new EbayReviseListingCommand(
                        current.EbayItemId,
                        newSku,
                        current.MarketplaceId,
                        newTitle,
                        request.Price,
                        current.Currency,
                        request.Quantity,
                        current.ManagementSource,
                        OfferId: null,
                        ImageUrls: merged.ImageUrls,
                        Description: merged.Description,
                        Subtitle: merged.Subtitle,
                        ConditionId: merged.ConditionId,
                        ConditionDescription: merged.ConditionDescription,
                        Aspects: reviseAspects,
                        WeightLbs: merged.WeightLbs,
                        PackageLengthIn: merged.PackageLengthIn,
                        PackageWidthIn: merged.PackageWidthIn,
                        PackageDepthIn: merged.PackageDepthIn),
                    ct);
                if (revRes.Outcome != EbayRelistOutcomeKind.Succeeded)
                {
                    var status = revRes.Outcome == EbayRelistOutcomeKind.RateLimited ? 429 : 400;
                    throw new RelistWorkflowException(
                        revRes.ErrorCode ?? "EBAY_REVISE_FAILED",
                        $"eBay rejected updating listing: {revRes.SanitizedErrorMessage ?? "Unknown eBay error."}",
                        status);
                }
            }
        }

        var changes = ComputeFieldDiffs(current, existing, newTitle, request.Price, request.Quantity, newSku, newCategory, merged);

        var beforeSnapshot = new ListingRevertSnapshot(
            current.Title,
            current.Price,
            current.Quantity,
            current.Sku,
            current.CategoryId,
            existing);

        var summaryText = !string.IsNullOrWhiteSpace(note)
            ? note
            : changes.Count > 0
                ? string.Join(" · ", changes.Take(3).Select(c => $"{c.Field}: {c.OldValue ?? "—"} → {c.NewValue ?? "—"}"))
                : "Updated listing metadata";

        bool? hasFitment = request.FitmentVehicles is not null
            ? request.FitmentVehicles.Count > 0
            : null;

        var changeDetailJson = JsonSerializer.Serialize(new
        {
            action = "Revise",
            summary = summaryText,
            changes,
            before = beforeSnapshot
        });

        var updated = await _repo.UpdateListingAsync(
            tenantId,
            listingId,
            userId,
            request.Title,
            request.Price,
            request.Quantity,
            request.Sku,
            request.CategoryId,
            hasFitment,
            JsonSerializer.Serialize(merged),
            changeDetailJson,
            _clock.UtcNow,
            ct)
            ?? throw new RelistWorkflowException("LISTING_NOT_FOUND", "Listing was not found.", 404);

        if (_notifier is not null)
        {
            await _notifier.NotifyListingChangedAsync(new ListingChangeNotification(
                TenantId: tenantId,
                ActorUserId: userId,
                EventType: ListingChangeEventType.Edited,
                SubjectTag: !string.IsNullOrWhiteSpace(note) && note.Contains("Revert", StringComparison.OrdinalIgnoreCase) ? "Reverted" : "Updated",
                Title: updated.Title,
                EbayItemId: updated.EbayItemId,
                Sku: updated.Sku,
                Price: updated.Price,
                Currency: updated.Currency,
                Quantity: updated.Quantity,
                Summary: summaryText,
                Changes: changes), ct);
        }

        return (await GetListingsAsync(tenantId, null, updated.EbayItemId, ct)).First();
    }

    public async Task<IReadOnlyList<ListingHistoryEntryDto>> GetListingHistoryAsync(
        Guid tenantId,
        Guid listingId,
        CancellationToken ct)
    {
        var ops = await _repo.GetOperationsForListingAsync(tenantId, listingId, 50, ct);
        if (ops.Count == 0) return Array.Empty<ListingHistoryEntryDto>();

        var eventsByOp = await _repo.GetOperationEventsByOperationIdsAsync(
            tenantId,
            ops.Select(o => o.OperationId).ToList(),
            ct);

        var history = new List<ListingHistoryEntryDto>(ops.Count);
        foreach (var op in ops)
        {
            eventsByOp.TryGetValue(op.OperationId, out var evts);
            var latestDetail = evts?.LastOrDefault(e => !string.IsNullOrWhiteSpace(e.DetailJson))?.DetailJson
                ?? op.ExternalIdsJson;

            var (changes, hasBefore, summary) = ParseHistoryDetail(op.Action, latestDetail);
            history.Add(new ListingHistoryEntryDto(
                op.OperationId,
                op.Action.ToString(),
                op.State.ToString(),
                op.CreatedAt,
                changes,
                CanRevert: hasBefore && op.Action == OperationAction.Revise,
                Summary: summary));
        }

        return history;
    }

    public async Task<ListingDto> RevertListingOperationAsync(
        Guid tenantId,
        Guid userId,
        Guid listingId,
        Guid operationId,
        CancellationToken ct)
    {
        await EnforceActionGuardrailsAsync(tenantId, OperationAction.Revise, 1, ct);

        var op = await _repo.GetOperationAsync(tenantId, operationId, ct);
        if (op is null || op.ListingId != listingId)
        {
            throw new RelistWorkflowException("OPERATION_NOT_FOUND", "Target operation was not found for this listing.", 404);
        }

        var evts = await _repo.GetOperationEventsAsync(tenantId, operationId, ct);
        var detailJson = evts.LastOrDefault(e => !string.IsNullOrWhiteSpace(e.DetailJson))?.DetailJson
            ?? op.ExternalIdsJson;

        var before = TryExtractBeforeSnapshot(detailJson)
            ?? throw new RelistWorkflowException("REVERT_SNAPSHOT_UNAVAILABLE", "No prior snapshot was saved for this operation.", 400);

        var d = before.Details;
        var revertRequest = new UpdateListingRequest(
            Title: before.Title,
            Price: before.Price,
            Quantity: before.Quantity,
            Sku: before.Sku,
            Subtitle: d?.Subtitle,
            CategoryId: before.CategoryId,
            ConditionId: d?.ConditionId,
            ConditionDescription: d?.ConditionDescription,
            Description: d?.Description,
            Brand: d?.Brand,
            ManufacturerPartNumber: d?.ManufacturerPartNumber,
            OemPartNumber: d?.OemPartNumber,
            InterchangePartNumber: d?.InterchangePartNumber,
            PlacementOnVehicle: d?.PlacementOnVehicle,
            UniversalFitment: d?.UniversalFitment,
            Warranty: d?.Warranty,
            Prop65Warning: d?.Prop65Warning,
            ImageUrls: d?.ImageUrls,
            WeightLbs: d?.WeightLbs,
            PackageLengthIn: d?.PackageLengthIn,
            PackageWidthIn: d?.PackageWidthIn,
            PackageDepthIn: d?.PackageDepthIn,
            DispatchTimeMax: d?.DispatchTimeMax,
            ShippingProfileName: d?.ShippingProfileName,
            ReturnProfileName: d?.ReturnProfileName,
            PaymentProfileName: d?.PaymentProfileName,
            FitmentVehicles: d?.FitmentVehicles,
            DonorVin: d?.DonorVin,
            Mileage: d?.Mileage,
            PartGrade: d?.PartGrade,
            HollanderInterchange: d?.HollanderInterchange,
            StockNumber: d?.StockNumber);

        return await UpdateListingInternalAsync(
            tenantId,
            userId,
            listingId,
            revertRequest,
            ct,
            note: $"Reverted edit from {op.CreatedAt:yyyy-MM-dd HH:mm} UTC");
    }

    public async Task<BulkImportBatchSummaryDto> QueueBulkImportBatchPushAsync(
        Guid tenantId,
        Guid userId,
        Guid batchId,
        bool retryFailedOnly,
        CancellationToken ct)
    {
        var summary = await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct)
            ?? throw new RelistWorkflowException("BATCH_NOT_FOUND", "Bulk CSV batch was not found.", 404);

        var activeAccount = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        if (activeAccount is null || activeAccount.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(activeAccount.EncryptedRefreshToken))
        {
            throw new RelistWorkflowException(
                "EBAY_NOT_CONNECTED",
                "Your eBay account is disconnected. Reconnect your eBay seller account before pushing a batch to eBay.",
                400);
        }

        var now = _clock.UtcNow;
        if (retryFailedOnly)
        {
            await _repo.ResetFailedBulkImportRowsToPendingAsync(tenantId, batchId, now, ct);
        }
        else
        {
            await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Queued", now, ct);
        }

        return await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct) ?? summary;
    }

    public async Task<BulkImportBatchSummaryDto> PauseBulkImportBatchAsync(
        Guid tenantId,
        Guid batchId,
        CancellationToken ct)
    {
        var existing = await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct)
            ?? throw new RelistWorkflowException("BATCH_NOT_FOUND", "Bulk CSV batch was not found.", 404);

        await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", _clock.UtcNow, ct, "Paused manually by user.");
        return await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct) ?? existing;
    }

    public async Task<BulkImportBatchSummaryDto> CancelBulkImportBatchAsync(
        Guid tenantId,
        Guid batchId,
        CancellationToken ct)
    {
        var existing = await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct)
            ?? throw new RelistWorkflowException("BATCH_NOT_FOUND", "Bulk CSV batch was not found.", 404);

        await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Cancelled", _clock.UtcNow, ct);
        return await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct) ?? existing;
    }

    public async Task<BulkBatchPreFlightDto> GetBulkBatchPreFlightAsync(
        Guid tenantId,
        Guid batchId,
        CancellationToken ct)
    {
        var summary = await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct)
            ?? throw new RelistWorkflowException("BATCH_NOT_FOUND", "Bulk CSV batch was not found.", 404);
        var meta = await _repo.GetBulkImportBatchMetaAsync(tenantId, batchId, ct);

        // O(1) pending count from the batch header — avoids scanning 100,000 rows in BulkImportRows
        var readyPending = Math.Max(0, summary.TotalRows - summary.BlockedRows - summary.PushedRows - summary.FailedRows);

        var mode = DetectModeFromPreamble(meta?.InfoPreamble);
        var estSec = mode switch
        {
            "Delist" or "Relist" => Math.Max(1, (int)Math.Ceiling(readyPending / 4.5)),
            _ => Math.Max(1, (int)Math.Ceiling(readyPending / 1.6))
        };

        var strategy = readyPending > 500
            ? $"Chunked Background Worker (25 rows/chunk · 10-way concurrent; Production Sell Feed FX_LISTING ready for >500 rows)"
            : mode == "Add"
                ? "25-Item Bulk Sell Inventory API + 5-Way Parallel Publish"
                : "10-Way Concurrent eBay Inventory/Trading API Worker";

        return new BulkBatchPreFlightDto(
            summary.BatchId,
            summary.FileName,
            mode,
            summary.TotalRows,
            readyPending,
            summary.BlockedRows,
            summary.PushedRows,
            summary.FailedRows,
            estSec,
            strategy);
    }

    /// <summary>
    /// Auto-splits staged Bulk CSV rows into official eBay Seller Hub FX_LISTING CSV chunks,
    /// enforcing safe ceilings (14.5 MB / 140,000 lines per file under eBay's verified 14.9 MB / 150,000-line limit).
    /// </summary>
    public static IReadOnlyList<string> BuildEbayFxListingFeedChunks(
        IReadOnlyList<(string Id, string Header, string Normalized)> cols,
        IReadOnlyList<BulkImportRowDto> rows,
        int maxBytesPerChunk = 14_500_000,
        int maxLinesPerChunk = 140_000)
    {
        if (cols.Count == 0 || rows.Count == 0) return Array.Empty<string>();

        const string infoLine = "#INFO,Version=0.0.2,Template=fx_category_template_EBAY_US";
        var headerLine = string.Join(",", cols.Select(c => EscapeCsv(c.Header)));
        var prefix = infoLine + "\n" + headerLine + "\n";
        var prefixBytes = Encoding.UTF8.GetByteCount(prefix);

        int relIdx = -1;
        int relDetIdx = -1;
        for (int i = 0; i < cols.Count; i++)
        {
            if (cols[i].Normalized == "relationship") relIdx = i;
            else if (cols[i].Normalized == "relationshipdetails") relDetIdx = i;
        }

        var chunks = new List<string>();
        var current = new StringBuilder(prefix);
        int currentBytes = prefixBytes;
        int currentLines = 2;

        foreach (var r in rows)
        {
            var cells = ParseRowCells(r.CellsJson);
            var fitments = ParseStringArray(r.FitmentJson);

            var block = new StringBuilder();
            block.Append(string.Join(",", cols.Select(c => EscapeCsv(cells.TryGetValue(c.Id, out var v) ? v : string.Empty)))).Append('\n');
            int blockLines = 1;

            if (relIdx >= 0 && relDetIdx >= 0 && fitments.Count > 0)
            {
                foreach (var fit in fitments)
                {
                    block.Append(string.Join(",", cols.Select((_, idx) =>
                        idx == relIdx ? "Compatibility"
                        : idx == relDetIdx ? EscapeCsv(fit)
                        : string.Empty))).Append('\n');
                    blockLines++;
                }
            }

            var blockStr = block.ToString();
            var blockBytes = Encoding.UTF8.GetByteCount(blockStr);

            if (currentLines > 2 && (currentBytes + blockBytes > maxBytesPerChunk || currentLines + blockLines > maxLinesPerChunk))
            {
                chunks.Add(current.ToString());
                current = new StringBuilder(prefix);
                currentBytes = prefixBytes;
                currentLines = 2;
            }

            current.Append(blockStr);
            currentBytes += blockBytes;
            currentLines += blockLines;
        }

        if (currentLines > 2)
        {
            chunks.Add(current.ToString());
        }

        return chunks;
    }

    /// <summary>
    /// Submits a large staged bulk batch (up to 100k+ rows) directly to eBay's Production Sell Feed API (FX_LISTING),
    /// auto-chunked under eBay's 14.9 MB / 150,000-line ceiling. Fails closed cleanly in Sandbox because eBay Sandbox
    /// does not support FX_LISTING feeds.
    /// </summary>
    public async Task<ProductionFeedSubmitResultDto> SubmitBulkImportViaProductionFeedAsync(
        Guid tenantId,
        Guid userId,
        Guid batchId,
        CancellationToken ct)
    {
        var meta = await _repo.GetBulkImportBatchMetaAsync(tenantId, batchId, ct)
            ?? throw new RelistWorkflowException("BATCH_NOT_FOUND", "Bulk CSV batch was not found.", 404);

        var activeAccount = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        if (activeAccount is null || activeAccount.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(activeAccount.EncryptedRefreshToken))
        {
            throw new RelistWorkflowException("EBAY_NOT_CONNECTED", "Connect an active eBay seller account before submitting a Production Feed.", 400);
        }

        var mode = DetectModeFromPreamble(meta.InfoPreamble);
        var safetyAction = mode switch
        {
            "Delist" => OperationAction.Delist,
            "Relist" => OperationAction.Relist,
            _ => OperationAction.BulkUpload
        };
        await EnforceActionGuardrailsAsync(tenantId, safetyAction, 1, ct);

        var cols = ParseBatchColumns(meta.ColumnsJson)
            .Where(c => c.Included)
            .Select(c => (c.Id, c.Header, c.Normalized))
            .ToList();

        // Collect all pending valid rows via paged SQL reads
        var allPending = new List<BulkImportRowDto>();
        int page = 1;
        while (true)
        {
            var slice = await _repo.GetBulkImportRowsPagedAsync(tenantId, batchId, page, 500, "ready", null, ct);
            var onlyPending = slice.Items.Where(r => string.Equals(r.PushState, "pending", StringComparison.OrdinalIgnoreCase)).ToList();
            allPending.AddRange(onlyPending);
            if (slice.Items.Count < 500 || page * 500 >= slice.Total) break;
            page++;
        }

        if (allPending.Count == 0)
        {
            throw new RelistWorkflowException("NO_PENDING_ROWS", "No pending valid rows left to submit via FX_LISTING Feed.", 400);
        }

        var chunks = BuildEbayFxListingFeedChunks(cols, allPending);
        var refreshToken = _vault.Unprotect(activeAccount.EncryptedRefreshToken, activeAccount.KeyVersion);
        var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);

        var taskIds = new List<string>(chunks.Count);
        foreach (var chunkCsv in chunks)
        {
            try
            {
                var status = await _ebay.SubmitCsvFeedTaskAsync(tokenResult.AccessToken, chunkCsv, ct);
                taskIds.Add(status.TaskId);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Sandbox", StringComparison.OrdinalIgnoreCase))
            {
                throw new RelistWorkflowException(
                    "FX_LISTING_SANDBOX_UNSUPPORTED",
                    "eBay Seller Hub FX_LISTING Feed API is Production-only (blocked by eBay in Sandbox). Use 'Start Job' to run via the 25-item Bulk Sell Inventory API in Sandbox.",
                    400);
            }
        }

        var taskTag = $"FX_TASKS:{string.Join(",", taskIds)}";
        await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "FeedSubmitted", _clock.UtcNow, ct, taskTag);

        return new ProductionFeedSubmitResultDto(
            batchId,
            mode,
            allPending.Count,
            chunks.Count,
            taskIds,
            "FeedSubmitted",
            $"Submitted {allPending.Count:N0} rows across {chunks.Count} FX_LISTING feed file(s) to eBay Production Sell Feed API.");
    }

    public async Task<ProductionFeedStatusResultDto> PollProductionFeedTasksAsync(
        Guid tenantId,
        Guid batchId,
        IReadOnlyList<string> taskIds,
        CancellationToken ct)
    {
        var activeAccount = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        if (activeAccount is null || activeAccount.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(activeAccount.EncryptedRefreshToken))
        {
            throw new RelistWorkflowException("EBAY_NOT_CONNECTED", "Connect an active eBay seller account first.", 400);
        }

        var refreshToken = _vault.Unprotect(activeAccount.EncryptedRefreshToken, activeAccount.KeyVersion);
        var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);

        var items = new List<ProductionFeedTaskItemDto>(taskIds.Count);
        int updatedFromReport = 0;

        foreach (var tid in taskIds.Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            try
            {
                var st = await _ebay.GetCsvFeedTaskStatusAsync(tokenResult.AccessToken, tid.Trim(), ct);
                var hasReport = !string.IsNullOrWhiteSpace(st.ResultCsvContent);
                if (hasReport)
                {
                    updatedFromReport += CountFeedResultDataRows(st.ResultCsvContent!);
                }
                items.Add(new ProductionFeedTaskItemDto(st.TaskId, st.FeedType, st.Status, st.ResultSummary, hasReport));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Sandbox", StringComparison.OrdinalIgnoreCase))
            {
                throw new RelistWorkflowException("FX_LISTING_SANDBOX_UNSUPPORTED", ex.Message, 400);
            }
        }

        if (items.Count > 0 && items.All(i => i.Status.StartsWith("COMPLETED", StringComparison.OrdinalIgnoreCase)))
        {
            var finalStatus = items.Any(i => i.Status.Contains("ERROR", StringComparison.OrdinalIgnoreCase)) ? "Partial" : "Completed";
            await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, finalStatus, _clock.UtcNow, ct);
        }

        return new ProductionFeedStatusResultDto(batchId, items, updatedFromReport);
    }

    private static int CountFeedResultDataRows(string csv) =>
        Math.Max(0, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length - 1);

    /// <summary>
    /// Streaming 100k-row CSV uploader for Bulk Add, Bulk Delist (End), and Bulk Relist jobs.
    /// Reads line-by-line from the HTTP multipart stream and inserts into SQL in 1,000-row batches
    /// (constant low RAM, never buffers 100k rows in memory) with instant Pre-Flight matching against SQL listings.
    /// </summary>
    public async Task<StreamingBulkUploadResultDto> IngestStreamingBulkCsvAsync(
        Guid tenantId,
        Guid userId,
        string fileName,
        Stream csvStream,
        string mode,
        CancellationToken ct)
    {
        var normalizedMode = mode?.Trim().ToLowerInvariant() switch
        {
            "delist" or "end" => "Delist",
            "relist" => "Relist",
            _ => "Add"
        };

        using var reader = new StreamReader(csvStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);

        string? infoPreamble = null;
        string? headerLine = null;
        int rawLineNo = 0;

        while (true)
        {
            var line = await ReadCsvRecordAsync(reader, ct);
            if (line is null) break;
            rawLineNo++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.TrimStart().StartsWith("#INFO", StringComparison.OrdinalIgnoreCase))
            {
                infoPreamble = line.Trim();
                continue;
            }
            headerLine = line;
            break;
        }

        if (string.IsNullOrWhiteSpace(headerLine))
        {
            throw new RelistWorkflowException("EMPTY_CSV", "The uploaded CSV file does not contain a header row.", 400);
        }

        var rawHeaders = ParseCsvLineFields(headerLine);
        if (rawHeaders.Count == 0)
        {
            throw new RelistWorkflowException("INVALID_CSV_HEADER", "Could not parse CSV header columns.", 400);
        }

        // Ensure an Action column exists for Delist/Relist CSVs that only supply ItemID / SKU
        var cols = new List<BatchColumnModel>(rawHeaders.Count + 1);
        bool hasActionCol = false;
        for (int i = 0; i < rawHeaders.Count; i++)
        {
            var h = rawHeaders[i].Trim();
            var norm = NormalizeHeaderKey(h);
            if (norm == "action" || norm.StartsWith("action(")) hasActionCol = true;
            cols.Add(new BatchColumnModel($"col_{i}", h, norm, true));
        }

        string? syntheticActionColId = null;
        if (!hasActionCol)
        {
            syntheticActionColId = $"col_{cols.Count}";
            cols.Add(new BatchColumnModel(syntheticActionColId, "*Action", "action", true));
        }

        var columnsJson = JsonSerializer.Serialize(cols.Select(c => new
        {
            id = c.Id,
            header = c.Header,
            normalized = c.Normalized,
            included = c.Included,
            isCore = c.Normalized is "action" or "customlabel" or "sku" or "itemid" or "title" or "startprice" or "quantity" or "category"
        }));

        var modeTag = $"#MODE={normalizedMode}";
        var storedPreamble = string.IsNullOrWhiteSpace(infoPreamble) ? modeTag : $"{infoPreamble} | {modeTag}";
        var now = _clock.UtcNow;

        var headerSummary = await _repo.CreateStreamingBulkBatchHeaderAsync(
            tenantId,
            userId,
            fileName,
            storedPreamble,
            columnsJson,
            "Draft",
            now,
            ct);
        var batchId = headerSummary.BatchId;

        int itemIdColIdx = cols.FindIndex(c => c.Normalized is "itemid" or "item_id" or "ebayitemid");
        int skuColIdx = cols.FindIndex(c => c.Normalized is "customlabel" or "sku" or "inventory_sku");
        int actionColIdx = cols.FindIndex(c => c.Normalized == "action" || c.Normalized.StartsWith("action("));
        int titleColIdx = cols.FindIndex(c => c.Normalized is "title" or "name");
        int priceColIdx = cols.FindIndex(c => c.Normalized is "startprice" or "price");
        int qtyColIdx = cols.FindIndex(c => c.Normalized is "quantity" or "qty");
        int relColIdx = cols.FindIndex(c => c.Normalized == "relationship");
        int relDetColIdx = cols.FindIndex(c => c.Normalized == "relationshipdetails");

        const int sqlChunkSize = 1000;
        const int maxStreamingRows = 100_000;
        var rowBuffer = new List<StreamingParsedRow>(sqlChunkSize);

        int totalRows = 0;
        int validRows = 0;
        int blockedRows = 0;
        int matchedListings = 0;
        int alreadyInTargetState = 0;
        int notFoundCount = 0;

        async Task FlushStreamBufferAsync()
        {
            if (rowBuffer.Count == 0) return;

            var toInsert = new List<SaveBulkImportRowInput>(rowBuffer.Count);

            if (normalizedMode is "Delist" or "Relist")
            {
                var itemIds = rowBuffer
                    .Where(r => !string.IsNullOrWhiteSpace(r.ItemId))
                    .Select(r => r.ItemId!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var skus = rowBuffer
                    .Where(r => !string.IsNullOrWhiteSpace(r.Sku))
                    .Select(r => r.Sku!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var found = await _repo.LookupListingsByIdentifiersAsync(tenantId, itemIds, skus, ct);
                var byItem = found
                    .Where(x => !string.IsNullOrWhiteSpace(x.EbayItemId))
                    .GroupBy(x => x.EbayItemId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var bySku = found
                    .Where(x => !string.IsNullOrWhiteSpace(x.Sku))
                    .GroupBy(x => x.Sku!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                foreach (var r in rowBuffer)
                {
                    var errs = new List<string>();
                    string pushState = "pending";
                    string? pushErr = null;
                    string? matchedItemId = r.ItemId;

                    if (string.IsNullOrWhiteSpace(r.ItemId) && string.IsNullOrWhiteSpace(r.Sku))
                    {
                        errs.Add("Row is missing both ItemID and SKU.");
                        notFoundCount++;
                    }
                    else
                    {
                        ListingLookupItem? match = null;
                        if (!string.IsNullOrWhiteSpace(r.ItemId)) byItem.TryGetValue(r.ItemId, out match);
                        if (match is null && !string.IsNullOrWhiteSpace(r.Sku)) bySku.TryGetValue(r.Sku, out match);

                        if (match is null)
                        {
                            errs.Add($"No synced listing found for ItemID '{r.ItemId ?? "—"}' or SKU '{r.Sku ?? "—"}'. Run Sync eBay first.");
                            notFoundCount++;
                        }
                        else
                        {
                            matchedItemId = match.EbayItemId;
                            if (normalizedMode == "Delist" && match.Status == ListingStatus.Ended)
                            {
                                alreadyInTargetState++;
                                pushState = "pushed";
                                pushErr = "Already Ended — skipped.";
                            }
                            else if (normalizedMode == "Relist" && match.Status == ListingStatus.Active)
                            {
                                alreadyInTargetState++;
                                pushState = "pushed";
                                pushErr = "Already Active — skipped.";
                            }
                            else
                            {
                                matchedListings++;
                            }
                        }
                    }

                    if (errs.Count > 0) blockedRows++;
                    else validRows++;

                    toInsert.Add(new SaveBulkImportRowInput(
                        null,
                        r.RowNumber,
                        r.Sku ?? matchedItemId,
                        JsonSerializer.Serialize(r.Cells),
                        "[]",
                        JsonSerializer.Serialize(errs),
                        pushState,
                        pushErr,
                        pushState == "pushed" ? now : null,
                        pushState == "pushed" ? matchedItemId : null,
                        false));
                }
            }
            else
            {
                // Add mode lightweight server-side pre-validation (fast for 100k rows)
                foreach (var r in rowBuffer)
                {
                    var errs = new List<string>();
                    var title = titleColIdx >= 0 && r.Cells.TryGetValue($"col_{titleColIdx}", out var tv) ? tv.Trim() : string.Empty;
                    var priceRaw = priceColIdx >= 0 && r.Cells.TryGetValue($"col_{priceColIdx}", out var pv) ? pv.Trim() : string.Empty;
                    var qtyRaw = qtyColIdx >= 0 && r.Cells.TryGetValue($"col_{qtyColIdx}", out var qv) ? qv.Trim() : string.Empty;

                    if (string.IsNullOrWhiteSpace(r.Sku)) errs.Add("Missing CustomLabel/SKU.");
                    if (string.IsNullOrWhiteSpace(title)) errs.Add("Missing *Title.");
                    else if (title.Length > 80) errs.Add($"Title exceeds 80 chars ({title.Length}).");
                    if (!decimal.TryParse(priceRaw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var pr) || pr <= 0)
                        errs.Add("StartPrice must be > 0.");
                    if (!int.TryParse(qtyRaw, out var qt) || qt <= 0)
                        errs.Add("Quantity must be >= 1.");

                    if (errs.Count > 0) blockedRows++;
                    else
                    {
                        validRows++;
                        matchedListings++;
                    }

                    toInsert.Add(new SaveBulkImportRowInput(
                        null,
                        r.RowNumber,
                        r.Sku,
                        JsonSerializer.Serialize(r.Cells),
                        JsonSerializer.Serialize(r.Fitments),
                        JsonSerializer.Serialize(errs),
                        "pending",
                        null,
                        null,
                        null,
                        false));
                }
            }

            await _repo.AppendBulkImportRowsChunkAsync(tenantId, batchId, toInsert, ct);
            rowBuffer.Clear();
        }

        while (true)
        {
            var line = await ReadCsvRecordAsync(reader, ct);
            if (line is null) break;
            rawLineNo++;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var fields = ParseCsvLineFields(line);
            if (fields.All(string.IsNullOrWhiteSpace)) continue;

            // Attach eBay Compatibility child rows to the immediately preceding parent listing row
            if (normalizedMode == "Add" && relColIdx >= 0 && relColIdx < fields.Count
                && fields[relColIdx].Trim().Equals("Compatibility", StringComparison.OrdinalIgnoreCase))
            {
                if (rowBuffer.Count > 0 && relDetColIdx >= 0 && relDetColIdx < fields.Count)
                {
                    var fitVal = fields[relDetColIdx].Trim();
                    if (!string.IsNullOrWhiteSpace(fitVal))
                    {
                        rowBuffer[^1].Fitments.Add(fitVal);
                    }
                }
                continue;
            }

            totalRows++;
            if (totalRows > maxStreamingRows)
            {
                throw new RelistWorkflowException("CSV_ROW_LIMIT_EXCEEDED", $"Maximum {maxStreamingRows:N0} rows per streaming CSV upload. Split larger files into 100,000-row files.", 400);
            }

            var cells = new Dictionary<string, string>(rawHeaders.Count + 1);
            for (int i = 0; i < rawHeaders.Count; i++)
            {
                cells[$"col_{i}"] = i < fields.Count ? fields[i].Trim() : string.Empty;
            }

            var defaultAction = normalizedMode switch
            {
                "Delist" => "End",
                "Relist" => "Relist",
                _ => "Add"
            };

            if (syntheticActionColId is not null)
            {
                cells[syntheticActionColId] = defaultAction;
            }
            else if (actionColIdx >= 0 && string.IsNullOrWhiteSpace(cells[$"col_{actionColIdx}"]))
            {
                cells[$"col_{actionColIdx}"] = defaultAction;
            }

            var itemIdVal = itemIdColIdx >= 0 && cells.TryGetValue($"col_{itemIdColIdx}", out var iv) && !string.IsNullOrWhiteSpace(iv) ? iv.Trim() : null;
            var skuVal = skuColIdx >= 0 && cells.TryGetValue($"col_{skuColIdx}", out var sv) && !string.IsNullOrWhiteSpace(sv) ? sv.Trim() : null;

            rowBuffer.Add(new StreamingParsedRow(rawLineNo, itemIdVal, skuVal, cells, []));

            // Keep last row in buffer if Add mode so trailing Compatibility rows attach cleanly; flush at chunk boundary
            if (rowBuffer.Count >= sqlChunkSize && normalizedMode != "Add")
            {
                await FlushStreamBufferAsync();
            }
            else if (rowBuffer.Count > sqlChunkSize && normalizedMode == "Add")
            {
                var last = rowBuffer[^1];
                rowBuffer.RemoveAt(rowBuffer.Count - 1);
                await FlushStreamBufferAsync();
                rowBuffer.Add(last);
            }
        }

        await FlushStreamBufferAsync();
        await _repo.FinalizeStreamingBulkBatchCountsAsync(tenantId, batchId, totalRows, matchedListings, blockedRows, alreadyInTargetState, _clock.UtcNow, ct);

        var willUseFeedInProd = totalRows > 500;
        var engineHint = normalizedMode == "Add"
            ? (willUseFeedInProd
                ? "25-item Bulk Sell Inventory API in Sandbox · Auto-routes to eBay Sell Feed FX_LISTING (150k lines / 14.9 MB) in Production."
                : "25-item Bulk Sell Inventory API + 5-way parallel publish.")
            : (willUseFeedInProd
                ? $"10-way concurrent {normalizedMode} worker (25 rows/tick) · Production Sell Feed FX_LISTING ready for >500 rows."
                : $"10-way concurrent {normalizedMode} worker (25 rows/tick) with safety cap guardrails.");

        return new StreamingBulkUploadResultDto(
            batchId,
            fileName,
            normalizedMode,
            "Draft",
            totalRows,
            validRows,
            blockedRows,
            matchedListings,
            alreadyInTargetState,
            notFoundCount,
            willUseFeedInProd,
            engineHint);
    }

    private sealed record StreamingParsedRow(
        int RowNumber,
        string? ItemId,
        string? Sku,
        Dictionary<string, string> Cells,
        List<string> Fitments);

    private static string DetectModeFromPreamble(string? preamble)
    {
        if (string.IsNullOrWhiteSpace(preamble)) return "Add";
        if (preamble.Contains("#MODE=Delist", StringComparison.OrdinalIgnoreCase)) return "Delist";
        if (preamble.Contains("#MODE=Relist", StringComparison.OrdinalIgnoreCase)) return "Relist";
        return "Add";
    }

    private static string NormalizeHeaderKey(string raw)
    {
        var s = raw.Trim().TrimStart('*').ToLowerInvariant();
        if (s.StartsWith("action(")) return "action";
        return s;
    }

    private static async Task<string?> ReadCsvRecordAsync(StreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct);
        if (line is null) return null;

        // Handle multi-line quoted CSV fields safely
        int quoteCount = line.Count(c => c == '"');
        if (quoteCount % 2 == 0) return line;

        var sb = new StringBuilder(line);
        while (quoteCount % 2 != 0)
        {
            var next = await reader.ReadLineAsync(ct);
            if (next is null) break;
            sb.Append('\n').Append(next);
            quoteCount += next.Count(c => c == '"');
        }
        return sb.ToString();
    }

    private static List<string> ParseCsvLineFields(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            else
            {
                if (c == '"') inQuotes = true;
                else if (c == ',')
                {
                    fields.Add(sb.ToString());
                    sb.Clear();
                }
                else sb.Append(c);
            }
        }
        fields.Add(sb.ToString());
        return fields;
    }

    /// <summary>
    /// Background worker chunk processor for large Bulk CSV/Excel batches (up to 100,000+ rows).
    /// Reads ONLY the next chunk (25 rows) from SQL per tick (constant O(1) memory), supports Add, Delist (End), and Relist,
    /// respects Pause/Cancel between chunks, prevents duplicate Active SKU double-listing, and auto-pauses on eBay 429 / safety caps.
    /// </summary>
    public async Task<int> ProcessNextBulkImportChunkAsync(int maxRowsPerTick, CancellationToken ct)
    {
        var next = await _repo.GetNextQueuedBulkImportBatchAsync(ct);
        if (next is null) return 0;

        var (tenantId, userId, batchId) = next.Value;
        var res = await PushBulkImportBatchAsync(tenantId, userId, batchId, ct, maxRowsToProcess: maxRowsPerTick, respectPauseBetweenRows: true);
        return res.TotalProcessed;
    }

    public async Task<BulkBatchPushResultDto> PushBulkImportBatchAsync(
        Guid tenantId,
        Guid userId,
        Guid batchId,
        CancellationToken ct,
        int? maxRowsToProcess = null,
        bool respectPauseBetweenRows = false)
    {
        var meta = await _repo.GetBulkImportBatchMetaAsync(tenantId, batchId, ct)
            ?? throw new RelistWorkflowException("BATCH_NOT_FOUND", "Bulk CSV batch was not found.", 404);

        if (string.Equals(meta.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return new BulkBatchPushResultDto(batchId, "Cancelled", 0, 0, 0, 0, "Cancelled by user.");
        }

        var activeAccount = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        if (activeAccount is null || activeAccount.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(activeAccount.EncryptedRefreshToken))
        {
            if (respectPauseBetweenRows)
            {
                var rem = await _repo.CountPendingBulkImportRowsAsync(tenantId, batchId, includeFailed: false, ct);
                await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", _clock.UtcNow, ct, "eBay account disconnected. Reconnect in eBay Account and click Resume.");
                return new BulkBatchPushResultDto(batchId, "Paused", 0, 0, 0, rem, "eBay account disconnected.");
            }
            throw new RelistWorkflowException(
                "EBAY_NOT_CONNECTED",
                "Your eBay account is disconnected. Reconnect your eBay seller account before pushing a batch to eBay.",
                400);
        }

        if (respectPauseBetweenRows)
        {
            await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Running", _clock.UtcNow, ct);
        }

        var cols = ParseBatchColumns(meta.ColumnsJson).Where(c => c.Included).ToList();
        var validator = new Validators.CreateListingRequestValidator();
        var includeFailed = !respectPauseBetweenRows;
        var chunkLimit = maxRowsToProcess ?? 500;
        var toProcess = await _repo.GetPendingBulkImportRowsChunkAsync(tenantId, batchId, chunkLimit, includeFailed, ct);

        var defaultBatchAction = DetectModeFromPreamble(meta.InfoPreamble) switch
        {
            "Delist" => "End",
            "Relist" => "Relist",
            _ => "Add"
        };

        // Only load active SKU set if this chunk actually contains Add rows (saves memory for 100k Delist/Relist jobs)
        HashSet<string>? activeSkus = null;

        int processed = 0;
        int succeeded = 0;
        int failed = 0;
        string? pausedReason = null;

        // Per-batch caches so we don't hit SQL or OAuth/Business Policies repeatedly
        var conditionPolicyCache = new Dictionary<string, List<EbayConditionOption>?>(StringComparer.OrdinalIgnoreCase);
        string? cachedAccessToken = null;
        EbayBusinessPoliciesResult? cachedPolicies = null;
        EbaySellerBootstrapResult? cachedBootstrap = null;

        var pendingAddChunk = new List<(BulkImportRowDto Row, CreateListingRequest Req)>(25);
        var chunkQueuedSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingDelistChunk = new List<(BulkImportRowDto Row, string? ItemId, string? Sku, string Reason)>(25);
        var pendingRelistChunk = new List<(BulkImportRowDto Row, string? ItemId, string? Sku, decimal? Price, int? Quantity)>(25);

        async Task<string> GetAccessTokenAsync()
        {
            if (string.IsNullOrWhiteSpace(cachedAccessToken))
            {
                var refreshToken = _vault.Unprotect(activeAccount.EncryptedRefreshToken, activeAccount.KeyVersion);
                var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
                cachedAccessToken = tokenResult.AccessToken;
            }
            return cachedAccessToken;
        }

        async Task<bool> CheckPausedOrCancelledAsync()
        {
            if (!respectPauseBetweenRows || processed == 0) return false;
            var latestStatus = await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct);
            if (latestStatus is not null && latestStatus.Status is "Paused" or "Cancelled")
            {
                pausedReason = latestStatus.Status == "Cancelled" ? "Cancelled by user." : "Paused by user.";
                return true;
            }
            return false;
        }

        async Task<bool> FlushPendingAddChunkAsync()
        {
            if (pendingAddChunk.Count == 0) return true;

            var chunkNow = _clock.UtcNow;
            if (await CheckPausedOrCancelledAsync())
            {
                pendingAddChunk.Clear();
                chunkQueuedSkus.Clear();
                return false;
            }

            try
            {
                var safety = await GetSafetyLimitsAsync(tenantId, ct);
                if (safety.GlobalPause || safety.TenantPause)
                {
                    await EnforceActionGuardrailsAsync(tenantId, OperationAction.BulkUpload, 1, ct);
                }

                var remainingCap = Math.Max(0, safety.DailyCreateCap - safety.CreateUsedToday);
                if (remainingCap == 0)
                {
                    await EnforceActionGuardrailsAsync(tenantId, OperationAction.BulkUpload, 1, ct);
                }

                List<(BulkImportRowDto Row, CreateListingRequest Req)> batchToPush;
                (BulkImportRowDto Row, CreateListingRequest Req)? capExceededRow = null;
                if (remainingCap < pendingAddChunk.Count)
                {
                    batchToPush = pendingAddChunk.Take(remainingCap).ToList();
                    capExceededRow = pendingAddChunk[remainingCap];
                }
                else
                {
                    batchToPush = pendingAddChunk.ToList();
                }

                await EnforceActionGuardrailsAsync(tenantId, OperationAction.BulkUpload, batchToPush.Count, ct);

                var accessToken = await GetAccessTokenAsync();
                cachedPolicies ??= await _ebay.GetBusinessPoliciesAsync(accessToken, "EBAY_US", ct);

                var commands = new List<EbayCreateListingCommand>(batchToPush.Count);
                foreach (var (_, reqItem) in batchToPush)
                {
                    string? fulfillmentPolicyId = ResolvePolicyId(cachedPolicies.FulfillmentPolicies, reqItem.ShippingProfileName);
                    string? paymentPolicyId = ResolvePolicyId(cachedPolicies.PaymentPolicies, reqItem.PaymentProfileName);
                    string? returnPolicyId = ResolvePolicyId(cachedPolicies.ReturnPolicies, reqItem.ReturnProfileName);
                    string merchantLocationKey = cachedBootstrap?.MerchantLocationKey ?? "benzeen-warehouse";

                    if (string.IsNullOrWhiteSpace(fulfillmentPolicyId)
                        || string.IsNullOrWhiteSpace(paymentPolicyId)
                        || string.IsNullOrWhiteSpace(returnPolicyId))
                    {
                        cachedBootstrap ??= await _ebay.EnsureSellerSetupAsync(accessToken, ct);
                        merchantLocationKey = cachedBootstrap.MerchantLocationKey;
                        fulfillmentPolicyId ??= cachedBootstrap.FulfillmentPolicyId;
                        paymentPolicyId ??= cachedBootstrap.PaymentPolicyId;
                        returnPolicyId ??= cachedBootstrap.ReturnPolicyId;
                    }

                    commands.Add(BuildCreateListingCommand(reqItem, fulfillmentPolicyId, paymentPolicyId, returnPolicyId, merchantLocationKey));
                }

                var bulkResults = await _ebay.BulkCreateListingsOnEbayAsync(accessToken, commands, ct);

                var hitCircuitBreaker = false;
                foreach (var (chunkRow, reqItem) in batchToPush)
                {
                    var rowNow = _clock.UtcNow;
                    var skuKey = reqItem.Sku.Trim();
                    if (bulkResults.TryGetValue(skuKey, out var ebayRes) && ebayRes.Outcome == EbayRelistOutcomeKind.Succeeded)
                    {
                        try
                        {
                            var entity = await PersistCreatedListingAsync(tenantId, userId, activeAccount.EbayAccountId, reqItem, ebayRes, rowNow, ct);
                            activeSkus?.Add(skuKey);
                            await _repo.UpdateBulkImportRowResultAsync(
                                tenantId, batchId, chunkRow.RowId,
                                new UpdateBulkImportRowResultRequest("pushed", null, rowNow, entity.EbayItemId),
                                rowNow, ct);
                            processed++;
                            succeeded++;
                        }
                        catch (Exception ex)
                        {
                            var detailedMsg = ex.InnerException is not null ? $"{ex.Message} | {ex.InnerException.Message}" : ex.Message;
                            await _repo.UpdateBulkImportRowResultAsync(
                                tenantId, batchId, chunkRow.RowId,
                                new UpdateBulkImportRowResultRequest("failed", detailedMsg, rowNow, ebayRes.EbayItemId),
                                rowNow, ct);
                            processed++;
                            failed++;
                        }
                    }
                    else
                    {
                        var errText = ebayRes is not null
                            ? $"eBay rejected creating listing: {ebayRes.SanitizedErrorMessage ?? ebayRes.ErrorCode ?? "Unknown eBay error."}"
                            : "eBay bulk upload did not return a result for this SKU.";
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, chunkRow.RowId,
                            new UpdateBulkImportRowResultRequest("failed", errText, rowNow, null),
                            rowNow, ct);
                        processed++;
                        failed++;

                        if (!hitCircuitBreaker && ebayRes?.Outcome is EbayRelistOutcomeKind.RateLimited or EbayRelistOutcomeKind.TokenRevoked)
                        {
                            hitCircuitBreaker = true;
                            pausedReason = errText;
                        }
                    }
                }

                pendingAddChunk.Clear();
                chunkQueuedSkus.Clear();

                if (hitCircuitBreaker)
                {
                    await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", _clock.UtcNow, ct, pausedReason);
                    return false;
                }

                if (capExceededRow is not null)
                {
                    var capNow = _clock.UtcNow;
                    var capMsg = $"Daily Create / Bulk Upload safety cap ({safety.DailyCreateCap}/day) reached. Adjust your cap in Settings if intentional.";
                    if (!respectPauseBetweenRows)
                    {
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, capExceededRow.Value.Row.RowId,
                            new UpdateBulkImportRowResultRequest("failed", capMsg, capNow, null),
                            capNow, ct);
                        processed++;
                        failed++;
                    }
                    await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", capNow, ct, capMsg);
                    pausedReason = capMsg;
                    return false;
                }

                return true;
            }
            catch (RelistWorkflowException ex) when (ex.HttpStatus is 401 or 409 or 429 || ex.ErrorCode == "EBAY_OAUTH_FAILED" || ex.ErrorCode == "EBAY_NOT_CONNECTED")
            {
                // In background worker mode, keep rows cleanly pending instead of marking healthy rows as failed on safety caps
                if (!respectPauseBetweenRows && pendingAddChunk.Count > 0)
                {
                    var firstRow = pendingAddChunk[0].Row;
                    await _repo.UpdateBulkImportRowResultAsync(
                        tenantId, batchId, firstRow.RowId,
                        new UpdateBulkImportRowResultRequest("failed", ex.Message, chunkNow, null),
                        chunkNow, ct);
                    processed++;
                    failed++;
                }
                await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", chunkNow, ct, ex.Message);
                pausedReason = ex.Message;
                pendingAddChunk.Clear();
                chunkQueuedSkus.Clear();
                return false;
            }
            catch (Exception ex)
            {
                var detailedMsg = ex.InnerException is not null ? $"{ex.Message} | {ex.InnerException.Message}" : ex.Message;
                foreach (var (chunkRow, _) in pendingAddChunk)
                {
                    await _repo.UpdateBulkImportRowResultAsync(
                        tenantId, batchId, chunkRow.RowId,
                        new UpdateBulkImportRowResultRequest("failed", detailedMsg, chunkNow, null),
                        chunkNow, ct);
                    processed++;
                    failed++;
                }
                pendingAddChunk.Clear();
                chunkQueuedSkus.Clear();
                return true;
            }
        }

        async Task<bool> FlushPendingDelistChunkAsync()
        {
            if (pendingDelistChunk.Count == 0) return true;
            var chunkNow = _clock.UtcNow;
            if (await CheckPausedOrCancelledAsync())
            {
                pendingDelistChunk.Clear();
                return false;
            }

            try
            {
                var safety = await GetSafetyLimitsAsync(tenantId, ct);
                if (safety.GlobalPause || safety.TenantPause)
                {
                    await EnforceActionGuardrailsAsync(tenantId, OperationAction.Delist, 1, ct);
                }

                var itemIds = pendingDelistChunk.Where(x => !string.IsNullOrWhiteSpace(x.ItemId)).Select(x => x.ItemId!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var skus = pendingDelistChunk.Where(x => !string.IsNullOrWhiteSpace(x.Sku)).Select(x => x.Sku!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var matched = await _repo.LookupListingsByIdentifiersAsync(tenantId, itemIds, skus, ct);
                var byItem = matched.GroupBy(x => x.EbayItemId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var bySku = matched.Where(x => !string.IsNullOrWhiteSpace(x.Sku)).GroupBy(x => x.Sku!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var actionable = new List<(BulkImportRowDto Row, ListingLookupItem Target, string Reason)>();
                foreach (var entry in pendingDelistChunk)
                {
                    ListingLookupItem? target = null;
                    if (!string.IsNullOrWhiteSpace(entry.ItemId)) byItem.TryGetValue(entry.ItemId, out target);
                    if (target is null && !string.IsNullOrWhiteSpace(entry.Sku)) bySku.TryGetValue(entry.Sku, out target);

                    if (target is null)
                    {
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, entry.Row.RowId,
                            new UpdateBulkImportRowResultRequest("failed", $"No synced listing found for ItemID '{entry.ItemId ?? "—"}' or SKU '{entry.Sku ?? "—"}'.", chunkNow, null),
                            chunkNow, ct);
                        processed++;
                        failed++;
                    }
                    else if (target.Status == ListingStatus.Ended)
                    {
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, entry.Row.RowId,
                            new UpdateBulkImportRowResultRequest("pushed", "Already Ended — skipped.", chunkNow, target.EbayItemId),
                            chunkNow, ct);
                        processed++;
                        succeeded++;
                    }
                    else
                    {
                        actionable.Add((entry.Row, target, entry.Reason));
                    }
                }

                pendingDelistChunk.Clear();
                if (actionable.Count == 0) return true;

                var remainingCap = Math.Max(0, safety.DailyDelistCap - safety.DelistUsedToday);
                if (remainingCap == 0)
                {
                    await EnforceActionGuardrailsAsync(tenantId, OperationAction.Delist, 1, ct);
                }

                var toExecute = remainingCap < actionable.Count ? actionable.Take(remainingCap).ToList() : actionable;
                var capExceeded = remainingCap < actionable.Count ? actionable[remainingCap].Row : null;

                var accessToken = await GetAccessTokenAsync();
                var cmds = toExecute.Select(x => new EbayDelistCommand(x.Target.EbayItemId, x.Target.Sku, x.Reason, x.Target.ManagementSource)).ToList();
                var ebayResults = await _ebay.BulkDelistListingsOnEbayAsync(accessToken, cmds, ct);

                var hitBreaker = false;
                foreach (var (row, target, reason) in toExecute)
                {
                    var rowNow = _clock.UtcNow;
                    if (ebayResults.TryGetValue(target.EbayItemId, out var res) && res.Outcome == EbayRelistOutcomeKind.Succeeded)
                    {
                        await _repo.DelistListingAsync(tenantId, target.ListingId, userId, reason, rowNow, ct);
                        if (!string.IsNullOrWhiteSpace(target.Sku)) activeSkus?.Remove(target.Sku);
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, row.RowId,
                            new UpdateBulkImportRowResultRequest("pushed", null, rowNow, target.EbayItemId),
                            rowNow, ct);
                        processed++;
                        succeeded++;
                    }
                    else
                    {
                        var errText = res is not null
                            ? $"eBay rejected delisting: {res.SanitizedErrorMessage ?? res.ErrorCode ?? "Unknown error."}"
                            : "eBay bulk delist returned no response.";
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, row.RowId,
                            new UpdateBulkImportRowResultRequest("failed", errText, rowNow, null),
                            rowNow, ct);
                        processed++;
                        failed++;

                        if (!hitBreaker && res?.Outcome is EbayRelistOutcomeKind.RateLimited or EbayRelistOutcomeKind.TokenRevoked)
                        {
                            hitBreaker = true;
                            pausedReason = errText;
                        }
                    }
                }

                if (hitBreaker)
                {
                    await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", _clock.UtcNow, ct, pausedReason);
                    return false;
                }

                if (capExceeded is not null)
                {
                    var capMsg = $"Daily Delist safety cap ({safety.DailyDelistCap}/day) reached. Adjust your cap in Settings if intentional.";
                    if (!respectPauseBetweenRows)
                    {
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, capExceeded.RowId,
                            new UpdateBulkImportRowResultRequest("failed", capMsg, _clock.UtcNow, null),
                            _clock.UtcNow, ct);
                        processed++;
                        failed++;
                    }
                    await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", _clock.UtcNow, ct, capMsg);
                    pausedReason = capMsg;
                    return false;
                }

                return true;
            }
            catch (RelistWorkflowException ex) when (ex.HttpStatus is 401 or 409 or 429 || ex.ErrorCode == "EBAY_OAUTH_FAILED" || ex.ErrorCode == "EBAY_NOT_CONNECTED")
            {
                await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", chunkNow, ct, ex.Message);
                pausedReason = ex.Message;
                pendingDelistChunk.Clear();
                return false;
            }
        }

        async Task<bool> FlushPendingRelistChunkAsync()
        {
            if (pendingRelistChunk.Count == 0) return true;
            var chunkNow = _clock.UtcNow;
            if (await CheckPausedOrCancelledAsync())
            {
                pendingRelistChunk.Clear();
                return false;
            }

            try
            {
                var safety = await GetSafetyLimitsAsync(tenantId, ct);
                if (safety.GlobalPause || safety.TenantPause)
                {
                    await EnforceActionGuardrailsAsync(tenantId, OperationAction.Relist, 1, ct);
                }

                var itemIds = pendingRelistChunk.Where(x => !string.IsNullOrWhiteSpace(x.ItemId)).Select(x => x.ItemId!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var skus = pendingRelistChunk.Where(x => !string.IsNullOrWhiteSpace(x.Sku)).Select(x => x.Sku!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var matched = await _repo.LookupListingsByIdentifiersAsync(tenantId, itemIds, skus, ct);
                var byItem = matched.GroupBy(x => x.EbayItemId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var bySku = matched.Where(x => !string.IsNullOrWhiteSpace(x.Sku)).GroupBy(x => x.Sku!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var actionable = new List<(BulkImportRowDto Row, ListingLookupItem Target, decimal Price, int Qty)>();
                foreach (var entry in pendingRelistChunk)
                {
                    ListingLookupItem? target = null;
                    if (!string.IsNullOrWhiteSpace(entry.ItemId)) byItem.TryGetValue(entry.ItemId, out target);
                    if (target is null && !string.IsNullOrWhiteSpace(entry.Sku)) bySku.TryGetValue(entry.Sku, out target);

                    if (target is null)
                    {
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, entry.Row.RowId,
                            new UpdateBulkImportRowResultRequest("failed", $"No synced listing found for ItemID '{entry.ItemId ?? "—"}' or SKU '{entry.Sku ?? "—"}'.", chunkNow, null),
                            chunkNow, ct);
                        processed++;
                        failed++;
                    }
                    else if (target.Status == ListingStatus.Active)
                    {
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, entry.Row.RowId,
                            new UpdateBulkImportRowResultRequest("pushed", "Already Active — skipped.", chunkNow, target.EbayItemId),
                            chunkNow, ct);
                        processed++;
                        succeeded++;
                    }
                    else
                    {
                        var desiredPrice = entry.Price.HasValue && entry.Price.Value > 0 ? entry.Price.Value : target.Price;
                        var desiredQty = entry.Quantity.HasValue && entry.Quantity.Value > 0 ? entry.Quantity.Value : Math.Max(1, target.Quantity);
                        actionable.Add((entry.Row, target, desiredPrice, desiredQty));
                    }
                }

                pendingRelistChunk.Clear();
                if (actionable.Count == 0) return true;

                var remainingCap = Math.Max(0, safety.DailyRelistCap - safety.RelistUsedToday);
                if (remainingCap == 0)
                {
                    await EnforceActionGuardrailsAsync(tenantId, OperationAction.Relist, 1, ct);
                }

                var toExecute = remainingCap < actionable.Count ? actionable.Take(remainingCap).ToList() : actionable;
                var capExceeded = remainingCap < actionable.Count ? actionable[remainingCap].Row : null;

                var accessToken = await GetAccessTokenAsync();
                var cmds = toExecute.Select(x => new EbayRelistCommand(
                    Guid.NewGuid(),
                    x.Target.EbayItemId,
                    x.Target.Sku,
                    x.Target.MarketplaceId,
                    x.Price,
                    x.Target.Currency,
                    x.Qty,
                    x.Target.ManagementSource,
                    PreserveFitment: true)).ToList();

                var ebayResults = await _ebay.BulkRelistListingsOnEbayAsync(accessToken, cmds, ct);

                var hitBreaker = false;
                foreach (var (row, target, price, qty) in toExecute)
                {
                    var rowNow = _clock.UtcNow;
                    if (ebayResults.TryGetValue(target.EbayItemId, out var res) && res.Outcome == EbayRelistOutcomeKind.Succeeded)
                    {
                        var newItemId = !string.IsNullOrWhiteSpace(res.NewEbayItemId) ? res.NewEbayItemId : target.EbayItemId;
                        await _repo.MarkListingRelistedAsync(tenantId, target.ListingId, newItemId, rowNow, ct);
                        if (!string.IsNullOrWhiteSpace(target.Sku)) activeSkus?.Add(target.Sku);
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, row.RowId,
                            new UpdateBulkImportRowResultRequest("pushed", null, rowNow, newItemId),
                            rowNow, ct);
                        processed++;
                        succeeded++;
                    }
                    else
                    {
                        var errText = res is not null
                            ? $"eBay rejected relisting: {res.SanitizedErrorMessage ?? res.ErrorCode ?? "Unknown error."}"
                            : "eBay bulk relist returned no response.";
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, row.RowId,
                            new UpdateBulkImportRowResultRequest("failed", errText, rowNow, null),
                            rowNow, ct);
                        processed++;
                        failed++;

                        if (!hitBreaker && res?.Outcome is EbayRelistOutcomeKind.RateLimited or EbayRelistOutcomeKind.TokenRevoked)
                        {
                            hitBreaker = true;
                            pausedReason = errText;
                        }
                    }
                }

                if (hitBreaker)
                {
                    await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", _clock.UtcNow, ct, pausedReason);
                    return false;
                }

                if (capExceeded is not null)
                {
                    var capMsg = $"Daily Relist safety cap ({safety.DailyRelistCap}/day) reached. Adjust your cap in Settings if intentional.";
                    if (!respectPauseBetweenRows)
                    {
                        await _repo.UpdateBulkImportRowResultAsync(
                            tenantId, batchId, capExceeded.RowId,
                            new UpdateBulkImportRowResultRequest("failed", capMsg, _clock.UtcNow, null),
                            _clock.UtcNow, ct);
                        processed++;
                        failed++;
                    }
                    await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", _clock.UtcNow, ct, capMsg);
                    pausedReason = capMsg;
                    return false;
                }

                return true;
            }
            catch (RelistWorkflowException ex) when (ex.HttpStatus is 401 or 409 or 429 || ex.ErrorCode == "EBAY_OAUTH_FAILED" || ex.ErrorCode == "EBAY_NOT_CONNECTED")
            {
                await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, "Paused", chunkNow, ct, ex.Message);
                pausedReason = ex.Message;
                pendingRelistChunk.Clear();
                return false;
            }
        }

        var actionCol = cols.FirstOrDefault(c => c.Normalized == "action" || c.Normalized.StartsWith("action("));
        var itemIdCol = cols.FirstOrDefault(c => c.Normalized is "itemid" or "item_id" or "ebayitemid");
        var skuCol = cols.FirstOrDefault(c => c.Normalized is "customlabel" or "sku" or "inventory_sku");
        var reasonCol = cols.FirstOrDefault(c => c.Normalized is "endcode" or "reason" or "endreason");
        var priceCol = cols.FirstOrDefault(c => c.Normalized is "startprice" or "price");
        var qtyCol = cols.FirstOrDefault(c => c.Normalized is "quantity" or "qty");

        foreach (var row in toProcess)
        {
            var now = _clock.UtcNow;
            var cells = ParseRowCells(row.CellsJson);
            var fitments = ParseRowFitments(row.FitmentJson);

            var actionVal = actionCol is not null && cells.TryGetValue(actionCol.Id, out var av) && !string.IsNullOrWhiteSpace(av)
                ? av.Trim()
                : defaultBatchAction;

            if (actionVal.Equals("End", StringComparison.OrdinalIgnoreCase) || actionVal.Equals("Delist", StringComparison.OrdinalIgnoreCase))
            {
                if (!await FlushPendingAddChunkAsync()) break;
                if (!await FlushPendingRelistChunkAsync()) break;

                var itemId = itemIdCol is not null && cells.TryGetValue(itemIdCol.Id, out var iv) ? iv.Trim() : null;
                var sku = skuCol is not null && cells.TryGetValue(skuCol.Id, out var sv) ? sv.Trim() : null;
                var reason = reasonCol is not null && cells.TryGetValue(reasonCol.Id, out var rv) && !string.IsNullOrWhiteSpace(rv) ? rv.Trim() : "NotAvailable";
                pendingDelistChunk.Add((row, itemId, sku, reason));

                if (pendingDelistChunk.Count >= 25)
                {
                    if (!await FlushPendingDelistChunkAsync()) break;
                }
                continue;
            }

            if (actionVal.Equals("Relist", StringComparison.OrdinalIgnoreCase))
            {
                if (!await FlushPendingAddChunkAsync()) break;
                if (!await FlushPendingDelistChunkAsync()) break;

                var itemId = itemIdCol is not null && cells.TryGetValue(itemIdCol.Id, out var iv) ? iv.Trim() : null;
                var sku = skuCol is not null && cells.TryGetValue(skuCol.Id, out var sv) ? sv.Trim() : null;
                decimal? parsedPrice = priceCol is not null && cells.TryGetValue(priceCol.Id, out var pv)
                    && decimal.TryParse(pv, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var pr)
                    ? pr : null;
                int? parsedQty = qtyCol is not null && cells.TryGetValue(qtyCol.Id, out var qv)
                    && int.TryParse(qv, out var qt)
                    ? qt : null;

                pendingRelistChunk.Add((row, itemId, sku, parsedPrice, parsedQty));
                if (pendingRelistChunk.Count >= 25)
                {
                    if (!await FlushPendingRelistChunkAsync()) break;
                }
                continue;
            }

            // Action = Add
            if (!await FlushPendingDelistChunkAsync()) break;
            if (!await FlushPendingRelistChunkAsync()) break;

            activeSkus ??= await _repo.GetActiveListingSkusAsync(tenantId, ct);

            var req = BuildCreateRequestFromBatchRow(cols, cells, fitments);
            var trimmedSku = req.Sku?.Trim() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(trimmedSku) && (activeSkus.Contains(trimmedSku) || chunkQueuedSkus.Contains(trimmedSku)))
            {
                await _repo.UpdateBulkImportRowResultAsync(
                    tenantId, batchId, row.RowId,
                    new UpdateBulkImportRowResultRequest("failed", $"Duplicate active SKU '{trimmedSku}' — already listed on eBay or duplicated in this batch. Edit the active listing instead of Add to avoid overselling.", now, null),
                    now, ct);
                processed++;
                failed++;
                continue;
            }

            var validation = await validator.ValidateAsync(req, ct);
            if (!validation.IsValid)
            {
                var errMsg = string.Join(" ", validation.Errors.Select(e => e.ErrorMessage));
                await _repo.UpdateBulkImportRowResultAsync(
                    tenantId, batchId, row.RowId,
                    new UpdateBulkImportRowResultRequest("failed", errMsg, now, null),
                    now, ct);
                processed++;
                failed++;
                continue;
            }

            var catKey = req.CategoryId.Trim();
            if (!conditionPolicyCache.TryGetValue(catKey, out var allowedConds))
            {
                var cachedCondPolicy = await _repo.GetCategoryConditionPolicyCacheAsync("EBAY_MOTORS_US", catKey, now, ct);
                allowedConds = cachedCondPolicy is not null
                    ? JsonSerializer.Deserialize<List<EbayConditionOption>>(cachedCondPolicy.AllowedConditionsJson)
                    : null;
                conditionPolicyCache[catKey] = allowedConds;
            }
            if (allowedConds is { Count: > 0 } && !allowedConds.Any(c => string.Equals(c.ConditionId, req.ConditionId, StringComparison.Ordinal)))
            {
                var allowedList = string.Join(", ", allowedConds.Select(c => $"{c.ConditionId} ({c.ConditionDescription})"));
                await _repo.UpdateBulkImportRowResultAsync(
                    tenantId, batchId, row.RowId,
                    new UpdateBulkImportRowResultRequest("failed", $"ConditionId '{req.ConditionId}' is not allowed for eBay category {req.CategoryId}. Allowed: {allowedList}.", now, null),
                    now, ct);
                processed++;
                failed++;
                continue;
            }

            pendingAddChunk.Add((row, req));
            if (!string.IsNullOrWhiteSpace(trimmedSku)) chunkQueuedSkus.Add(trimmedSku);

            if (pendingAddChunk.Count >= 25)
            {
                if (!await FlushPendingAddChunkAsync()) break;
            }
        }

        if (pausedReason is null && pendingAddChunk.Count > 0) await FlushPendingAddChunkAsync();
        if (pausedReason is null && pendingDelistChunk.Count > 0) await FlushPendingDelistChunkAsync();
        if (pausedReason is null && pendingRelistChunk.Count > 0) await FlushPendingRelistChunkAsync();

        var remaining = await _repo.CountPendingBulkImportRowsAsync(tenantId, batchId, includeFailed: false, ct);
        if (pausedReason is null && remaining == 0)
        {
            var afterSummary = await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct);
            var finalStatus = afterSummary is not null && afterSummary.FailedRows == 0 && afterSummary.BlockedRows == 0 && afterSummary.PushedRows > 0
                ? "Completed"
                : "Partial";
            await _repo.SetBulkImportBatchStatusAsync(tenantId, batchId, finalStatus, _clock.UtcNow, ct);
        }

        var refreshed = await _repo.GetBulkImportBatchSummaryAsync(tenantId, batchId, ct);
        var finalState = pausedReason is not null ? "Paused" : (refreshed?.Status ?? "Partial");
        if (_notifier is not null && (pausedReason is not null || remaining == 0) && refreshed is not null)
        {
            var bulkSummary = pausedReason is not null
                ? $"Bulk batch '{refreshed.FileName}' paused after {refreshed.PushedRows:N0} pushed, {refreshed.FailedRows:N0} failed, {remaining:N0} remaining. Reason: {pausedReason}"
                : $"Bulk batch '{refreshed.FileName}' finished ({finalState}): {refreshed.PushedRows:N0} succeeded, {refreshed.FailedRows:N0} failed out of {refreshed.TotalRows:N0} total rows.";

            await _notifier.NotifyListingChangedAsync(new ListingChangeNotification(
                TenantId: tenantId,
                ActorUserId: userId,
                EventType: ListingChangeEventType.BulkSummary,
                SubjectTag: $"Bulk {finalState}",
                Title: refreshed.FileName,
                Summary: bulkSummary), ct);
        }

        return new BulkBatchPushResultDto(
            batchId,
            finalState,
            processed,
            succeeded,
            failed,
            remaining,
            pausedReason);
    }

    public async Task<(string FileName, string CsvContent)> ExportBulkImportFailedCsvAsync(
        Guid tenantId,
        Guid batchId,
        CancellationToken ct)
    {
        var detail = await _repo.GetBulkImportBatchDetailAsync(tenantId, batchId, ct)
            ?? throw new RelistWorkflowException("BATCH_NOT_FOUND", "Bulk CSV batch was not found.", 404);

        var keptCols = ParseBatchColumns(detail.ColumnsJson).Where(c => c.Included).ToList();
        var issueRows = detail.Rows
            .Where(r => !r.IsDeleted && (r.ValidationErrorsJson != "[]" || string.Equals(r.PushState, "failed", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(r => r.RowNumber)
            .ToList();

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(detail.InfoPreamble))
        {
            sb.AppendLine(detail.InfoPreamble);
        }

        var headerLine = keptCols.Select(c => EscapeCsv(c.Header))
            .Concat(["IssueStage", "ErrorDetails", "FailedAt", "OriginalLineNumber"]);
        sb.AppendLine(string.Join(",", headerLine));

        var relIdx = keptCols.FindIndex(c => c.Normalized == "relationship");
        var relDetIdx = keptCols.FindIndex(c => c.Normalized == "relationshipdetails");
        var fallbackNow = _clock.UtcNow.ToString("O");

        foreach (var r in issueRows)
        {
            var cells = ParseRowCells(r.CellsJson);
            var isPushFail = string.Equals(r.PushState, "failed", StringComparison.OrdinalIgnoreCase);
            var stage = isPushFail ? "PushFailed" : "PreValidation";
            var errDetails = isPushFail
                ? (r.PushError ?? "Server rejected row")
                : string.Join("; ", ParseStringArray(r.ValidationErrorsJson));
            var failedAt = r.PushTimestamp?.ToString("O") ?? fallbackNow;

            var rowCols = keptCols.Select(c => EscapeCsv(cells.TryGetValue(c.Id, out var v) ? v : string.Empty))
                .Concat([EscapeCsv(stage), EscapeCsv(errDetails), EscapeCsv(failedAt), r.RowNumber.ToString()]);
            sb.AppendLine(string.Join(",", rowCols));

            if (relIdx >= 0 && relDetIdx >= 0)
            {
                foreach (var fit in ParseStringArray(r.FitmentJson))
                {
                    var fitLine = keptCols.Select((_, idx) =>
                        idx == relIdx ? "Compatibility"
                        : idx == relDetIdx ? EscapeCsv(fit)
                        : string.Empty)
                        .Concat(["", "", "", ""]);
                    sb.AppendLine(string.Join(",", fitLine));
                }
            }
        }

        var baseName = Path.GetFileNameWithoutExtension(detail.FileName);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "listings";
        return ($"{baseName}-failed-rows-{_clock.UtcNow:yyyy-MM-dd}.csv", sb.ToString());
    }

    private sealed record BatchColumnModel(string Id, string Header, string Normalized, bool Included);

    private static List<BatchColumnModel> ParseBatchColumns(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<BatchColumnModel>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static Dictionary<string, string> ParseRowCells(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
        }
        catch
        {
            return new();
        }
    }

    private static List<string> ParseStringArray(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static List<FitmentEntryDto> ParseRowFitments(string json)
    {
        var list = new List<FitmentEntryDto>();
        foreach (var line in ParseStringArray(json))
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in line.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = part.IndexOf('=');
                if (idx > 0) map[part[..idx].Trim()] = part[(idx + 1)..].Trim();
            }

            if (map.TryGetValue("year", out var y) && map.TryGetValue("make", out var mk) && map.TryGetValue("model", out var md))
            {
                map.TryGetValue("trim", out var tr);
                map.TryGetValue("engine", out var eng);
                list.Add(new FitmentEntryDto(y, mk, md, tr, eng));
            }
        }
        return list;
    }

    private static CreateListingRequest BuildCreateRequestFromBatchRow(
        List<BatchColumnModel> keptCols,
        Dictionary<string, string> cells,
        List<FitmentEntryDto> fitments)
    {
        string GetVal(params Func<string, bool>[] matchers)
        {
            var col = keptCols.FirstOrDefault(c => matchers.Any(m => m(c.Normalized)));
            return col is not null && cells.TryGetValue(col.Id, out var val) ? val.Trim() : string.Empty;
        }

        decimal? TryDec(string s) => decimal.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
        int? TryInt(string s) => int.TryParse(s, out var i) ? i : null;

        var rawPics = GetVal(h => h is "picurl" or "imageurls" or "imageurl" or "image_url");
        var images = rawPics.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        var wMaj = TryDec(GetVal(h => h == "weightmajor")) ?? 0m;
        var wMin = TryDec(GetVal(h => h == "weightminor")) ?? 0m;
        decimal? weightLbs = wMaj > 0 || wMin > 0 ? Math.Round(wMaj + wMin / 16m, 2) : null;

        var brand = GetVal(h => h is "c:brand" or "brand");
        var cond = GetVal(h => h is "conditionid" or "condition_id" or "condition");
        var rawCat = GetVal(h => h is "category" or "categoryid" or "category_id");

        // Dynamically forward EVERY C:* item specific column from CSV/Excel so zero category-specific fields are dropped
        var extraAspects = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in keptCols)
        {
            if (!col.Header.TrimStart('*').StartsWith("C:", StringComparison.OrdinalIgnoreCase)) continue;
            var aspectName = col.Header.TrimStart('*')[2..].Trim();
            if (string.IsNullOrWhiteSpace(aspectName)) continue;
            if (cells.TryGetValue(col.Id, out var rawVal) && !string.IsNullOrWhiteSpace(rawVal))
            {
                var splitVals = rawVal.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (splitVals.Length > 0) extraAspects[aspectName] = splitVals;
            }
        }

        var storeCats = new List<string>();
        var sc1 = GetVal(h => h == "storecategory");
        var sc2 = GetVal(h => h == "storecategory2");
        if (!string.IsNullOrWhiteSpace(sc1)) storeCats.Add(sc1);
        if (!string.IsNullOrWhiteSpace(sc2)) storeCats.Add(sc2);

        var bestOfferRaw = GetVal(h => h == "bestofferenabled");
        var bestOfferEnabled = bestOfferRaw is "1" || bestOfferRaw.Equals("true", StringComparison.OrdinalIgnoreCase) || bestOfferRaw.Equals("yes", StringComparison.OrdinalIgnoreCase);

        return new CreateListingRequest(
            Sku: GetVal(h => h is "customlabel" or "sku" or "inventory_sku"),
            Title: GetVal(h => h is "title" or "name"),
            Subtitle: NullIfEmpty(GetVal(h => h == "subtitle")),
            CategoryId: string.IsNullOrWhiteSpace(rawCat) ? "177697" : rawCat,
            ConditionId: string.IsNullOrWhiteSpace(cond) ? "3000" : cond,
            ConditionDescription: NullIfEmpty(GetVal(h => h == "conditiondescription")),
            Price: TryDec(GetVal(h => h is "startprice" or "price")) ?? 0m,
            Currency: "USD",
            Quantity: TryInt(GetVal(h => h is "quantity" or "qty")) ?? 0,
            Description: NullIfEmpty(GetVal(h => h == "description")),
            Brand: string.IsNullOrWhiteSpace(brand) ? "Unbranded" : brand,
            ManufacturerPartNumber: NullIfEmpty(GetVal(h => h is "c:manufacturer part number" or "mpn" or "partnumber")),
            OemPartNumber: NullIfEmpty(GetVal(h => h is "c:oe/oem part number" or "oem")),
            InterchangePartNumber: NullIfEmpty(GetVal(h => h == "c:interchange part number")),
            PlacementOnVehicle: NullIfEmpty(GetVal(h => h == "c:placement on vehicle")),
            UniversalFitment: GetVal(h => h is "c:universal fitment" or "universal_fitment").Equals("yes", StringComparison.OrdinalIgnoreCase),
            Warranty: NullIfEmpty(GetVal(h => h == "c:manufacturer warranty")),
            Prop65Warning: NullIfEmpty(GetVal(h => h == "c:california prop 65 warning")),
            ImageUrls: images,
            WeightLbs: weightLbs,
            PackageLengthIn: TryDec(GetVal(h => h == "packagelength")),
            PackageWidthIn: TryDec(GetVal(h => h == "packagewidth")),
            PackageDepthIn: TryDec(GetVal(h => h == "packagedepth")),
            DispatchTimeMax: TryInt(GetVal(h => h == "dispatchtimemax")) ?? 1,
            ShippingProfileName: NullIfEmpty(GetVal(h => h is "shippingprofilename" or "shippingprofileid")),
            ReturnProfileName: NullIfEmpty(GetVal(h => h is "returnprofilename" or "returnprofileid")),
            PaymentProfileName: NullIfEmpty(GetVal(h => h is "paymentprofilename" or "paymentprofileid")),
            FitmentVehicles: fitments,
            Source: "BulkCsv",
            DonorVin: NullIfEmpty(GetVal(h => h is "c:donor vehicle vin" or "c:vin" or "vin" or "donorvin")),
            Mileage: NullIfEmpty(GetVal(h => h is "c:mileage" or "mileage")),
            PartGrade: NullIfEmpty(GetVal(h => h is "c:grade" or "c:condition grade" or "grade")),
            HollanderInterchange: NullIfEmpty(GetVal(h => h is "c:hollander interchange" or "c:hollander" or "hollander")),
            StockNumber: NullIfEmpty(GetVal(h => h is "c:stock number" or "stocknumber" or "stock_number")),
            Upc: NullIfEmpty(GetVal(h => h is "product:upc" or "p:upc" or "upc")),
            Ean: NullIfEmpty(GetVal(h => h is "product:ean" or "p:ean" or "ean")),
            Epid: NullIfEmpty(GetVal(h => h is "product:epid" or "p:epid" or "epid")),
            SecondaryCategoryId: NullIfEmpty(GetVal(h => h == "category2")),
            StoreCategoryNames: storeCats.Count > 0 ? storeCats : null,
            BestOfferEnabled: bestOfferEnabled,
            BestOfferAutoAcceptPrice: TryDec(GetVal(h => h == "bestofferautoacceptprice")),
            MinimumBestOfferPrice: TryDec(GetVal(h => h == "minimumbestofferprice")),
            ExtraAspects: extraAspects.Count > 0 ? extraAspects : null);
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private sealed record ListingRevertSnapshot(
        string Title,
        decimal Price,
        int Quantity,
        string? Sku,
        string CategoryId,
        ListingDetailsDto? Details);

    private static List<FieldDiffDto> ComputeFieldDiffs(
        Listing current,
        ListingDetailsDto? oldDetails,
        string newTitle,
        decimal newPrice,
        int newQty,
        string? newSku,
        string newCategory,
        ListingDetailsDto newDetails)
    {
        var diffs = new List<FieldDiffDto>();
        void AddIfChanged(string field, string? oldVal, string? newVal)
        {
            var o = string.IsNullOrWhiteSpace(oldVal) ? null : oldVal.Trim();
            var n = string.IsNullOrWhiteSpace(newVal) ? null : newVal.Trim();
            if (!string.Equals(o, n, StringComparison.Ordinal))
            {
                diffs.Add(new FieldDiffDto(field, o ?? "—", n ?? "—"));
            }
        }

        if (current.Price != newPrice)
            diffs.Add(new FieldDiffDto("Price", $"${current.Price:F2}", $"${newPrice:F2}"));
        if (current.Quantity != newQty)
            diffs.Add(new FieldDiffDto("Quantity", current.Quantity.ToString(), newQty.ToString()));

        AddIfChanged("Title", current.Title, newTitle);
        AddIfChanged("SKU", current.Sku, newSku);
        AddIfChanged("Category", current.CategoryId, newCategory);
        AddIfChanged("Subtitle", oldDetails?.Subtitle, newDetails.Subtitle);
        AddIfChanged("Condition", oldDetails?.ConditionId, newDetails.ConditionId);
        AddIfChanged("Brand", oldDetails?.Brand, newDetails.Brand);
        AddIfChanged("MPN", oldDetails?.ManufacturerPartNumber, newDetails.ManufacturerPartNumber);
        AddIfChanged("OE/OEM", oldDetails?.OemPartNumber, newDetails.OemPartNumber);
        AddIfChanged("Condition Desc", oldDetails?.ConditionDescription, newDetails.ConditionDescription);
        AddIfChanged("Donor VIN", oldDetails?.DonorVin, newDetails.DonorVin);
        AddIfChanged("Mileage", oldDetails?.Mileage, newDetails.Mileage);
        AddIfChanged("Grade", oldDetails?.PartGrade, newDetails.PartGrade);
        AddIfChanged("Hollander", oldDetails?.HollanderInterchange, newDetails.HollanderInterchange);
        AddIfChanged("Stock #", oldDetails?.StockNumber, newDetails.StockNumber);
        AddIfChanged("Shipping Policy", oldDetails?.ShippingProfileName, newDetails.ShippingProfileName);
        AddIfChanged("Return Policy", oldDetails?.ReturnProfileName, newDetails.ReturnProfileName);
        AddIfChanged("Payment Policy", oldDetails?.PaymentProfileName, newDetails.PaymentProfileName);

        var oldImgs = oldDetails?.ImageUrls ?? Array.Empty<string>();
        var newImgs = newDetails.ImageUrls ?? Array.Empty<string>();
        if (!oldImgs.SequenceEqual(newImgs, StringComparer.Ordinal))
        {
            diffs.Add(new FieldDiffDto("Photos", $"{oldImgs.Count} image(s)", $"{newImgs.Count} image(s)"));
        }

        var oldFit = oldDetails?.FitmentVehicles?.Count ?? 0;
        var newFit = newDetails.FitmentVehicles?.Count ?? 0;
        if (oldFit != newFit)
        {
            diffs.Add(new FieldDiffDto("Vehicle Fitment", $"{oldFit} vehicle(s)", $"{newFit} vehicle(s)"));
        }

        return diffs;
    }

    private static (IReadOnlyList<FieldDiffDto> Changes, bool HasBefore, string? Summary) ParseHistoryDetail(OperationAction action, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (Array.Empty<FieldDiffDto>(), false, action.ToString());
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var changes = new List<FieldDiffDto>();
            if (root.TryGetProperty("changes", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in chEl.EnumerateArray())
                {
                    var f = item.TryGetProperty("Field", out var f1) ? f1.GetString()
                        : item.TryGetProperty("field", out var f2) ? f2.GetString() : null;
                    var ov = item.TryGetProperty("OldValue", out var o1) ? o1.GetString()
                        : item.TryGetProperty("oldValue", out var o2) ? o2.GetString() : null;
                    var nv = item.TryGetProperty("NewValue", out var n1) ? n1.GetString()
                        : item.TryGetProperty("newValue", out var n2) ? n2.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(f))
                    {
                        changes.Add(new FieldDiffDto(f, ov, nv));
                    }
                }
            }

            var hasBefore = root.TryGetProperty("before", out var befEl) && befEl.ValueKind == JsonValueKind.Object;
            var summary = root.TryGetProperty("summary", out var sumEl) ? sumEl.GetString()
                : root.TryGetProperty("reason", out var rEl) ? $"Reason: {rEl.GetString()}"
                : root.TryGetProperty("source", out var sEl) ? $"Source: {sEl.GetString()}"
                : null;

            return (changes, hasBefore, summary);
        }
        catch
        {
            return (Array.Empty<FieldDiffDto>(), false, null);
        }
    }

    private static ListingRevertSnapshot? TryExtractBeforeSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("before", out var beforeEl) || beforeEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return JsonSerializer.Deserialize<ListingRevertSnapshot>(
                beforeEl.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return null;
        }
    }

    public async Task<ListingDto> DelistListingFromUiAsync(
        Guid tenantId,
        Guid userId,
        Guid listingId,
        string? reason,
        CancellationToken ct)
    {
        await EnforceActionGuardrailsAsync(tenantId, OperationAction.Delist, 1, ct);
        var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "NotAvailable" : reason.Trim();

        var current = await _repo.GetListingAsync(tenantId, listingId, ct)
            ?? throw new RelistWorkflowException("LISTING_NOT_FOUND", "Listing was not found.", 404);

        if (current.Status == ListingStatus.Active)
        {
            var account = await _repo.GetEbayAccountAsync(tenantId, current.EbayAccountId, ct)
                ?? await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
            if (account is null || account.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
            {
                throw new RelistWorkflowException(
                    "EBAY_NOT_CONNECTED",
                    "Your eBay account is disconnected. Reconnect your eBay seller account before delisting active listings.",
                    400);
            }

            {
                var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
                var tokenResult = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
                var delistRes = await _ebay.DelistListingOnEbayAsync(
                    tokenResult.AccessToken,
                    new EbayDelistCommand(current.EbayItemId, current.Sku, effectiveReason, current.ManagementSource),
                    ct);
                if (delistRes.Outcome != EbayRelistOutcomeKind.Succeeded)
                {
                    var status = delistRes.Outcome == EbayRelistOutcomeKind.RateLimited ? 429 : 400;
                    throw new RelistWorkflowException(
                        delistRes.ErrorCode ?? "EBAY_DELIST_FAILED",
                        $"eBay rejected delisting item: {delistRes.SanitizedErrorMessage ?? "Unknown eBay error."}",
                        status);
                }
            }
        }

        var updated = await _repo.DelistListingAsync(tenantId, listingId, userId, effectiveReason, _clock.UtcNow, ct)
            ?? throw new RelistWorkflowException("LISTING_NOT_FOUND", "Listing was not found.", 404);

        if (_notifier is not null)
        {
            await _notifier.NotifyListingChangedAsync(new ListingChangeNotification(
                TenantId: tenantId,
                ActorUserId: userId,
                EventType: ListingChangeEventType.Delisted,
                SubjectTag: "Delisted",
                Title: updated.Title,
                EbayItemId: updated.EbayItemId,
                Sku: updated.Sku,
                Price: updated.Price,
                Currency: updated.Currency,
                Quantity: updated.Quantity,
                Summary: $"Listing ended on eBay. Reason: {effectiveReason}."), ct);
        }

        return (await GetListingsAsync(tenantId, null, updated.EbayItemId, ct)).First();
    }

    /// <summary>
    /// Bulk delists listings from a CSV or Excel upload using ItemID (or SKU fallback) + optional eBay EndReason.
    /// Enforces Kill Switch, DailyDelistCap, partial-success row isolation, and full Operation/Audit tracking.
    /// </summary>
    public async Task<BulkDelistCsvResultDto> BulkDelistByCsvAsync(
        Guid tenantId,
        Guid userId,
        BulkDelistCsvRequest request,
        CancellationToken ct)
    {
        if (request.Rows is null || request.Rows.Count == 0)
        {
            throw new RelistWorkflowException("EMPTY_DELIST_ROWS", "Provide at least one row with an ItemID or SKU to delist.", 400);
        }

        if (request.Rows.Count > 5000)
        {
            throw new RelistWorkflowException("BATCH_TOO_LARGE", "Maximum 5,000 delist rows per CSV batch.", 400);
        }

        var allListings = await _repo.GetListingsAsync(tenantId, null, null, ct);
        var byItemId = allListings
            .Where(l => !string.IsNullOrWhiteSpace(l.EbayItemId))
            .GroupBy(l => l.EbayItemId.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var bySku = allListings
            .Where(l => !string.IsNullOrWhiteSpace(l.Sku))
            .GroupBy(l => l.Sku!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var results = new List<BulkDelistCsvRowResultDto>(request.Rows.Count);
        int delisted = 0, skipped = 0, failed = 0;
        string? pausedReason = null;
        var defaultReason = string.IsNullOrWhiteSpace(request.DefaultReason) ? "NotAvailable" : request.DefaultReason.Trim();

        foreach (var row in request.Rows)
        {
            var now = _clock.UtcNow;
            var itemId = row.ItemId?.Trim();
            var sku = row.Sku?.Trim();
            var reason = string.IsNullOrWhiteSpace(row.Reason) ? defaultReason : row.Reason.Trim();

            if (string.IsNullOrWhiteSpace(itemId) && string.IsNullOrWhiteSpace(sku))
            {
                failed++;
                results.Add(new BulkDelistCsvRowResultDto(row.RowNumber, itemId, sku, "Failed", "Row is missing both ItemID and SKU.", now));
                continue;
            }

            Listing? target = null;
            if (!string.IsNullOrWhiteSpace(itemId)) byItemId.TryGetValue(itemId, out target);
            if (target is null && !string.IsNullOrWhiteSpace(sku)) bySku.TryGetValue(sku, out target);

            if (target is null)
            {
                failed++;
                results.Add(new BulkDelistCsvRowResultDto(
                    row.RowNumber, itemId, sku, "Failed",
                    $"No synced listing found in your workspace matching ItemID '{itemId ?? "—"}' or SKU '{sku ?? "—"}'. Run Sync eBay first.", now));
                continue;
            }

            if (target.Status == ListingStatus.Ended)
            {
                skipped++;
                results.Add(new BulkDelistCsvRowResultDto(
                    row.RowNumber, target.EbayItemId, target.Sku, "Skipped", "Listing is already Ended.", now));
                continue;
            }

            try
            {
                await DelistListingFromUiAsync(tenantId, userId, target.ListingId, reason, ct);
                target.Status = ListingStatus.Ended;
                delisted++;
                results.Add(new BulkDelistCsvRowResultDto(row.RowNumber, target.EbayItemId, target.Sku, "Delisted", null, now));
            }
            catch (RelistWorkflowException ex) when (ex.HttpStatus is 409 or 429)
            {
                failed++;
                pausedReason = ex.Message;
                results.Add(new BulkDelistCsvRowResultDto(row.RowNumber, target.EbayItemId, target.Sku, "Failed", ex.Message, now));
                break;
            }
            catch (Exception ex)
            {
                failed++;
                var msg = ex.InnerException is not null ? $"{ex.Message} | {ex.InnerException.Message}" : ex.Message;
                results.Add(new BulkDelistCsvRowResultDto(row.RowNumber, target.EbayItemId, target.Sku, "Failed", msg, now));
            }
        }

        return new BulkDelistCsvResultDto(request.Rows.Count, delisted, skipped, failed, pausedReason, results);
    }

    private static string? ResolvePolicyId(IReadOnlyList<EbayPolicyItem> policies, string? requestedNameOrId)
    {
        if (policies.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(requestedNameOrId))
        {
            var match = policies.FirstOrDefault(p =>
                string.Equals(p.PolicyId, requestedNameOrId.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Name, requestedNameOrId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match.PolicyId;
        }
        return policies[0].PolicyId;
    }

    public async Task<BulkActionResultDto> BulkUpdatePriceAsync(
        Guid tenantId,
        Guid userId,
        BulkPriceUpdateRequest request,
        CancellationToken ct)
    {
        var distinctIds = request.ListingIds.Distinct().ToList();
        await EnforceActionGuardrailsAsync(tenantId, OperationAction.Revise, distinctIds.Count, ct);

        int succeeded = 0;
        var errors = new List<string>();
        foreach (var id in distinctIds)
        {
            var listing = await _repo.GetListingAsync(tenantId, id, ct);
            if (listing is null || listing.Status != ListingStatus.Active)
            {
                errors.Add($"{id}: listing not active or not found.");
                continue;
            }

            var newPrice = request.Mode switch
            {
                "Percent" => Math.Round(listing.Price * (1m + request.Value / 100m), 2, MidpointRounding.AwayFromZero),
                "FixedDelta" => Math.Round(listing.Price + request.Value, 2, MidpointRounding.AwayFromZero),
                "SetExact" => Math.Round(request.Value, 2, MidpointRounding.AwayFromZero),
                _ => listing.Price
            };

            if (newPrice < 0.01m) newPrice = 0.01m;

            await UpdateListingInternalAsync(
                tenantId,
                userId,
                id,
                new UpdateListingRequest(listing.Title, newPrice, listing.Quantity, listing.Sku),
                ct);
            succeeded++;
        }

        return new BulkActionResultDto(distinctIds.Count, succeeded, errors.Count, errors);
    }

    public async Task<BulkActionResultDto> BulkUpdateStockAsync(
        Guid tenantId,
        Guid userId,
        BulkStockUpdateRequest request,
        CancellationToken ct)
    {
        var distinctIds = request.ListingIds.Distinct().ToList();
        await EnforceActionGuardrailsAsync(tenantId, OperationAction.Revise, distinctIds.Count, ct);

        int succeeded = 0;
        var errors = new List<string>();
        foreach (var id in distinctIds)
        {
            var listing = await _repo.GetListingAsync(tenantId, id, ct);
            if (listing is null || listing.Status != ListingStatus.Active)
            {
                errors.Add($"{id}: listing not active or not found.");
                continue;
            }

            var newQty = request.Mode switch
            {
                "Delta" => Math.Max(0, listing.Quantity + request.Value),
                "SetExact" => Math.Max(0, request.Value),
                _ => listing.Quantity
            };

            await UpdateListingInternalAsync(
                tenantId,
                userId,
                id,
                new UpdateListingRequest(listing.Title, listing.Price, newQty, listing.Sku),
                ct);
            succeeded++;
        }

        return new BulkActionResultDto(distinctIds.Count, succeeded, errors.Count, errors);
    }

    public async Task<BulkActionResultDto> BulkDelistAsync(
        Guid tenantId,
        Guid userId,
        BulkDelistRequest request,
        CancellationToken ct)
    {
        var distinctIds = request.ListingIds.Distinct().ToList();
        await EnforceActionGuardrailsAsync(tenantId, OperationAction.Delist, distinctIds.Count, ct);

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? "NotAvailable" : request.Reason.Trim();
        int succeeded = 0;
        var errors = new List<string>();
        var now = _clock.UtcNow;

        var activeTargets = new List<Listing>(distinctIds.Count);
        foreach (var id in distinctIds)
        {
            var listing = await _repo.GetListingAsync(tenantId, id, ct);
            if (listing is null || listing.Status != ListingStatus.Active)
            {
                errors.Add($"{id}: listing not active or not found.");
                continue;
            }
            activeTargets.Add(listing);
        }

        if (activeTargets.Count == 0)
        {
            return new BulkActionResultDto(distinctIds.Count, 0, errors.Count, errors);
        }

        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        if (account is null || account.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
        {
            throw new RelistWorkflowException("EBAY_NOT_CONNECTED", "Connect an active eBay seller account before delisting listings.", 400);
        }

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var token = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);

        var commands = activeTargets.Select(l => new EbayDelistCommand(
            EbayItemId: l.EbayItemId,
            Sku: l.Sku,
            OfferId: null,
            Reason: reason,
            ManagementSource: l.ManagementSource)).ToList();

        // Execute 10-way concurrent live delist on eBay BEFORE marking Ended in SQL so Sync eBay stays consistent!
        var ebayResults = await _ebay.BulkDelistListingsOnEbayAsync(token.AccessToken, commands, ct);

        foreach (var listing in activeTargets)
        {
            if (ebayResults.TryGetValue(listing.EbayItemId, out var res)
                && res.Outcome == EbayRelistOutcomeKind.Succeeded)
            {
                await _repo.DelistListingAsync(tenantId, listing.ListingId, userId, reason, now, ct);
                succeeded++;
            }
            else
            {
                var errCode = res?.ErrorCode ?? "EBAY_DELIST_FAILED";
                var errMsg = res?.SanitizedErrorMessage ?? errCode;
                await _repo.RecordFailedDelistOperationAsync(
                    tenantId,
                    listing.ListingId,
                    listing.EbayAccountId,
                    userId,
                    listing.Sku,
                    listing.EbayItemId,
                    reason,
                    errCode,
                    errMsg,
                    now,
                    ct);
                errors.Add($"{listing.Sku ?? listing.EbayItemId}: {errMsg}");
            }
        }

        if (_notifier is not null && succeeded > 0)
        {
            await _notifier.NotifyListingChangedAsync(new ListingChangeNotification(
                TenantId: tenantId,
                ActorUserId: userId,
                EventType: ListingChangeEventType.BulkSummary,
                SubjectTag: "Bulk Delisted",
                Title: $"{succeeded} Active Listing(s) Delisted",
                Summary: $"Ended {succeeded} of {distinctIds.Count} selected listing(s) live on eBay (Reason: {reason}). Failed: {errors.Count}."), ct);
        }

        return new BulkActionResultDto(distinctIds.Count, succeeded, errors.Count, errors);
    }

    public async Task<SafetyLimitsDto> GetSafetyLimitsAsync(Guid tenantId, CancellationToken ct)
    {
        var limit = await _repo.GetOrCreateTenantLimitAsync(tenantId, ct);
        var globalPaused = await _repo.IsGlobalPausedAsync(ct);
        var todayUtc = new DateTimeOffset(_clock.UtcNow.UtcDateTime.Date, TimeSpan.Zero);

        var createUsed = await _repo.CountDailyOperationsByActionAsync(tenantId, todayUtc, [OperationAction.Create, OperationAction.BulkUpload], ct);
        var reviseUsed = await _repo.CountDailyOperationsByActionAsync(tenantId, todayUtc, [OperationAction.Revise], ct);
        var relistUsed = await _repo.CountDailyOperationsByActionAsync(tenantId, todayUtc, [OperationAction.Relist], ct);
        var delistUsed = await _repo.CountDailyOperationsByActionAsync(tenantId, todayUtc, [OperationAction.Delist], ct);

        return new SafetyLimitsDto(
            limit.DailyCreateCap,
            limit.DailyReviseCap,
            limit.DailyRelistCap,
            limit.DailyDelistCap,
            createUsed,
            reviseUsed,
            relistUsed,
            delistUsed,
            limit.CsvMaxAgeHours,
            limit.InventoryPolicy,
            limit.TenantPause,
            globalPaused);
    }

    public async Task<SafetyLimitsDto> UpdateSafetyLimitsAsync(
        Guid tenantId,
        Guid userId,
        UpdateSafetyLimitsRequest request,
        CancellationToken ct)
    {
        await _repo.UpdateTenantLimitsAsync(
            tenantId,
            userId,
            request.DailyCreateCap,
            request.DailyReviseCap,
            request.DailyRelistCap,
            request.DailyDelistCap,
            request.CsvMaxAgeHours,
            request.TenantPause,
            _clock.UtcNow,
            ct);
        return await GetSafetyLimitsAsync(tenantId, ct);
    }

    private async Task EnforceActionGuardrailsAsync(Guid tenantId, OperationAction action, int requestedCount, CancellationToken ct)
    {
        if (await _repo.IsGlobalPausedAsync(ct))
        {
            throw new RelistWorkflowException("GLOBAL_PAUSED", "All eBay operations are currently paused globally by system administration.", 409);
        }

        var limit = await _repo.GetOrCreateTenantLimitAsync(tenantId, ct);
        if (limit.TenantPause)
        {
            throw new RelistWorkflowException("TENANT_PAUSED", "Workspace operations are paused by your Emergency Kill Switch in Settings.", 409);
        }

        var todayUtc = new DateTimeOffset(_clock.UtcNow.UtcDateTime.Date, TimeSpan.Zero);
        var (actions, cap, label) = action switch
        {
            OperationAction.Create or OperationAction.BulkUpload => (new[] { OperationAction.Create, OperationAction.BulkUpload }, limit.DailyCreateCap, "Create / Bulk Upload"),
            OperationAction.Revise => (new[] { OperationAction.Revise }, limit.DailyReviseCap, "Edit / Revise"),
            OperationAction.Delist => (new[] { OperationAction.Delist }, limit.DailyDelistCap, "Delist / End"),
            _ => (new[] { OperationAction.Relist }, limit.DailyRelistCap, "Relist")
        };

        var usedToday = await _repo.CountDailyOperationsByActionAsync(tenantId, todayUtc, actions, ct);
        if (usedToday + requestedCount > cap)
        {
            throw new RelistWorkflowException(
                "DAILY_ACTION_CAP_EXCEEDED",
                $"Daily {label} safety cap ({cap}/day) would be exceeded ({usedToday} used + {requestedCount} requested). Adjust your cap in Settings if intentional.",
                429);
        }
    }

    private static ListingDetailsDto? ParseListingDetails(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<ListingDetailsDto>(
                json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return null;
        }
    }

    public async Task<OperationDto> CancelOperationAsync(Guid tenantId, Guid userId, Guid operationId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var cancelled = await _repo.TryCancelOperationAsync(tenantId, operationId, userId, now, ct);
        var op = await _repo.GetOperationAsync(tenantId, operationId, ct)
            ?? throw new RelistWorkflowException("OPERATION_NOT_FOUND", "Operation not found.", 404);

        if (!cancelled)
        {
            throw new RelistWorkflowException(
                "CANNOT_CANCEL_OPERATION",
                $"Operation in '{op.State}' state can no longer be cancelled.",
                409);
        }

        var listing = await _repo.GetListingAsync(tenantId, op.ListingId, ct);
        var events = await _repo.GetOperationEventsAsync(tenantId, op.OperationId, ct);
        return MapOperation(op, listing?.EbayItemId ?? string.Empty, events);
    }

    public async Task<string> ExportAccountCsvAsync(Guid tenantId, CancellationToken ct)
    {
        var listings = await _repo.GetListingsAsync(tenantId, null, null, ct);
        var operations = await _repo.GetOperationsAsync(tenantId, 1, 1000, ct);
        var lineages = await _repo.GetLineagesAsync(tenantId, ct);

        var sb = new StringBuilder();
        sb.AppendLine("RecordType,Id,EbayItemId,SkuOrNewItemId,TitleOrAction,StatusOrState,PriceOrAttempts,Timestamp");

        foreach (var l in listings)
        {
            sb.AppendLine($"Listing,{l.ListingId:N},{EscapeCsv(l.EbayItemId)},{EscapeCsv(l.Sku)},{EscapeCsv(l.Title)},{l.Status},{l.Price:F2},{l.LastSyncedAt:O}");
        }

        foreach (var op in operations)
        {
            sb.AppendLine($"Operation,{op.OperationId:N},{op.ListingId:N},,{op.Action},{op.State},{op.Attempts},{op.UpdatedAt:O}");
        }

        foreach (var lin in lineages)
        {
            sb.AppendLine($"Lineage,{lin.LineageId:N},{EscapeCsv(lin.OriginalItemId)},{EscapeCsv(lin.NewItemId)},Relisted,,{lin.OperationId:N},{lin.CreatedAt:O}");
        }

        return sb.ToString();
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var safe = CsvSafetyValidator.IsPotentialFormula(value) ? "'" + value : value;
        return safe.Contains(',') || safe.Contains('"') || safe.Contains('\n')
            ? $"\"{safe.Replace("\"", "\"\"")}\""
            : safe;
    }

    public async Task<int> DispatchPendingOutboxAsync(int batchSize, CancellationToken ct)
    {
        var messages = await _repo.ClaimUndispatchedOutboxAsync(batchSize, ct);
        foreach (var msg in messages)
        {
            await _queue.EnqueueExecuteOperationAsync(msg.OperationId, ct);
            await _repo.MarkOutboxDispatchedAsync(msg.Id, _clock.UtcNow, ct);
        }

        var dueRetries = await _repo.GetDueRetryOperationIdsAsync(_clock.UtcNow, batchSize, ct);
        foreach (var opId in dueRetries)
        {
            await _queue.EnqueueExecuteOperationAsync(opId, ct);
        }

        return messages.Count + dueRetries.Count;
    }

    private async Task FailOperationAsync(ListingOperation op, string code, string reason, CancellationToken ct)
    {
        op.FailureCode = code;
        op.FailureReason = reason;
        var evt = OperationStateMachine.Transition(op, OperationState.Failed, _clock.UtcNow);
        await _repo.RecordOperationTransitionAsync(op, evt, ct: ct);
    }

    private async Task<EligibilityEvaluationResult> EvaluateListingAsync(
        Guid tenantId,
        Listing listing,
        EbayAccount? account,
        TenantLimit limit,
        InventoryCsvImport? latestCsv,
        bool isGlobalPaused,
        bool isDailyCapReached,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (account is null)
        {
            return new EligibilityEvaluationResult(
                false,
                limit.InventoryPolicy,
                null,
                listing.Quantity,
                new[] { new EligibilityIssue("EBAY_ACCOUNT_MISSING", "No connected eBay account found.") },
                Array.Empty<EligibilityIssue>());
        }

        var hasActiveOp = await _repo.HasActiveOperationForListingAsync(tenantId, listing.ListingId, OperationAction.Relist, ct);

        SkuMapping? mapping = null;
        IReadOnlyList<InventoryCsvRow> csvRows = Array.Empty<InventoryCsvRow>();

        if (limit.InventoryPolicy == InventoryPolicyMode.FailClosedCsv && !string.IsNullOrWhiteSpace(listing.Sku))
        {
            mapping = await _repo.GetSkuMappingAsync(tenantId, listing.Sku, ct);
            if (mapping is not null && latestCsv is not null)
            {
                csvRows = await _repo.GetCsvRowsForSkuAsync(tenantId, latestCsv.ImportId, mapping.InventorySku, ct);
            }
        }

        return RelistEligibilityEvaluator.Evaluate(new EligibilityContext(
            listing,
            account,
            limit.InventoryPolicy,
            latestCsv,
            csvRows,
            mapping,
            limit.CsvMaxAgeHours,
            hasActiveOp,
            isGlobalPaused,
            limit.TenantPause,
            isDailyCapReached,
            now));
    }

    private static string ComputeRequestFingerprint(
        Guid tenantId,
        Guid ebayAccountId,
        Guid listingId,
        int quantity,
        decimal price)
    {
        var input = $"{tenantId:N}|{ebayAccountId:N}|{listingId:N}|{quantity}|{price:F4}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    public static OperationDto MapOperation(
        ListingOperation op,
        string ebayItemId,
        IReadOnlyList<OperationEvent>? events = null) =>
        new(
            op.OperationId,
            op.ListingId,
            op.EbayAccountId,
            ebayItemId,
            op.Action,
            op.State,
            op.Attempts,
            op.NextRetryAt,
            op.ExternalIdsJson,
            op.FailureCode,
            op.FailureReason,
            op.ApprovedAt,
            op.CreatedAt,
            op.UpdatedAt,
            events?.Select(e => new OperationEventDto(e.EventId, e.FromState, e.ToState, e.At, e.DetailJson)).ToList());
}
