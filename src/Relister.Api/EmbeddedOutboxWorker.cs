using Relister.Application.Abstractions;
using Relister.Application.Services;

namespace Relister.Api;

/// <summary>
/// Development convenience background worker that dispatches pending OutboxMessages, bulk CSV/Excel chunks,
/// and periodic 15-minute sold-order syncs inside Relister.Api without needing a separate Relister.Worker terminal.
/// In Production, run Relister.Worker separately.
/// </summary>
public sealed class EmbeddedOutboxWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EmbeddedOutboxWorker> _logger;
    private DateTimeOffset _lastSoldOrderSync = DateTimeOffset.MinValue;

    public EmbeddedOutboxWorker(IServiceScopeFactory scopeFactory, ILogger<EmbeddedOutboxWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Brief startup delay so DB initialization finishes first
        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var didWork = false;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var workflow = scope.ServiceProvider.GetRequiredService<RelistWorkflowService>();
                var dispatched = await workflow.DispatchPendingOutboxAsync(20, stoppingToken);
                var bulkRows = await workflow.ProcessNextBulkImportChunkAsync(25, stoppingToken);
                if (dispatched > 0 || bulkRows > 0)
                {
                    didWork = true;
                    _logger.LogInformation("EmbeddedOutboxWorker executed {Dispatched} outbox op(s) and {BulkRows} bulk CSV/Excel row(s).", dispatched, bulkRows);
                }

                // Every 15 minutes: auto-check sold orders so sold Qty=1 parts automatically mark Ended
                var clock = scope.ServiceProvider.GetRequiredService<IClock>();
                if (clock.UtcNow - _lastSoldOrderSync >= TimeSpan.FromMinutes(15))
                {
                    _lastSoldOrderSync = clock.UtcNow;
                    var repo = scope.ServiceProvider.GetRequiredService<IRelisterRepository>();
                    var syncSvc = scope.ServiceProvider.GetRequiredService<ListingSyncService>();
                    var tenantIds = await repo.GetActiveEbayAccountTenantIdsAsync(stoppingToken);
                    foreach (var tenantId in tenantIds)
                    {
                        try
                        {
                            var soldRes = await syncSvc.SyncSoldOrdersAsync(tenantId, lookbackDays: 3, stoppingToken);
                            if (soldRes.ListingsMarkedSold > 0 || soldRes.ListingsDecremented > 0)
                            {
                                _logger.LogInformation(
                                    "EmbeddedOutboxWorker auto sold-order sync: {MarkedSold} marked Sold/Ended, {Decremented} decremented.",
                                    soldRes.ListingsMarkedSold, soldRes.ListingsDecremented);
                            }
                        }
                        catch
                        {
                            // Non-blocking in Dev if eBay is disconnected or rate-limited
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "EmbeddedOutboxWorker polling error.");
            }

            // When a bulk batch is actively streaming, continue immediately without sleeping 2s between chunks
            await Task.Delay(didWork ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
