using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Relister.Application.Abstractions;
using Relister.Application.Services;

namespace Relister.Infrastructure.Queue;

public sealed class HangfireOperationQueue : IOperationQueue
{
    private readonly IBackgroundJobClient _backgroundJobClient;

    public HangfireOperationQueue(IBackgroundJobClient backgroundJobClient)
    {
        _backgroundJobClient = backgroundJobClient;
    }

    public Task EnqueueExecuteOperationAsync(Guid operationId, CancellationToken ct)
    {
        // Pass ONLY opaque OperationId in job payload (v0.4 Section 12.2 / 12.3).
        _backgroundJobClient.Enqueue<RelistWorkflowService>(svc => svc.ExecuteOperationAsync(operationId, CancellationToken.None));
        return Task.CompletedTask;
    }
}

/// <summary>
/// Executes queued relist operations directly inside a fresh DI scope (used by local dev embedded worker
/// and SQLite single-node mode where Hangfire SQL Server storage is not active).
/// </summary>
public sealed class DirectScopeOperationQueue : IOperationQueue
{
    private readonly IServiceScopeFactory _scopeFactory;

    public DirectScopeOperationQueue(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task EnqueueExecuteOperationAsync(Guid operationId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var workflow = scope.ServiceProvider.GetRequiredService<RelistWorkflowService>();
        await workflow.ExecuteOperationAsync(operationId, ct);
    }
}

/// <summary>
/// Lightweight in-memory queue for unit and integration tests.
/// </summary>
public sealed class InMemoryOperationQueue : IOperationQueue
{
    private readonly List<Guid> _enqueued = new();
    public IReadOnlyList<Guid> EnqueuedOperationIds => _enqueued;

    public Task EnqueueExecuteOperationAsync(Guid operationId, CancellationToken ct)
    {
        _enqueued.Add(operationId);
        return Task.CompletedTask;
    }
}

public sealed class HttpTenantContext : ITenantContext
{
    public Guid? TenantId { get; set; }
    public Guid? UserId { get; set; }
    public bool IsAuthenticated => TenantId.HasValue && UserId.HasValue;
}
