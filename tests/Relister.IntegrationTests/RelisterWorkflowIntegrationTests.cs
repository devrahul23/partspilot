using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Relister.Application.Abstractions;
using Relister.Application.Services;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;
using Relister.Infrastructure.Persistence;
using Relister.Infrastructure.Queue;
using Relister.Infrastructure.Security;
using Relister.Integrations.Ebay;

namespace Relister.IntegrationTests;

public sealed class RelisterWorkflowIntegrationTests
{
    private static (RelisterDbContext Db, SqliteConnection Conn, EfRelisterRepository Repo, RelistWorkflowService Workflow, ListingSyncService Sync, MockEbayListingOperations Mock, InMemoryOperationQueue Queue)
        CreateSqliteHarness(Guid tenantId)
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        var options = new DbContextOptionsBuilder<RelisterDbContext>()
            .UseSqlite(conn)
            .Options;

        var tenantCtx = new HttpTenantContext { TenantId = tenantId, UserId = Guid.NewGuid() };
        var db = new RelisterDbContext(options, tenantCtx);
        db.Database.EnsureCreated();

        var key1 = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var vault = new AesGcmTokenVault(Options.Create(new TokenVaultOptions
        {
            CurrentKeyVersion = 1,
            Keys = new Dictionary<int, string> { [1] = key1 }
        }));

        var mock = new MockEbayListingOperations();
        var repo = new EfRelisterRepository(db);
        var queue = new InMemoryOperationQueue();
        var clock = new SystemClock();

        var now = clock.UtcNow;
        db.Tenants.Add(new Tenant { TenantId = tenantId, Name = "Test Tenant", Status = "Active", CreatedAt = now, UpdatedAt = now });
        var secret = vault.Protect("mock-refresh-token");
        db.EbayAccounts.Add(new EbayAccount
        {
            EbayAccountId = Guid.NewGuid(),
            TenantId = tenantId,
            EbayUserId = "test-seller",
            EncryptedRefreshToken = secret.Ciphertext,
            KeyVersion = secret.KeyVersion,
            Scopes = "sell.inventory",
            Status = EbayAccountStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.SaveChanges();

        var workflow = new RelistWorkflowService(repo, mock, vault, queue, clock, NullLogger<RelistWorkflowService>.Instance);
        var sync = new ListingSyncService(repo, mock, vault, clock);
        return (db, conn, repo, workflow, sync, mock, queue);
    }

    [Fact]
    public async Task EndToEnd_ApproveIdempotencyOutboxAndRelist_SucceedsAndRecordsLineage()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, sync, _, queue) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        await sync.SyncPrimaryAccountAsync(tenantId, CancellationToken.None);
        var listings = await workflow.GetListingsAsync(tenantId, ListingStatus.Ended, null, CancellationToken.None);
        var candidate = listings.First(x => x.IsEligible);

        var preview = await workflow.BuildPreviewAsync(tenantId, candidate.ListingId, CancellationToken.None);
        Assert.True(preview.IsEligible);

        var op1 = await workflow.ApproveRelistAsync(
            tenantId, userId, candidate.ListingId,
            new RelistApprovalRequest(preview.PreviewHash),
            "client-click-1",
            CancellationToken.None);

        // Repeat request with same Idempotency-Key returns same operation without duplicating
        var op2 = await workflow.ApproveRelistAsync(
            tenantId, userId, candidate.ListingId,
            new RelistApprovalRequest(preview.PreviewHash),
            "client-click-1",
            CancellationToken.None);

        Assert.Equal(op1.OperationId, op2.OperationId);
        Assert.Equal(OperationState.Queued, op1.State);

        var dispatched = await workflow.DispatchPendingOutboxAsync(10, CancellationToken.None);
        Assert.Equal(1, dispatched);
        Assert.Single(queue.EnqueuedOperationIds);

        await workflow.ExecuteOperationAsync(op1.OperationId, CancellationToken.None);

        // Second execution attempt must be ignored (atomic Queued -> Running guard)
        await workflow.ExecuteOperationAsync(op1.OperationId, CancellationToken.None);

        var finalOp = await db.ListingOperations.IgnoreQueryFilters().FirstAsync(x => x.OperationId == op1.OperationId);
        Assert.Equal(OperationState.Succeeded, finalOp.State);
        Assert.Equal(1, finalOp.Attempts);

        var lineage = await db.ListingLineages.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.OperationId == op1.OperationId);
        Assert.NotNull(lineage);
        Assert.Equal(candidate.EbayItemId, lineage.OriginalItemId);
    }

    [Fact]
    public async Task FailureInjection_TimeoutRoutesToRequiresReconciliation_AndReconcileResolvesSafely()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, sync, mock, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        await sync.SyncPrimaryAccountAsync(tenantId, CancellationToken.None);
        var candidate = (await workflow.GetListingsAsync(tenantId, ListingStatus.Ended, null, CancellationToken.None)).First(x => x.IsEligible);
        var preview = await workflow.BuildPreviewAsync(tenantId, candidate.ListingId, CancellationToken.None);
        var op = await workflow.ApproveRelistAsync(tenantId, userId, candidate.ListingId, new RelistApprovalRequest(preview.PreviewHash), "timeout-key", CancellationToken.None);

        mock.BehaviorMode = MockBehaviorMode.TimeoutOnRelist;
        await workflow.DispatchPendingOutboxAsync(10, CancellationToken.None);
        await workflow.ExecuteOperationAsync(op.OperationId, CancellationToken.None);

        var afterTimeout = await db.ListingOperations.IgnoreQueryFilters().FirstAsync(x => x.OperationId == op.OperationId);
        Assert.Equal(OperationState.RequiresReconciliation, afterTimeout.State);
        Assert.Equal(1, mock.RelistCallsCount); // Never blindly retried

        // Now confirm eBay actually did NOT execute and approve retry -> creates fresh outbox message & transitions to Queued
        mock.BehaviorMode = MockBehaviorMode.Normal;
        var reconciled = await workflow.ReconcileOperationAsync(tenantId, userId, op.OperationId, approveRetryIfNotExecuted: true, CancellationToken.None);
        Assert.Equal(OperationState.Queued, reconciled.State);

        var pendingOutbox = await db.OutboxMessages.CountAsync(x => x.OperationId == op.OperationId && x.DispatchedAt == null);
        Assert.Equal(1, pendingOutbox);
    }

    [Fact]
    public async Task FailureInjection_AlreadyActiveOnEbay_SkipsDuplicateRelistCall()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, sync, mock, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        await sync.SyncPrimaryAccountAsync(tenantId, CancellationToken.None);
        var candidate = (await workflow.GetListingsAsync(tenantId, ListingStatus.Ended, null, CancellationToken.None)).First(x => x.IsEligible);
        var preview = await workflow.BuildPreviewAsync(tenantId, candidate.ListingId, CancellationToken.None);
        var op = await workflow.ApproveRelistAsync(tenantId, userId, candidate.ListingId, new RelistApprovalRequest(preview.PreviewHash), "already-active-key", CancellationToken.None);

        mock.BehaviorMode = MockBehaviorMode.AlreadyActiveOnEbay;
        await workflow.ExecuteOperationAsync(op.OperationId, CancellationToken.None);

        Assert.Equal(0, mock.RelistCallsCount);
        var finalOp = await db.ListingOperations.IgnoreQueryFilters().FirstAsync(x => x.OperationId == op.OperationId);
        Assert.Equal(OperationState.Succeeded, finalOp.State);
    }

    [Fact]
    public async Task Security_IdorAttempt_TenantACannotAccessTenantBListing()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"relister_idor_{Guid.NewGuid():N}.db");
        try
        {
            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("Database:Provider", "Sqlite");
                    builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbFile}");
                    builder.UseSetting("DevSeed:Email", "benzeen@autoparts.local");
                    builder.UseSetting("DevSeed:Password", "TestOnlySeed#9999!");
                });

            using var client = factory.CreateClient();

            // Seed Tenant A and Tenant B with one listing belonging to Tenant B
            var tenantBId = Guid.NewGuid();
            var listingBId = Guid.NewGuid();
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<RelisterDbContext>();
                await db.Database.EnsureCreatedAsync();

                var now = DateTimeOffset.UtcNow;
                db.Tenants.Add(new Tenant { TenantId = tenantBId, Name = "Tenant B", Status = "Active", CreatedAt = now, UpdatedAt = now });
                var accB = new EbayAccount
                {
                    EbayAccountId = Guid.NewGuid(),
                    TenantId = tenantBId,
                    EbayUserId = "seller-b",
                    EncryptedRefreshToken = "cipher",
                    KeyVersion = 1,
                    Scopes = "sell.inventory",
                    Status = EbayAccountStatus.Active,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.EbayAccounts.Add(accB);
                db.Listings.Add(new Listing
                {
                    ListingId = listingBId,
                    TenantId = tenantBId,
                    EbayAccountId = accB.EbayAccountId,
                    EbayItemId = "999999999",
                    Sku = "B-SKU-1",
                    Title = "Secret Tenant B Part",
                    Price = 99m,
                    Currency = "USD",
                    Quantity = 2,
                    Status = ListingStatus.Ended,
                    Format = ListingFormat.FixedPrice,
                    LastSyncedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now,
                    RowVersion = 1
                });
                await db.SaveChangesAsync();
            }

            // Login as test-seeded Tenant A ("benzeen@autoparts.local")
            var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("benzeen@autoparts.local", "TestOnlySeed#9999!"));
            loginResp.EnsureSuccessStatusCode();
            var login = await loginResp.Content.ReadFromJsonAsync<LoginResponse>();

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);

            var idorGet = await client.GetAsync($"/api/v1/listings/{listingBId}");
            Assert.Equal(HttpStatusCode.NotFound, idorGet.StatusCode);

            var idorPreview = await client.PostAsync($"/api/v1/listings/{listingBId}/relist-preview", null);
            Assert.Equal(HttpStatusCode.NotFound, idorPreview.StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbFile))
            {
                try { File.Delete(dbFile); } catch { /* Windows temp file cleanup */ }
            }
        }
    }

    [Fact]
    public async Task CancelAndRateLimitRetryAndCsvExport_BehaveSafely()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, sync, mock, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        await sync.SyncPrimaryAccountAsync(tenantId, CancellationToken.None);
        var eligible = (await workflow.GetListingsAsync(tenantId, ListingStatus.Ended, null, CancellationToken.None))
            .Where(x => x.IsEligible)
            .ToList();

        // 1. Cancel a queued operation before worker executes it
        var p1 = await workflow.BuildPreviewAsync(tenantId, eligible[0].ListingId, CancellationToken.None);
        var op1 = await workflow.ApproveRelistAsync(tenantId, userId, eligible[0].ListingId, new RelistApprovalRequest(p1.PreviewHash), "cancel-key", CancellationToken.None);
        var cancelled = await workflow.CancelOperationAsync(tenantId, userId, op1.OperationId, CancellationToken.None);
        Assert.Equal(OperationState.Cancelled, cancelled.State);

        await workflow.ExecuteOperationAsync(op1.OperationId, CancellationToken.None);
        Assert.Equal(0, mock.RelistCallsCount);

        // 2. RateLimited 429 schedules NextRetryAt back into Queued instead of permanent failure
        var p2 = await workflow.BuildPreviewAsync(tenantId, eligible[1].ListingId, CancellationToken.None);
        var op2 = await workflow.ApproveRelistAsync(tenantId, userId, eligible[1].ListingId, new RelistApprovalRequest(p2.PreviewHash), "429-key", CancellationToken.None);
        mock.BehaviorMode = MockBehaviorMode.RateLimited429;
        await workflow.ExecuteOperationAsync(op2.OperationId, CancellationToken.None);

        var queuedRetry = await db.ListingOperations.IgnoreQueryFilters().FirstAsync(x => x.OperationId == op2.OperationId);
        Assert.Equal(OperationState.Queued, queuedRetry.State);
        Assert.NotNull(queuedRetry.NextRetryAt);
        Assert.True(queuedRetry.NextRetryAt > DateTimeOffset.UtcNow);

        // 3. Export CSV includes listings and operations cleanly
        var csv = await workflow.ExportAccountCsvAsync(tenantId, CancellationToken.None);
        Assert.Contains("RecordType,Id,EbayItemId", csv);
        Assert.Contains(eligible[0].EbayItemId, csv);
    }

    [Fact]
    public async Task EditListing_RecordsBeforeAfterDiffs_AndOneClickRevertRestoresExactState()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var created = await workflow.CreateListingFromUiAsync(
            tenantId,
            userId,
            new CreateListingRequest(
                Sku: "AP-REV-101",
                Title: "Original Brake Pad Set",
                Subtitle: null,
                CategoryId: "33564",
                ConditionId: "1000",
                ConditionDescription: null,
                Price: 54.99m,
                Currency: "USD",
                Quantity: 12,
                Description: "OEM Ceramic",
                Brand: "Brembo",
                ManufacturerPartNumber: "P28095N",
                OemPartNumber: null,
                InterchangePartNumber: null,
                PlacementOnVehicle: "Front",
                UniversalFitment: false,
                Warranty: "2 Years",
                Prop65Warning: null,
                ImageUrls: ["https://cdn.example.com/pads-1.jpg"],
                WeightLbs: 4.5m,
                PackageLengthIn: 10,
                PackageWidthIn: 7,
                PackageDepthIn: 4,
                DispatchTimeMax: 1,
                ShippingProfileName: "Standard US Ground",
                ReturnProfileName: "30 Day Free Returns",
                PaymentProfileName: "Immediate Pay"),
            CancellationToken.None);

        var edited = await workflow.UpdateListingFromUiAsync(
            tenantId,
            userId,
            created.ListingId,
            new UpdateListingRequest("Accidental Wrong Title", 14.20m, 2, "AP-REV-101"),
            CancellationToken.None);

        Assert.Equal(14.20m, edited.Price);
        Assert.Equal(2, edited.Quantity);

        var history = await workflow.GetListingHistoryAsync(tenantId, created.ListingId, CancellationToken.None);
        var reviseEntry = history.First(h => h.Action == "Revise");
        Assert.True(reviseEntry.CanRevert);
        Assert.Contains(reviseEntry.Changes, c => c.Field == "Price" && c.OldValue == "$54.99" && c.NewValue == "$14.20");
        Assert.Contains(reviseEntry.Changes, c => c.Field == "Quantity" && c.OldValue == "12" && c.NewValue == "2");

        var reverted = await workflow.RevertListingOperationAsync(tenantId, userId, created.ListingId, reviseEntry.OperationId, CancellationToken.None);
        Assert.Equal("Original Brake Pad Set", reverted.Title);
        Assert.Equal(54.99m, reverted.Price);
        Assert.Equal(12, reverted.Quantity);
        Assert.Single(reverted.ImageUrls!);
    }

    [Fact]
    public async Task BulkImportBatch_ServerSidePush_HandlesPartialSuccessAndRespectsDailyCreateCap()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, repo, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        // Set DailyCreateCap = 1 so row #1 pushes and row #2 triggers the circuit breaker!
        await workflow.UpdateSafetyLimitsAsync(tenantId, userId, new UpdateSafetyLimitsRequest(1, 1000, 50, 100, 24, false), CancellationToken.None);

        var colsJson = """
        [
          {"id":"col_0","header":"CustomLabel","normalized":"customlabel","included":true},
          {"id":"col_1","header":"*Title","normalized":"title","included":true},
          {"id":"col_2","header":"*Category","normalized":"category","included":true},
          {"id":"col_3","header":"*StartPrice","normalized":"startprice","included":true},
          {"id":"col_4","header":"*Quantity","normalized":"quantity","included":true},
          {"id":"col_5","header":"PicURL","normalized":"picurl","included":true},
          {"id":"col_6","header":"C:Brand","normalized":"c:brand","included":true}
        ]
        """;

        var batch = await repo.CreateBulkImportBatchAsync(
            tenantId,
            userId,
            new SaveBulkImportBatchRequest(
                FileName: "autoparts-100k-test.csv",
                InfoPreamble: "#INFO,Version=0.0.2",
                ColumnsJson: colsJson,
                Status: "Draft",
                TotalRows: 3,
                ValidRows: 2,
                BlockedRows: 1,
                PushedRows: 0,
                FailedRows: 0,
                Rows:
                [
                    new SaveBulkImportRowInput(null, 2, "AP-CSV-1",
                        """{"col_0":"AP-CSV-1","col_1":"Ceramic Front Pads","col_2":"33564","col_3":"54.99","col_4":"10","col_5":"https://cdn.example.com/1.jpg","col_6":"Brembo"}""",
                        "[]", "[]", "pending", null, null, null, false),
                    new SaveBulkImportRowInput(null, 3, "AP-CSV-2",
                        """{"col_0":"AP-CSV-2","col_1":"Alternator 130A","col_2":"33576","col_3":"142.00","col_4":"4","col_5":"https://cdn.example.com/2.jpg","col_6":"Denso"}""",
                        "[]", "[]", "pending", null, null, null, false),
                    new SaveBulkImportRowInput(null, 4, "AP-CSV-BAD",
                        """{"col_0":"AP-CSV-BAD","col_1":"Blocked Pre-Push Row","col_2":"33567","col_3":"0","col_4":"0","col_5":"http://bad","col_6":""}""",
                        "[]", """["StartPrice must be > 0"]""", "pending", null, null, null, false)
                ]),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var pushResult = await workflow.PushBulkImportBatchAsync(tenantId, userId, batch.BatchId, CancellationToken.None);
        Assert.Equal("Paused", pushResult.Status);
        Assert.Equal(1, pushResult.Succeeded);
        Assert.Equal(1, pushResult.Failed);
        Assert.NotNull(pushResult.PausedReason);

        var pagedIssues = await repo.GetBulkImportRowsPagedAsync(tenantId, batch.BatchId, 1, 50, "issues", null, CancellationToken.None);
        Assert.Equal(2, pagedIssues.Total);

        var (_, failedCsv) = await workflow.ExportBulkImportFailedCsvAsync(tenantId, batch.BatchId, CancellationToken.None);
        Assert.Contains("IssueStage,ErrorDetails,FailedAt,OriginalLineNumber", failedCsv);
        Assert.Contains("AP-CSV-2", failedCsv);
        Assert.Contains("AP-CSV-BAD", failedCsv);
        Assert.DoesNotContain("AP-CSV-1", failedCsv);
    }

    [Fact]
    public async Task MetadataCacheService_CachesTaxonomyFitmentAndConditionPoliciesInSql()
    {
        var tenantId = Guid.NewGuid();
        var (db, conn, repo, _, _, mock, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var key1 = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var vault = new AesGcmTokenVault(Options.Create(new TokenVaultOptions
        {
            CurrentKeyVersion = 1,
            Keys = new Dictionary<int, string> { [1] = key1 }
        }));

        var cacheService = new EbayMetadataCacheService(repo, mock, vault, new SystemClock(), NullLogger<EbayMetadataCacheService>.Instance);

        var firstFitment = await cacheService.GetFitmentValuesCachedAsync(
            tenantId, "33576", "Make", new Dictionary<string, string> { ["Year"] = "2020" }, cacheTtlHours: 168);
        Assert.Contains("Mercedes-Benz", firstFitment.Values);

        // Verify SQL cache row exists and serves subsequent lookups
        Assert.Equal(1, await db.FitmentCompatibilityCacheEntries.CountAsync());
        var secondFitment = await cacheService.GetFitmentValuesCachedAsync(
            tenantId, "33576", "Make", new Dictionary<string, string> { ["Year"] = "2020" }, cacheTtlHours: 168);
        Assert.Equal(firstFitment.Values, secondFitment.Values);

        var condPolicy = await cacheService.GetCategoryConditionPolicyCachedAsync(tenantId, "EBAY_MOTORS_US", "33576", cacheTtlHours: 24);
        Assert.Contains(condPolicy.AllowedConditions, c => c.ConditionId == "3000");
        Assert.DoesNotContain(condPolicy.AllowedConditions, c => c.ConditionId == "3500");
        Assert.Equal(1, await db.CategoryConditionPolicyCacheEntries.CountAsync());
    }

    [Fact]
    public async Task BulkDelistCsv_DelistsByItemIdAndSku_SkipsEnded_AndIsolatesMissingRows()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var item1 = await workflow.CreateListingFromUiAsync(
            tenantId, userId,
            new CreateListingRequest(
                "BNZ-DEL-1", "2020 Mercedes C300 Alternator OEM", null, "177697", "3000", "Tested used",
                149.99m, "USD", 1, "OEM part", "Mercedes-Benz", "A0009067703", null, null, null, false,
                null, null, ["https://placehold.co/800x800.jpg"], null, null, null, null, 1,
                "Standard US Ground", "30 Day Free Returns", "Immediate Pay"),
            CancellationToken.None);

        var item2 = await workflow.CreateListingFromUiAsync(
            tenantId, userId,
            new CreateListingRequest(
                "BNZ-DEL-2", "2020 BMW 330i Headlight OEM", null, "33710", "3000", "Tested used",
                425.00m, "USD", 1, "OEM part", "BMW", "63118496133", null, null, null, false,
                null, null, ["https://placehold.co/800x800.jpg"], null, null, null, null, 1,
                "Standard US Ground", "30 Day Free Returns", "Immediate Pay"),
            CancellationToken.None);

        // Pre-delist item2 so we verify Skipped handling
        await workflow.DelistListingFromUiAsync(tenantId, userId, item2.ListingId, "NotAvailable", CancellationToken.None);

        var res = await workflow.BulkDelistByCsvAsync(
            tenantId,
            userId,
            new BulkDelistCsvRequest(
                Rows:
                [
                    new BulkDelistCsvRowRequest(2, item1.EbayItemId, null, "LostOrBroken"), // match by ItemID
                    new BulkDelistCsvRowRequest(3, null, "BNZ-DEL-2", "NotAvailable"),      // match by SKU -> already Ended (Skipped)
                    new BulkDelistCsvRowRequest(4, "999999999999", null, "NotAvailable")    // missing -> Failed (isolated)
                ],
                DefaultReason: "NotAvailable"),
            CancellationToken.None);

        Assert.Equal(3, res.Requested);
        Assert.Equal(1, res.Delisted);
        Assert.Equal(1, res.Skipped);
        Assert.Equal(1, res.Failed);
        Assert.Contains(res.Results, r => r.RowNumber == 2 && r.Status == "Delisted");
        Assert.Contains(res.Results, r => r.RowNumber == 3 && r.Status == "Skipped");
        Assert.Contains(res.Results, r => r.RowNumber == 4 && r.Status == "Failed");

        var refreshed1 = await db.Listings.IgnoreQueryFilters().FirstAsync(x => x.ListingId == item1.ListingId);
        Assert.Equal(ListingStatus.Ended, refreshed1.Status);
    }

    [Fact]
    public async Task BulkImportBatch_ForwardsDynamicAspectsBestOfferAndSupportsActionEnd()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, repo, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var colsJson = """
        [
          {"id":"col_0","header":"*Action","normalized":"action","included":true},
          {"id":"col_1","header":"ItemID","normalized":"itemid","included":true},
          {"id":"col_2","header":"CustomLabel","normalized":"customlabel","included":true},
          {"id":"col_3","header":"*Title","normalized":"title","included":true},
          {"id":"col_4","header":"*Category","normalized":"category","included":true},
          {"id":"col_5","header":"*StartPrice","normalized":"startprice","included":true},
          {"id":"col_6","header":"*Quantity","normalized":"quantity","included":true},
          {"id":"col_7","header":"PicURL","normalized":"picurl","included":true},
          {"id":"col_8","header":"C:Brand","normalized":"c:brand","included":true},
          {"id":"col_9","header":"C:Amperage","normalized":"c:amperage","included":true},
          {"id":"col_10","header":"BestOfferEnabled","normalized":"bestofferenabled","included":true},
          {"id":"col_11","header":"Product:UPC","normalized":"product:upc","included":true}
        ]
        """;

        var batch = await repo.CreateBulkImportBatchAsync(
            tenantId,
            userId,
            new SaveBulkImportBatchRequest(
                FileName: "mixed-add-and-end.xlsx",
                InfoPreamble: null,
                ColumnsJson: colsJson,
                Status: "Draft",
                TotalRows: 2,
                ValidRows: 2,
                BlockedRows: 0,
                PushedRows: 0,
                FailedRows: 0,
                Rows:
                [
                    new SaveBulkImportRowInput(null, 2, "BNZ-DYN-1",
                        """{"col_0":"Add","col_1":"","col_2":"BNZ-DYN-1","col_3":"OEM 150A Alternator Used","col_4":"177697","col_5":"149.99","col_6":"1","col_7":"https://placehold.co/800x800.jpg","col_8":"Mercedes-Benz","col_9":"150 A","col_10":"1","col_11":"012345678905"}""",
                        "[]", "[]", "pending", null, null, null, false),
                    new SaveBulkImportRowInput(null, 3, "BNZ-DYN-1",
                        """{"col_0":"End","col_1":"","col_2":"BNZ-DYN-1","col_3":"","col_4":"","col_5":"","col_6":"","col_7":"","col_8":"","col_9":"","col_10":"","col_11":""}""",
                        "[]", "[]", "pending", null, null, null, false)
                ]),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var pushRes = await workflow.PushBulkImportBatchAsync(tenantId, userId, batch.BatchId, CancellationToken.None);
        Assert.Equal(2, pushRes.Succeeded);
        Assert.Equal(0, pushRes.Failed);

        var listing = await db.Listings.IgnoreQueryFilters().FirstAsync(x => x.TenantId == tenantId && x.Sku == "BNZ-DYN-1");
        Assert.Equal(ListingStatus.Ended, listing.Status);

        var snapshot = await db.ListingSnapshots.IgnoreQueryFilters().FirstAsync(x => x.ListingId == listing.ListingId);
        Assert.Contains("150 A", snapshot.SnapshotJson);
        Assert.Contains("012345678905", snapshot.SnapshotJson);
    }

    [Fact]
    public async Task ServerSidePagination_SlicesListingsAndComputesAccurateCounts()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        for (int i = 1; i <= 5; i++)
        {
            await workflow.CreateListingFromUiAsync(
                tenantId,
                userId,
                new CreateListingRequest(
                    Sku: $"BNZ-PG-{i}",
                    Title: $"OEM Auto Part #{i}",
                    Subtitle: null,
                    CategoryId: "177697",
                    ConditionId: "3000",
                    ConditionDescription: "Used",
                    Price: 50m * i,
                    Currency: "USD",
                    Quantity: i <= 2 ? 1 : 10,
                    Description: "Tested part",
                    Brand: "Mercedes-Benz",
                    ManufacturerPartNumber: $"MPN-{i}",
                    OemPartNumber: null,
                    InterchangePartNumber: null,
                    PlacementOnVehicle: null,
                    UniversalFitment: false,
                    Warranty: null,
                    Prop65Warning: null,
                    ImageUrls: ["https://cdn.example.com/p.jpg"],
                    WeightLbs: 5m,
                    PackageLengthIn: 10m,
                    PackageWidthIn: 8m,
                    PackageDepthIn: 6m,
                    DispatchTimeMax: 1,
                    ShippingProfileName: null,
                    ReturnProfileName: null,
                    PaymentProfileName: null,
                    FitmentVehicles: i % 2 == 0 ? [new FitmentEntryDto("2020", "Mercedes-Benz", "C300")] : null),
                CancellationToken.None);
        }

        // Page 1 of 2 (pageSize clamped to min 10, test full slice + sorting + tabs)
        var page1 = await workflow.GetListingsPagedAsync(tenantId, ListingStatus.Active, 1, 10, "all", null, "price_desc", CancellationToken.None);
        Assert.Equal(5, page1.AllCount);
        Assert.Equal(5, page1.TotalCount);
        Assert.Equal(2, page1.FitmentCount);
        Assert.Equal(2, page1.LowStockCount);
        Assert.Equal(250m, page1.Items[0].Price);
        Assert.Equal(50m, page1.Items[^1].Price);

        var fitTab = await workflow.GetListingsPagedAsync(tenantId, ListingStatus.Active, 1, 10, "fitment", null, "price_asc", CancellationToken.None);
        Assert.Equal(2, fitTab.TotalCount);
        Assert.All(fitTab.Items, x => Assert.True(x.HasFitment));

        var searchPage = await workflow.GetListingsPagedAsync(tenantId, ListingStatus.Active, 1, 10, "all", "BNZ-PG-3", "newest", CancellationToken.None);
        Assert.Single(searchPage.Items);
        Assert.Equal("BNZ-PG-3", searchPage.Items[0].Sku);
    }

    [Fact]
    public async Task StreamingBulkCsv_DelistAndRelist_PreFlightsAndExecutesConcurrently()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        // Create 2 Active listings
        var l1 = await workflow.CreateListingFromUiAsync(tenantId, userId, new CreateListingRequest(
            "BNZ-STR-1", "Mercedes Alternator OEM Used", null, "177697", "3000", "Used", 150m, "USD", 1,
            "Desc", "Mercedes-Benz", "MPN1", null, null, null, false, null, null, ["https://cdn.example.com/1.jpg"],
            10m, 10m, 8m, 6m, 1, null, null, null), CancellationToken.None);
        var l2 = await workflow.CreateListingFromUiAsync(tenantId, userId, new CreateListingRequest(
            "BNZ-STR-2", "BMW LED Headlight OEM Used", null, "33710", "3000", "Used", 380m, "USD", 1,
            "Desc", "BMW", "MPN2", null, null, null, false, null, null, ["https://cdn.example.com/2.jpg"],
            12m, 20m, 12m, 10m, 1, null, null, null), CancellationToken.None);

        // 1. Stream a Bulk Delist CSV containing 2 active listings + 1 unknown SKU
        var delistCsv = $"ItemID,CustomLabel,Reason\n{l1.EbayItemId},BNZ-STR-1,NotAvailable\n,BNZ-STR-2,LostOrBroken\n,BNZ-DOES-NOT-EXIST,NotAvailable\n";
        await using var delistStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(delistCsv));
        var delistUpload = await workflow.IngestStreamingBulkCsvAsync(tenantId, userId, "mass-delist.csv", delistStream, "Delist", CancellationToken.None);

        Assert.Equal("Delist", delistUpload.Mode);
        Assert.Equal(3, delistUpload.TotalRows);
        Assert.Equal(2, delistUpload.MatchedListings);
        Assert.Equal(1, delistUpload.NotFoundCount);
        Assert.Equal(1, delistUpload.BlockedRows);

        var delistRun = await workflow.PushBulkImportBatchAsync(tenantId, userId, delistUpload.BatchId, CancellationToken.None);
        Assert.Equal(2, delistRun.Succeeded);
        Assert.Equal(0, delistRun.Failed);

        var ended1 = await db.Listings.IgnoreQueryFilters().FirstAsync(x => x.ListingId == l1.ListingId);
        var ended2 = await db.Listings.IgnoreQueryFilters().FirstAsync(x => x.ListingId == l2.ListingId);
        Assert.Equal(ListingStatus.Ended, ended1.Status);
        Assert.Equal(ListingStatus.Ended, ended2.Status);

        // 2. Stream a Bulk Relist CSV for those 2 ended listings
        var relistCsv = $"ItemID,CustomLabel,StartPrice,Quantity\n{l1.EbayItemId},BNZ-STR-1,159.99,1\n,BNZ-STR-2,399.00,1\n";
        await using var relistStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(relistCsv));
        var relistUpload = await workflow.IngestStreamingBulkCsvAsync(tenantId, userId, "mass-relist.csv", relistStream, "Relist", CancellationToken.None);

        Assert.Equal("Relist", relistUpload.Mode);
        Assert.Equal(2, relistUpload.MatchedListings);
        Assert.Equal(0, relistUpload.BlockedRows);

        var relistRun = await workflow.PushBulkImportBatchAsync(tenantId, userId, relistUpload.BatchId, CancellationToken.None);
        Assert.Equal(2, relistRun.Succeeded);
        Assert.Equal(0, relistRun.Failed);

        var active1 = await db.Listings.IgnoreQueryFilters().FirstAsync(x => x.ListingId == l1.ListingId);
        var active2 = await db.Listings.IgnoreQueryFilters().FirstAsync(x => x.ListingId == l2.ListingId);
        Assert.Equal(ListingStatus.Active, active1.Status);
        Assert.Equal(ListingStatus.Active, active2.Status);
    }

    [Fact]
    public async Task ListingHealthAndBulkPauseReason_ComputesHealthScoreAndPreservesPendingRowsOnCap()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, repo, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        // Create 1 complete listing and 1 listing missing MPN & fitment
        await workflow.CreateListingFromUiAsync(tenantId, userId, new CreateListingRequest(
            "BNZ-HLTH-1", "Complete OEM Alternator", null, "177697", "3000", "Used", 150m, "USD", 1,
            "Desc", "Mercedes-Benz", "A000906010", null, null, null, false, null, null, ["https://cdn.example.com/1.jpg"],
            10m, 10m, 8m, 6m, 1, null, null, null, [new FitmentEntryDto("2020", "Mercedes-Benz", "C300")]), CancellationToken.None);

        await workflow.CreateListingFromUiAsync(tenantId, userId, new CreateListingRequest(
            "BNZ-HLTH-2", "Minimal Part Without Fitment", null, "177697", "3000", "Used", 95m, "USD", 10,
            "Desc", "BMW", null, null, null, null, false, null, null, ["https://cdn.example.com/2.jpg"],
            8m, 10m, 8m, 6m, 1, null, null, null), CancellationToken.None);

        var health = await repo.GetListingHealthAsync(tenantId, CancellationToken.None);
        Assert.Equal(2, health.ActiveCount);
        Assert.Equal(0, health.MissingPhotosCount);
        Assert.Equal(1, health.MissingFitmentCount);
        Assert.Equal(1, health.MissingPartNumbersCount);
        Assert.Equal(1, health.LowStockCount);
        Assert.InRange(health.HealthScore, 50, 95);

        // Set DailyCreateCap = 2 (already 2 used today!) and verify background worker pauses cleanly WITHOUT failing pending rows
        await repo.UpdateTenantLimitsAsync(tenantId, userId, 2, 1000, 50, 100, 24, false, DateTimeOffset.UtcNow, CancellationToken.None);

        var addCsv = "*Action,CustomLabel,*Category,*Title,*ConditionID,*StartPrice,*Quantity,PicURL,C:Brand\nAdd,BNZ-CAP-1,177697,OEM Test Part 1,3000,99.99,1,https://cdn.example.com/p.jpg,BMW\n";
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(addCsv));
        var uploaded = await workflow.IngestStreamingBulkCsvAsync(tenantId, userId, "cap-test.csv", stream, "Add", CancellationToken.None);

        await workflow.QueueBulkImportBatchPushAsync(tenantId, userId, uploaded.BatchId, retryFailedOnly: false, CancellationToken.None);
        await workflow.ProcessNextBulkImportChunkAsync(25, CancellationToken.None);

        var summary = await repo.GetBulkImportBatchSummaryAsync(tenantId, uploaded.BatchId, CancellationToken.None);
        Assert.NotNull(summary);
        Assert.Equal("Paused", summary!.Status);
        Assert.Equal(0, summary.FailedRows);
        Assert.NotNull(summary.PausedReason);
        Assert.Contains("safety cap", summary.PausedReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProductionFxListingFeed_AutoChunksAndSubmitsViaSellFeedApi()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        // Verify FX_LISTING auto-chunker splits accurately under byte/line limits and preserves #INFO + header in every chunk
        var cols = new List<(string Id, string Header, string Normalized)>
        {
            ("col_0", "*Action", "action"),
            ("col_1", "CustomLabel", "customlabel"),
            ("col_2", "*Title", "title")
        };
        var sampleRows = Enumerable.Range(1, 5).Select(i => new BulkImportRowDto(
            Guid.NewGuid(), i + 1, $"BNZ-FD-{i}",
            $$"""{"col_0":"Add","col_1":"BNZ-FD-{{i}}","col_2":"OEM Mercedes Part #{{i}}"}""",
            "[]", "[]", "pending", null, null, null, false)).ToList();

        var chunks = RelistWorkflowService.BuildEbayFxListingFeedChunks(cols, sampleRows, maxBytesPerChunk: 50_000, maxLinesPerChunk: 4);
        Assert.Equal(3, chunks.Count); // 2 header lines + 2 data lines per chunk => 5 rows split across 3 chunks
        Assert.All(chunks, c =>
        {
            Assert.StartsWith("#INFO,Version=0.0.2,Template=fx_category_template_EBAY_US\n", c);
            Assert.Contains("*Action,CustomLabel,*Title\n", c);
        });

        // Verify end-to-end SubmitBulkImportViaProductionFeedAsync + PollProductionFeedTasksAsync
        var addCsv = "*Action,CustomLabel,*Category,*Title,*ConditionID,*StartPrice,*Quantity,PicURL,C:Brand\nAdd,BNZ-FEED-1,177697,OEM Alternator 150A,3000,149.99,1,https://cdn.example.com/1.jpg,Mercedes-Benz\nAdd,BNZ-FEED-2,33710,OEM BMW Headlight,3000,399.99,1,https://cdn.example.com/2.jpg,BMW\n";
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(addCsv));
        var uploaded = await workflow.IngestStreamingBulkCsvAsync(tenantId, userId, "prod-feed.csv", stream, "Add", CancellationToken.None);

        var submitted = await workflow.SubmitBulkImportViaProductionFeedAsync(tenantId, userId, uploaded.BatchId, CancellationToken.None);
        Assert.Equal("FeedSubmitted", submitted.Status);
        Assert.Equal(2, submitted.TotalRowsSubmitted);
        Assert.Equal(1, submitted.FeedChunksSubmitted);
        Assert.Single(submitted.TaskIds);

        var polled = await workflow.PollProductionFeedTasksAsync(tenantId, uploaded.BatchId, submitted.TaskIds, CancellationToken.None);
        Assert.Single(polled.Tasks);
        Assert.Equal("COMPLETED", polled.Tasks[0].Status);
    }

    [Fact]
    public async Task Auth_SelfServeRegister_CreatesIsolatedTenant_AndRejectsDuplicateEmail()
    {
        var tenantId = Guid.NewGuid();
        var (db, conn, _, _, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var jwt = new JwtTokenService(Options.Create(new JwtAuthOptions
        {
            Issuer = "Relister.Api",
            Audience = "Relister.Web",
            SigningKey = "INTEGRATION_TEST_SIGNING_KEY_MIN_32_BYTES_LONG!!"
        }));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:RegistrationEnabled"] = "true",
                ["Auth:InviteCode"] = ""
            })
            .Build();

        var httpTenant = new HttpTenantContext();
        var controller = new Relister.Api.Controllers.AuthController(
            db, jwt, new SystemClock(), httpTenant, config, new FakeHostEnvironment("Production"), new CapturingEmailSender())
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
            }
        };

        var cfgResult = controller.GetRegistrationConfig();
        var cfgOk = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(cfgResult.Result);
        var cfgDto = Assert.IsType<RegistrationConfigDto>(cfgOk.Value);
        Assert.True(cfgDto.RegistrationEnabled);
        Assert.False(cfgDto.InviteCodeRequired);
        Assert.False(cfgDto.IsDevelopment);

        var validator = new Relister.Application.Validators.RegisterRequestValidator();
        var regResult = await controller.Register(
            new RegisterRequest("Apex Salvage Yard", "owner@apexsalvage.com", "StrongPass#2026!"),
            validator,
            CancellationToken.None);

        var created = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(regResult.Result);
        Assert.Equal(201, created.StatusCode);
        var loginResp = Assert.IsType<LoginResponse>(created.Value);
        Assert.Equal("owner@apexsalvage.com", loginResp.Email);
        Assert.Equal("Apex Salvage Yard", loginResp.TenantName);
        Assert.Equal("Owner", loginResp.Role);
        Assert.NotEqual(tenantId, loginResp.TenantId);
        Assert.False(string.IsNullOrWhiteSpace(loginResp.AccessToken));

        // Duplicate email must fail cleanly with 409 Conflict
        var dupResult = await controller.Register(
            new RegisterRequest("Duplicate Yard", "OWNER@apexsalvage.com", "StrongPass#2026!"),
            validator,
            CancellationToken.None);
        var conflict = Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(dupResult.Result);
        Assert.Equal(409, conflict.StatusCode);
    }

    [Fact]
    public async Task Auth_Register_EnforcesInviteCode_WhenConfigured()
    {
        var tenantId = Guid.NewGuid();
        var (db, conn, _, _, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var jwt = new JwtTokenService(Options.Create(new JwtAuthOptions
        {
            Issuer = "Relister.Api",
            Audience = "Relister.Web",
            SigningKey = "INTEGRATION_TEST_SIGNING_KEY_MIN_32_BYTES_LONG!!"
        }));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:RegistrationEnabled"] = "true",
                ["Auth:InviteCode"] = "BENZEEN-BETA-2026"
            })
            .Build();

        var controller = new Relister.Api.Controllers.AuthController(
            db, jwt, new SystemClock(), new HttpTenantContext(), config, new FakeHostEnvironment("Production"), new CapturingEmailSender())
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
            }
        };

        var validator = new Relister.Application.Validators.RegisterRequestValidator();

        // Missing/wrong invite code -> 403 Forbidden
        var badInvite = await controller.Register(
            new RegisterRequest("Locked Yard", "locked@yard.com", "StrongPass#2026!", "WRONG"),
            validator,
            CancellationToken.None);
        var forbidden = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(badInvite.Result);
        Assert.Equal(403, forbidden.StatusCode);

        // Correct invite code -> 201 Created
        var goodInvite = await controller.Register(
            new RegisterRequest("Invited Yard", "invited@yard.com", "StrongPass#2026!", "BENZEEN-BETA-2026"),
            validator,
            CancellationToken.None);
        var created = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(goodInvite.Result);
        Assert.Equal(201, created.StatusCode);
    }

    [Fact]
    public async Task EbayStoreGuard_BlocksDuplicateActiveStoreAcrossTenants_AllowsAfterDisconnect()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var (db, conn, repo, _, _, _, _) = CreateSqliteHarness(tenantA);
        await using var _ = db;
        using var __ = conn;

        var now = DateTimeOffset.UtcNow;
        var accA = new EbayAccount
        {
            EbayAccountId = Guid.NewGuid(),
            TenantId = tenantA,
            EbayUserId = "benzeen_live_store",
            EncryptedRefreshToken = "enc",
            KeyVersion = 1,
            Scopes = "sell.inventory",
            Status = EbayAccountStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        await repo.UpsertEbayAccountAsync(accA, new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantA,
            Action = "Connected",
            EntityType = "EbayAccount",
            EntityId = accA.EbayAccountId.ToString("N"),
            At = now
        }, CancellationToken.None);

        // Same tenant reconnect is allowed (not blocked as "other tenant")
        Assert.Null(await repo.FindActiveEbayAccountInOtherTenantAsync(tenantA, "benzeen_live_store", CancellationToken.None));

        // Different tenant trying to connect the same active eBay store MUST be blocked
        var conflict = await repo.FindActiveEbayAccountInOtherTenantAsync(tenantB, "BENZEEN_LIVE_STORE", CancellationToken.None);
        Assert.NotNull(conflict);
        Assert.Equal(tenantA, conflict!.TenantId);

        // Once Tenant A disconnects, Tenant B is allowed to connect it cleanly
        accA.Status = EbayAccountStatus.Disconnected;
        await repo.UpsertEbayAccountAsync(accA, new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantA,
            Action = "Disconnected",
            EntityType = "EbayAccount",
            EntityId = accA.EbayAccountId.ToString("N"),
            At = now.AddMinutes(1)
        }, CancellationToken.None);

        Assert.Null(await repo.FindActiveEbayAccountInOtherTenantAsync(tenantB, "benzeen_live_store", CancellationToken.None));
    }

    [Fact]
    public async Task AccountTeam_OwnerAddsAndRemovesMember_OperatorForbidden()
    {
        var tenantId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var (db, conn, repo, workflow, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new User
        {
            UserId = ownerId,
            TenantId = tenantId,
            Email = "owner@benzeen.local",
            PasswordHash = PasswordHasher.Hash("OwnerPass#2026!"),
            Role = "Owner",
            EmailVerified = true,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var ownerCtx = new HttpTenantContext { TenantId = tenantId, UserId = ownerId };
        var ownerHttp = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, ownerId.ToString()),
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Owner")
            ], "Test"))
        };
        var ownerController = new Relister.Api.Controllers.AccountController(ownerCtx, db, repo, workflow, new SystemClock())
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = ownerHttp }
        };

        var validator = new Relister.Application.Validators.AddTeamMemberRequestValidator();
        var addRes = await ownerController.AddTeamMember(
            new AddTeamMemberRequest("lister@benzeen.local", "ListerPass#2026!", "Operator"),
            validator,
            CancellationToken.None);
        var created = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(addRes.Result);
        Assert.Equal(201, created.StatusCode);
        var addedMember = Assert.IsType<TeamMemberDto>(created.Value);
        Assert.Equal("lister@benzeen.local", addedMember.Email);
        Assert.Equal("Operator", addedMember.Role);

        // Give the teammate a refresh token to confirm FK-safe removal
        db.RefreshTokens.Add(new RefreshToken
        {
            RefreshTokenId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = addedMember.UserId,
            TokenHash = "tok-hash-" + Guid.NewGuid().ToString("N"),
            ExpiresAt = now.AddDays(7),
            CreatedAt = now
        });
        await db.SaveChangesAsync();

        // Operator cannot add team members -> 403 Forbidden
        var opCtx = new HttpTenantContext { TenantId = tenantId, UserId = addedMember.UserId };
        var opHttp = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, addedMember.UserId.ToString()),
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Operator")
            ], "Test"))
        };
        var opController = new Relister.Api.Controllers.AccountController(opCtx, db, repo, workflow, new SystemClock())
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = opHttp }
        };
        var forbiddenRes = await opController.AddTeamMember(
            new AddTeamMemberRequest("another@benzeen.local", "Pass#2026!", "Operator"),
            validator,
            CancellationToken.None);
        var forbidden = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(forbiddenRes.Result);
        Assert.Equal(403, forbidden.StatusCode);

        // Owner removes teammate cleanly (deletes refresh token + user)
        var removeRes = await ownerController.RemoveTeamMember(addedMember.UserId, CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(removeRes);

        var teamRes = await ownerController.GetTeamMembers(CancellationToken.None);
        var okTeam = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(teamRes.Result);
        var members = Assert.IsAssignableFrom<IReadOnlyList<TeamMemberDto>>(okTeam.Value);
        Assert.Single(members);
        Assert.Equal("owner@benzeen.local", members[0].Email);
    }

    [Fact]
    public async Task Auth_ForgotAndResetPassword_UpdatesHash_RevokesSessions_AndIsSingleUse()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, _, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new User
        {
            UserId = userId,
            TenantId = tenantId,
            Email = "resetme@benzeen.local",
            PasswordHash = PasswordHasher.Hash("OldPass#2026!"),
            Role = "Owner",
            EmailVerified = true,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.RefreshTokens.Add(new RefreshToken
        {
            RefreshTokenId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            TokenHash = "active-session-hash",
            ExpiresAt = now.AddDays(7),
            CreatedAt = now
        });
        await db.SaveChangesAsync();

        var jwt = new JwtTokenService(Options.Create(new JwtAuthOptions
        {
            Issuer = "Relister.Api",
            Audience = "Relister.Web",
            SigningKey = "INTEGRATION_TEST_SIGNING_KEY_MIN_32_BYTES_LONG!!"
        }));
        var config = new ConfigurationBuilder().Build();
        var emailSender = new CapturingEmailSender();
        var controller = new Relister.Api.Controllers.AuthController(
            db, jwt, new SystemClock(), new HttpTenantContext(), config, new FakeHostEnvironment("Development"), emailSender)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
            }
        };

        var forgotRes = await controller.ForgotPassword(
            new ForgotPasswordRequest("resetme@benzeen.local"),
            new Relister.Application.Validators.ForgotPasswordRequestValidator(),
            CancellationToken.None);
        var forgotOk = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(forgotRes.Result);
        var forgotDto = Assert.IsType<ForgotPasswordResponse>(forgotOk.Value);
        Assert.NotNull(forgotDto.DevResetUrl);
        Assert.Single(emailSender.Sent);
        Assert.Contains("Reset your password", emailSender.Sent[0].Subject);

        var token = Uri.UnescapeDataString(forgotDto.DevResetUrl!.Split("token=")[1]);

        var resetRes = await controller.ResetPassword(
            new ResetPasswordRequest(token, "BrandNewPass#2026!"),
            new Relister.Application.Validators.ResetPasswordRequestValidator(),
            CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(resetRes);

        // Old refresh token must be revoked & new password works
        var updatedUser = await db.Users.IgnoreQueryFilters().FirstAsync(x => x.UserId == userId);
        Assert.True(PasswordHasher.Verify("BrandNewPass#2026!", updatedUser.PasswordHash));
        var oldToken = await db.RefreshTokens.FirstAsync(x => x.TokenHash == "active-session-hash");
        Assert.NotNull(oldToken.RevokedAt);

        // Reusing the same reset token must fail cleanly
        var reuseRes = await controller.ResetPassword(
            new ResetPasswordRequest(token, "AnotherPass#2026!"),
            new Relister.Application.Validators.ResetPasswordRequestValidator(),
            CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(reuseRes);
    }

    [Fact]
    public async Task ListingChangeNotifier_SendsEmailsOnCreateEditAndDelist_WithBeforeAfterDiffs()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, repo, _, _, mockEbay, queue) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new User
        {
            UserId = userId,
            TenantId = tenantId,
            Email = "alerts@benzeen.local",
            PasswordHash = PasswordHasher.Hash("OwnerPass#2026!"),
            Role = "Owner",
            EmailVerified = true,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var emailSender = new CapturingEmailSender();
        var notifier = new Relister.Infrastructure.Notifications.WorkspaceEmailNotifier(
            db, emailSender, new SystemClock(), NullLogger<Relister.Infrastructure.Notifications.WorkspaceEmailNotifier>.Instance);

        var vault = new AesGcmTokenVault(Options.Create(new TokenVaultOptions
        {
            CurrentKeyVersion = 1,
            Keys = new Dictionary<int, string> { [1] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()) }
        }));

        var workflow = new RelistWorkflowService(
            repo, mockEbay, vault, queue, new SystemClock(), NullLogger<RelistWorkflowService>.Instance, notifier);

        // 1. Create listing -> sends Create email
        var created = await workflow.CreateListingFromUiAsync(tenantId, userId, new CreateListingRequest(
            "BNZ-MAIL-1", "2020 Mercedes C300 OEM Alternator", null, "177697", "3000", "Used", 150m, "USD", 1,
            "Tested OEM part", "Mercedes-Benz", "A000906010", null, null, null, false, null, null, ["https://cdn.example.com/1.jpg"],
            12m, 10m, 8m, 6m, 1, null, null, null), CancellationToken.None);

        Assert.Single(emailSender.Sent);
        Assert.Contains("Listing Created", emailSender.Sent[0].Subject);
        Assert.Contains("alerts@benzeen.local", emailSender.Sent[0].To);

        // 2. Edit listing price & qty -> sends Edit email with exact field diffs
        await workflow.UpdateListingFromUiAsync(tenantId, userId, created.ListingId, new UpdateListingRequest(
            Title: "2020 Mercedes C300 OEM Alternator",
            Price: 135m,
            Quantity: 3,
            Sku: "BNZ-MAIL-1"), CancellationToken.None);

        Assert.Equal(2, emailSender.Sent.Count);
        Assert.Contains("Listing Updated", emailSender.Sent[1].Subject);
        Assert.Contains("Price", emailSender.Sent[1].TextBody);
        Assert.Contains("135.00", emailSender.Sent[1].TextBody);

        // 3. Delist listing -> sends Delist email
        await workflow.DelistListingFromUiAsync(tenantId, userId, created.ListingId, "SoldLocally", CancellationToken.None);

        Assert.Equal(3, emailSender.Sent.Count);
        Assert.Contains("Listing Delisted", emailSender.Sent[2].Subject);
        Assert.Contains("SoldLocally", emailSender.Sent[2].TextBody);

        // 4. Turn off notifications -> no email sent
        await notifier.UpdateSettingsAsync(tenantId, userId, new UpdateNotificationSettingsRequest(
            EnableListingChangeEmails: false, true, true, true, true, true, "alerts@benzeen.local"), CancellationToken.None);

        await workflow.CreateListingFromUiAsync(tenantId, userId, new CreateListingRequest(
            "BNZ-MAIL-2", "Quiet Part", null, "177697", "3000", "Used", 55m, "USD", 1,
            "Quiet", "BMW", "112233", null, null, null, false, null, null, ["https://cdn.example.com/2.jpg"],
            5m, 8m, 6m, 4m, 1, null, null, null), CancellationToken.None);

        Assert.Equal(3, emailSender.Sent.Count);
    }

    [Fact]
    public async Task Auth_ChangeEmail_UpdatesLoginAndNotificationEmail_AndNotifiesBothAddresses()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var (db, conn, _, _, _, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new User
        {
            UserId = userId,
            TenantId = tenantId,
            Email = "old@benzeen.local",
            PasswordHash = PasswordHasher.Hash("MyPass#2026!"),
            Role = "Owner",
            EmailVerified = true,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.WorkspaceNotificationSettings.Add(new WorkspaceNotificationSetting
        {
            TenantId = tenantId,
            EnableListingChangeEmails = true,
            RecipientEmails = "old@benzeen.local",
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var jwt = new JwtTokenService(Options.Create(new JwtAuthOptions
        {
            Issuer = "Relister.Api",
            Audience = "Relister.Web",
            SigningKey = "INTEGRATION_TEST_SIGNING_KEY_MIN_32_BYTES_LONG!!"
        }));
        var emailSender = new CapturingEmailSender();
        var tenantCtx = new HttpTenantContext { TenantId = tenantId, UserId = userId };
        var controller = new Relister.Api.Controllers.AuthController(
            db, jwt, new SystemClock(), tenantCtx, new ConfigurationBuilder().Build(), new FakeHostEnvironment("Production"), emailSender)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
            }
        };

        var res = await controller.ChangeEmail(
            new ChangeEmailRequest("new@benzeen.local", "MyPass#2026!"),
            new Relister.Application.Validators.ChangeEmailRequestValidator(),
            CancellationToken.None);

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(res.Result);
        var login = Assert.IsType<LoginResponse>(ok.Value);
        Assert.Equal("new@benzeen.local", login.Email);
        Assert.False(string.IsNullOrWhiteSpace(login.AccessToken));

        var notif = await db.WorkspaceNotificationSettings.IgnoreQueryFilters().FirstAsync(x => x.TenantId == tenantId);
        Assert.Equal("new@benzeen.local", notif.RecipientEmails);

        Assert.Single(emailSender.Sent);
        Assert.Contains("old@benzeen.local", emailSender.Sent[0].To);
        Assert.Contains("new@benzeen.local", emailSender.Sent[0].To);
    }

    [Fact]
    public async Task EbayOrders_ParsesFulfillmentJson_AndAggregatesSummaryCorrectly()
    {
        var sampleJson = """
            {
              "orders": [
                {
                  "orderId": "12-10001-20001",
                  "creationDate": "2026-12-15T10:00:00.000Z",
                  "orderFulfillmentStatus": "NOT_STARTED",
                  "orderPaymentStatus": "PAID",
                  "cancelStatus": { "cancelState": "NONE_REQUESTED" },
                  "buyer": { "username": "euro_parts_buyer" },
                  "pricingSummary": { "total": { "value": "199.95", "currency": "USD" } },
                  "fulfillmentStartInstructions": [
                    {
                      "shippingStep": {
                        "shippingServiceCode": "UPSGround",
                        "shipTo": {
                          "fullName": "Alex Rivera",
                          "contactAddress": { "city": "Sacramento", "stateOrProvince": "CA", "postalCode": "95814" }
                        }
                      }
                    }
                  ],
                  "lineItems": [
                    {
                      "lineItemId": "LI-1",
                      "legacyItemId": "110599887766",
                      "sku": "BNZ-ORD-1",
                      "title": "2020 Mercedes C300 OEM Alternator",
                      "quantity": 1,
                      "lineItemFulfillmentStatus": "NOT_STARTED",
                      "lineItemCost": { "value": "199.95", "currency": "USD" },
                      "lineItemFulfillmentInstructions": { "shipByDate": "2026-12-17T07:59:59.000Z" }
                    }
                  ]
                },
                {
                  "orderId": "12-10001-20002",
                  "creationDate": "2026-12-14T08:00:00.000Z",
                  "orderFulfillmentStatus": "NOT_STARTED",
                  "orderPaymentStatus": "FULLY_REFUNDED",
                  "cancelStatus": { "cancelState": "CANCELED" },
                  "buyer": { "username": "cancelled_buyer" },
                  "pricingSummary": { "total": { "value": "50.00", "currency": "USD" } },
                  "lineItems": []
                }
              ]
            }
            """;

        var parsed = Relister.Integrations.Ebay.Clients.EbaySellFulfillmentClient.ParseFullOrdersJson(sampleJson, isProduction: true);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("12-10001-20001", parsed[0].OrderId);
        Assert.Equal("Alex Rivera", parsed[0].ShipToName);
        Assert.Equal("Sacramento, CA, 95814", parsed[0].ShipToLocation);
        Assert.Equal("UPSGround", parsed[0].ShippingService);
        Assert.NotNull(parsed[0].ShipByDate);
        Assert.Single(parsed[0].LineItems);
        Assert.Equal("https://www.ebay.com/itm/110599887766", parsed[0].LineItems[0].EbayItemUrl);

        // End-to-end ListingSyncService summary via MockEbayListingOperations
        var tenantId = Guid.NewGuid();
        var (db, conn, _, _, sync, _, _) = CreateSqliteHarness(tenantId);
        await using var _ = db;
        using var __ = conn;

        var summary = await sync.GetRecentOrdersAsync(tenantId, 30, CancellationToken.None);
        Assert.Equal(2, summary.TotalOrders);
        Assert.Equal(1, summary.NeedsShippingCount);
        Assert.Equal(1, summary.ShippedCount);
        Assert.Equal(0, summary.CancelledCount);
        Assert.Equal(549.99m, summary.TotalRevenue);
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(IReadOnlyList<string> To, string Subject, string HtmlBody, string TextBody)> Sent { get; } = [];
        public bool IsSmtpConfigured => false;
        public string PublicAppUrl => "https://localhost:4200";

        public Task<EmailSendResult> SendAsync(IReadOnlyList<string> toEmails, string subject, string htmlBody, string textBody, CancellationToken ct)
        {
            Sent.Add((toEmails, subject, htmlBody, textBody));
            return Task.FromResult(new EmailSendResult(true, "TestCapture", "Captured"));
        }
    }

    private sealed class FakeHostEnvironment(string envName) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "Relister.Api";
        public string ContentRootPath { get; set; } = string.Empty;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
