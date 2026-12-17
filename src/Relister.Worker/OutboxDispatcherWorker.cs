using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Relister.Application.Abstractions;
using Relister.Application.Services;

namespace Relister.Worker;

/// <summary>
/// Polls SQL OutboxMessages and dispatches pending relist operations to Hangfire/queue.
/// </summary>
public sealed class OutboxDispatcherWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutboxDispatcherWorker> _logger;

    public OutboxDispatcherWorker(IServiceScopeFactory scopeFactory, ILogger<OutboxDispatcherWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OutboxDispatcherWorker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            var didWork = false;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var workflow = scope.ServiceProvider.GetRequiredService<RelistWorkflowService>();
                var dispatched = await workflow.DispatchPendingOutboxAsync(25, stoppingToken);
                var bulkRows = await workflow.ProcessNextBulkImportChunkAsync(25, stoppingToken);
                if (dispatched > 0 || bulkRows > 0)
                {
                    didWork = true;
                    _logger.LogInformation("Dispatched {Count} outbox op(s) and processed {BulkRows} bulk CSV/Excel row(s).", dispatched, bulkRows);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in OutboxDispatcherWorker loop.");
            }

            await Task.Delay(didWork ? TimeSpan.FromMilliseconds(150) : TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}

/// <summary>
/// Processes validated eBay account deletion webhooks asynchronously and runs
/// periodic listing syncs for active connected seller accounts.
/// </summary>
public sealed class PeriodicSyncAndWebhookWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PeriodicSyncAndWebhookWorker> _logger;
    private DateTimeOffset _lastPeriodicSync = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSoldOrderSync = DateTimeOffset.MinValue;

    public PeriodicSyncAndWebhookWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<PeriodicSyncAndWebhookWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("PeriodicSyncAndWebhookWorker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var repo = scope.ServiceProvider.GetRequiredService<IRelisterRepository>();
                var clock = scope.ServiceProvider.GetRequiredService<IClock>();

                var webhooks = await repo.ClaimUnprocessedWebhookEventsAsync(20, stoppingToken);
                foreach (var evt in webhooks)
                {
                    await repo.ProcessWebhookAccountDeletionAsync(evt.WebhookEventRowId, evt.TenantId, clock.UtcNow, stoppingToken);
                }

                // Every 10 minutes: auto-sync eBay Fulfillment sold orders so Qty=1 used parts mark Sold/Ended immediately (zero overselling)
                if (clock.UtcNow - _lastSoldOrderSync >= TimeSpan.FromMinutes(10))
                {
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
                                    "Auto Sold-Order Sync for TenantId {TenantId}: {Checked} order line(s) checked, {MarkedSold} marked Sold/Ended, {Decremented} decremented.",
                                    tenantId, soldRes.OrdersChecked, soldRes.ListingsMarkedSold, soldRes.ListingsDecremented);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Auto Sold-Order Sync failed for TenantId {TenantId}.", tenantId);
                        }
                    }

                    _lastSoldOrderSync = clock.UtcNow;
                }

                if (clock.UtcNow - _lastPeriodicSync >= TimeSpan.FromMinutes(30))
                {
                    var syncSvc = scope.ServiceProvider.GetRequiredService<ListingSyncService>();
                    var tenantIds = await repo.GetActiveEbayAccountTenantIdsAsync(stoppingToken);
                    foreach (var tenantId in tenantIds)
                    {
                        try
                        {
                            await syncSvc.SyncPrimaryAccountAsync(tenantId, stoppingToken);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Periodic listing sync failed for TenantId {TenantId}.", tenantId);
                        }
                    }

                    _lastPeriodicSync = clock.UtcNow;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in PeriodicSyncAndWebhookWorker loop.");
            }

            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }
}
