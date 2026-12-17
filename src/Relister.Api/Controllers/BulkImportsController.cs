using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Relister.Application.Abstractions;
using Relister.Application.Services;
using Relister.Contracts.Dtos;

namespace Relister.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/v1/bulk-imports")]
public sealed class BulkImportsController : ControllerBase
{
    private readonly ITenantContext _tenant;
    private readonly IRelisterRepository _repo;
    private readonly RelistWorkflowService _workflow;
    private readonly IClock _clock;

    public BulkImportsController(
        ITenantContext tenant,
        IRelisterRepository repo,
        RelistWorkflowService workflow,
        IClock clock)
    {
        _tenant = tenant;
        _repo = repo;
        _workflow = workflow;
        _clock = clock;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<BulkImportBatchSummaryDto>>> List(
        [FromQuery] int limit = 25,
        CancellationToken ct = default)
    {
        var items = await _repo.GetBulkImportBatchesAsync(_tenant.TenantId!.Value, limit, ct);
        return Ok(items);
    }

    [HttpGet("{batchId:guid}")]
    public async Task<ActionResult<BulkImportBatchDetailDto>> GetById(Guid batchId, CancellationToken ct)
    {
        var detail = await _repo.GetBulkImportBatchDetailAsync(_tenant.TenantId!.Value, batchId, ct);
        return detail is null ? NotFound() : Ok(detail);
    }

    [HttpGet("{batchId:guid}/rows")]
    public async Task<ActionResult<PagedResult<BulkImportRowDto>>> GetRowsPaged(
        Guid batchId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100,
        [FromQuery] string? filter = "all",
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var paged = await _repo.GetBulkImportRowsPagedAsync(_tenant.TenantId!.Value, batchId, page, pageSize, filter, search, ct);
        return Ok(paged);
    }

    [HttpPost("{batchId:guid}/push")]
    public async Task<ActionResult<BulkBatchPushResultDto>> PushBatch(Guid batchId, CancellationToken ct)
    {
        var result = await _workflow.PushBulkImportBatchAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, batchId, ct);
        return Ok(result);
    }

    [HttpPost("{batchId:guid}/push-async")]
    public async Task<ActionResult<BulkImportBatchSummaryDto>> PushBatchAsync(Guid batchId, CancellationToken ct)
    {
        var summary = await _workflow.QueueBulkImportBatchPushAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, batchId, retryFailedOnly: false, ct);
        return Accepted(summary);
    }

    [HttpPost("{batchId:guid}/pause")]
    public async Task<ActionResult<BulkImportBatchSummaryDto>> PauseBatch(Guid batchId, CancellationToken ct)
    {
        var summary = await _workflow.PauseBulkImportBatchAsync(_tenant.TenantId!.Value, batchId, ct);
        return Ok(summary);
    }

    [HttpPost("{batchId:guid}/cancel")]
    public async Task<ActionResult<BulkImportBatchSummaryDto>> CancelBatch(Guid batchId, CancellationToken ct)
    {
        var summary = await _workflow.CancelBulkImportBatchAsync(_tenant.TenantId!.Value, batchId, ct);
        return Ok(summary);
    }

    [HttpGet("{batchId:guid}/preflight")]
    public async Task<ActionResult<BulkBatchPreFlightDto>> PreFlight(Guid batchId, CancellationToken ct)
    {
        var pf = await _workflow.GetBulkBatchPreFlightAsync(_tenant.TenantId!.Value, batchId, ct);
        return Ok(pf);
    }

    [HttpPost("{batchId:guid}/submit-feed")]
    public async Task<ActionResult<ProductionFeedSubmitResultDto>> SubmitProductionFeed(Guid batchId, CancellationToken ct)
    {
        var result = await _workflow.SubmitBulkImportViaProductionFeedAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, batchId, ct);
        return Accepted(result);
    }

    [HttpGet("{batchId:guid}/feed-status")]
    public async Task<ActionResult<ProductionFeedStatusResultDto>> GetProductionFeedStatus(
        Guid batchId,
        [FromQuery] string taskIds,
        CancellationToken ct)
    {
        var ids = (taskIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = await _workflow.PollProductionFeedTasksAsync(_tenant.TenantId!.Value, batchId, ids, ct);
        return Ok(result);
    }

    [HttpPost("upload-stream")]
    [RequestSizeLimit(100 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 100 * 1024 * 1024)]
    public async Task<ActionResult<StreamingBulkUploadResultDto>> UploadStream(
        IFormFile file,
        [FromQuery] string mode = "Add",
        CancellationToken ct = default)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "EMPTY_FILE", Detail = "A non-empty CSV file is required." });
        }

        await using var stream = file.OpenReadStream();
        var result = await _workflow.IngestStreamingBulkCsvAsync(
            _tenant.TenantId!.Value,
            _tenant.UserId!.Value,
            file.FileName,
            stream,
            mode,
            ct);
        return Ok(result);
    }

    [HttpPost("{batchId:guid}/resume")]
    public async Task<ActionResult<BulkImportBatchSummaryDto>> ResumeBatch(Guid batchId, CancellationToken ct)
    {
        var summary = await _workflow.QueueBulkImportBatchPushAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, batchId, retryFailedOnly: false, ct);
        return Ok(summary);
    }

    [HttpPost("{batchId:guid}/retry-failed")]
    public async Task<ActionResult<BulkImportBatchSummaryDto>> RetryFailedBatch(Guid batchId, CancellationToken ct)
    {
        var summary = await _workflow.QueueBulkImportBatchPushAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, batchId, retryFailedOnly: true, ct);
        return Accepted(summary);
    }

    [HttpGet("{batchId:guid}/status")]
    public async Task<ActionResult<BulkImportBatchSummaryDto>> GetBatchStatus(Guid batchId, CancellationToken ct)
    {
        var summary = await _repo.GetBulkImportBatchSummaryAsync(_tenant.TenantId!.Value, batchId, ct);
        return summary is null ? NotFound() : Ok(summary);
    }

    [HttpGet("{batchId:guid}/export-failed")]
    public async Task<IActionResult> ExportFailedCsv(Guid batchId, CancellationToken ct)
    {
        var (fileName, csv) = await _workflow.ExportBulkImportFailedCsvAsync(_tenant.TenantId!.Value, batchId, ct);
        return File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", fileName);
    }

    [HttpPost]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public async Task<ActionResult<BulkImportBatchDetailDto>> Create(
        [FromBody] SaveBulkImportBatchRequest request,
        CancellationToken ct)
    {
        if (request.Rows.Count == 0)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "EMPTY_BATCH", Detail = "At least one CSV row is required." });
        }

        var created = await _repo.CreateBulkImportBatchAsync(
            _tenant.TenantId!.Value,
            _tenant.UserId!.Value,
            request,
            _clock.UtcNow,
            ct);
        return CreatedAtAction(nameof(GetById), new { batchId = created.BatchId }, created);
    }

    [HttpPut("{batchId:guid}")]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public async Task<ActionResult<BulkImportBatchDetailDto>> Update(
        Guid batchId,
        [FromBody] SaveBulkImportBatchRequest request,
        CancellationToken ct)
    {
        var updated = await _repo.UpdateBulkImportBatchAsync(
            _tenant.TenantId!.Value,
            _tenant.UserId!.Value,
            batchId,
            request,
            _clock.UtcNow,
            ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpPatch("{batchId:guid}/rows/{rowId:guid}")]
    public async Task<IActionResult> UpdateRowResult(
        Guid batchId,
        Guid rowId,
        [FromBody] UpdateBulkImportRowResultRequest request,
        CancellationToken ct)
    {
        var ok = await _repo.UpdateBulkImportRowResultAsync(
            _tenant.TenantId!.Value,
            batchId,
            rowId,
            request,
            _clock.UtcNow,
            ct);
        return ok ? NoContent() : NotFound();
    }

    [HttpDelete("{batchId:guid}")]
    public async Task<IActionResult> Delete(Guid batchId, CancellationToken ct)
    {
        var ok = await _repo.DeleteBulkImportBatchAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, batchId, _clock.UtcNow, ct);
        return ok ? NoContent() : NotFound();
    }
}
