using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Relister.Application.Abstractions;
using Relister.Application.Services;
using Relister.Contracts.Dtos;
using Relister.Domain.Enums;

namespace Relister.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/v1/listings")]
public sealed class ListingsController : ControllerBase
{
    private readonly ITenantContext _tenant;
    private readonly RelistWorkflowService _workflow;
    private readonly ListingSyncService _sync;

    public ListingsController(
        ITenantContext tenant,
        RelistWorkflowService workflow,
        ListingSyncService sync)
    {
        _tenant = tenant;
        _workflow = workflow;
        _sync = sync;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ListingDto>>> GetAll(
        [FromQuery] ListingStatus? status = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var items = await _workflow.GetListingsAsync(_tenant.TenantId!.Value, status, search, ct);
        return Ok(items);
    }

    [HttpGet("active")]
    public async Task<ActionResult<IReadOnlyList<ListingDto>>> GetActive(
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var items = await _workflow.GetListingsAsync(_tenant.TenantId!.Value, ListingStatus.Active, search, ct);
        return Ok(items);
    }

    [HttpGet("active/paged")]
    public async Task<ActionResult<PagedListingsResultDto>> GetActivePaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] string? tab = "all",
        [FromQuery] string? search = null,
        [FromQuery] string? sort = "newest",
        CancellationToken ct = default)
    {
        var result = await _workflow.GetListingsPagedAsync(_tenant.TenantId!.Value, ListingStatus.Active, page, pageSize, tab, search, sort, ct);
        return Ok(result);
    }

    [HttpGet("ended")]
    public async Task<ActionResult<IReadOnlyList<ListingDto>>> GetEnded(
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var items = await _workflow.GetListingsAsync(_tenant.TenantId!.Value, ListingStatus.Ended, search, ct);
        return Ok(items);
    }

    [HttpGet("ended/paged")]
    public async Task<ActionResult<PagedListingsResultDto>> GetEndedPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] string? tab = "all",
        [FromQuery] string? search = null,
        [FromQuery] string? sort = "newest",
        CancellationToken ct = default)
    {
        var result = await _workflow.GetListingsPagedAsync(_tenant.TenantId!.Value, ListingStatus.Ended, page, pageSize, tab, search, sort, ct);
        return Ok(result);
    }

    [HttpPost]
    public async Task<ActionResult<ListingDto>> Create(
        [FromBody] CreateListingRequest request,
        [FromServices] IValidator<CreateListingRequest> validator,
        CancellationToken ct = default)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var created = await _workflow.CreateListingFromUiAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, request, ct);
        return CreatedAtAction(nameof(GetById), new { id = created.ListingId }, created);
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<ListingDto>> Update(
        Guid id,
        [FromBody] UpdateListingRequest request,
        [FromServices] IValidator<UpdateListingRequest> validator,
        CancellationToken ct = default)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var updated = await _workflow.UpdateListingFromUiAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, id, request, ct);
        return Ok(updated);
    }

    [HttpGet("{id:guid}/history")]
    public async Task<ActionResult<IReadOnlyList<ListingHistoryEntryDto>>> GetHistory(Guid id, CancellationToken ct = default)
    {
        var history = await _workflow.GetListingHistoryAsync(_tenant.TenantId!.Value, id, ct);
        return Ok(history);
    }

    [HttpPost("{id:guid}/revert/{operationId:guid}")]
    public async Task<ActionResult<ListingDto>> Revert(Guid id, Guid operationId, CancellationToken ct = default)
    {
        var reverted = await _workflow.RevertListingOperationAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, id, operationId, ct);
        return Ok(reverted);
    }

    [HttpPost("{id:guid}/delist")]
    public async Task<ActionResult<ListingDto>> Delist(
        Guid id,
        [FromBody] DelistListingRequest? request = null,
        CancellationToken ct = default)
    {
        var ended = await _workflow.DelistListingFromUiAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, id, request?.Reason, ct);
        return Ok(ended);
    }

    [HttpPost("bulk-price")]
    public async Task<ActionResult<BulkActionResultDto>> BulkPrice(
        [FromBody] BulkPriceUpdateRequest request,
        [FromServices] IValidator<BulkPriceUpdateRequest> validator,
        CancellationToken ct = default)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));

        var result = await _workflow.BulkUpdatePriceAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, request, ct);
        return Ok(result);
    }

    [HttpPost("bulk-stock")]
    public async Task<ActionResult<BulkActionResultDto>> BulkStock(
        [FromBody] BulkStockUpdateRequest request,
        [FromServices] IValidator<BulkStockUpdateRequest> validator,
        CancellationToken ct = default)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));

        var result = await _workflow.BulkUpdateStockAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, request, ct);
        return Ok(result);
    }

    [HttpPost("bulk-delist")]
    public async Task<ActionResult<BulkActionResultDto>> BulkDelist(
        [FromBody] BulkDelistRequest request,
        [FromServices] IValidator<BulkDelistRequest> validator,
        CancellationToken ct = default)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));

        var result = await _workflow.BulkDelistAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, request, ct);
        return Ok(result);
    }

    [HttpPost("bulk-delist-csv")]
    public async Task<ActionResult<BulkDelistCsvResultDto>> BulkDelistCsv(
        [FromBody] BulkDelistCsvRequest request,
        CancellationToken ct = default)
    {
        var result = await _workflow.BulkDelistByCsvAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, request, ct);
        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ListingDto>> GetById(Guid id, CancellationToken ct)
    {
        var items = await _workflow.GetListingsAsync(_tenant.TenantId!.Value, null, null, ct);
        var match = items.FirstOrDefault(x => x.ListingId == id);
        return match is null ? NotFound() : Ok(match);
    }

    [HttpPost("sync")]
    public async Task<ActionResult<object>> Sync(CancellationToken ct)
    {
        var syncedCount = await _sync.SyncPrimaryAccountAsync(_tenant.TenantId!.Value, ct);
        return Ok(new { syncedCount });
    }

    [HttpPost("sync-orders")]
    public async Task<ActionResult<SoldOrderSyncResultDto>> SyncSoldOrders(
        [FromQuery] int lookbackDays = 14,
        CancellationToken ct = default)
    {
        var result = await _sync.SyncSoldOrdersAsync(_tenant.TenantId!.Value, lookbackDays, ct);
        return Ok(result);
    }

    [HttpPost("{id:guid}/relist-preview")]
    public async Task<ActionResult<RelistPreviewResponse>> Preview(Guid id, CancellationToken ct)
    {
        var preview = await _workflow.BuildPreviewAsync(_tenant.TenantId!.Value, id, ct);
        return Ok(preview);
    }

    [HttpPost("{id:guid}/relist-approval")]
    public async Task<ActionResult<OperationDto>> Approve(
        Guid id,
        [FromBody] RelistApprovalRequest request,
        [FromServices] IValidator<RelistApprovalRequest> validator,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var idempotencyKey = Request.Headers["Idempotency-Key"].FirstOrDefault();
        var operation = await _workflow.ApproveRelistAsync(
            _tenant.TenantId!.Value,
            _tenant.UserId!.Value,
            id,
            request,
            idempotencyKey,
            ct);

        return Accepted(operation);
    }
}
