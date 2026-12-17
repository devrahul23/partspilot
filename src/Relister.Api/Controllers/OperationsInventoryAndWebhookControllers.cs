using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Relister.Application.Abstractions;
using Relister.Application.Services;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;
using Relister.Infrastructure.Persistence;
using Relister.Infrastructure.Security;
using Relister.Integrations.Ebay;

namespace Relister.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/v1/operations")]
public sealed class OperationsController : ControllerBase
{
    private readonly ITenantContext _tenant;
    private readonly IRelisterRepository _repo;
    private readonly RelistWorkflowService _workflow;

    public OperationsController(
        ITenantContext tenant,
        IRelisterRepository repo,
        RelistWorkflowService workflow)
    {
        _tenant = tenant;
        _repo = repo;
        _workflow = workflow;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<OperationDto>>> GetAll(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, 100);
        var tenantId = _tenant.TenantId!.Value;
        var ops = await _repo.GetOperationsAsync(tenantId, page, pageSize, ct);
        var total = await _repo.CountOperationsAsync(tenantId, ct);

        var items = new List<OperationDto>(ops.Count);
        foreach (var op in ops)
        {
            var listing = await _repo.GetListingAsync(tenantId, op.ListingId, ct);
            items.Add(RelistWorkflowService.MapOperation(op, listing?.EbayItemId ?? string.Empty));
        }

        return Ok(new PagedResult<OperationDto>(items, page, pageSize, total));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<OperationDto>> GetById(Guid id, CancellationToken ct)
    {
        var tenantId = _tenant.TenantId!.Value;
        var op = await _repo.GetOperationAsync(tenantId, id, ct);
        if (op is null) return NotFound();

        var listing = await _repo.GetListingAsync(tenantId, op.ListingId, ct);
        var events = await _repo.GetOperationEventsAsync(tenantId, op.OperationId, ct);
        return Ok(RelistWorkflowService.MapOperation(op, listing?.EbayItemId ?? string.Empty, events));
    }

    [HttpPost("{id:guid}/reconcile")]
    public async Task<ActionResult<OperationDto>> Reconcile(
        Guid id,
        [FromQuery] bool approveRetryIfNotExecuted = false,
        CancellationToken ct = default)
    {
        var result = await _workflow.ReconcileOperationAsync(
            _tenant.TenantId!.Value,
            _tenant.UserId!.Value,
            id,
            approveRetryIfNotExecuted,
            ct);
        return Ok(result);
    }

    [HttpPost("{id:guid}/cancel")]
    public async Task<ActionResult<OperationDto>> Cancel(Guid id, CancellationToken ct = default)
    {
        var result = await _workflow.CancelOperationAsync(
            _tenant.TenantId!.Value,
            _tenant.UserId!.Value,
            id,
            ct);
        return Ok(result);
    }
}

[Authorize]
[ApiController]
[Route("api/v1/inventory")]
public sealed class InventoryController : ControllerBase
{
    private readonly ITenantContext _tenant;
    private readonly IRelisterRepository _repo;
    private readonly InventoryCsvService _csv;
    private readonly IClock _clock;

    public InventoryController(
        ITenantContext tenant,
        IRelisterRepository repo,
        InventoryCsvService csv,
        IClock clock)
    {
        _tenant = tenant;
        _repo = repo;
        _csv = csv;
        _clock = clock;
    }

    [HttpPost("imports")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<ActionResult<InventoryCsvImportDto>> Import(IFormFile file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "EMPTY_FILE", Detail = "A non-empty CSV file is required." });
        }

        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var content = await reader.ReadToEndAsync(ct);

        var result = await _csv.ImportCsvAsync(
            _tenant.TenantId!.Value,
            _tenant.UserId!.Value,
            file.FileName,
            content,
            file.Length,
            ct);

        return Ok(result);
    }

    [HttpGet("imports/latest")]
    public async Task<ActionResult<InventoryCsvImportDto>> Latest(CancellationToken ct)
    {
        var latest = await _repo.GetLatestCsvImportAsync(_tenant.TenantId!.Value, ct);
        if (latest is null) return NoContent();

        return Ok(new InventoryCsvImportDto(latest.ImportId, latest.FileName, latest.ImportedAt, latest.Status, latest.RowCount, latest.ValidationSummary));
    }

    [HttpGet("mappings")]
    public async Task<ActionResult<IReadOnlyList<SkuMappingDto>>> GetMappings(CancellationToken ct)
    {
        var mappings = await _repo.GetSkuMappingsAsync(_tenant.TenantId!.Value, ct);
        return Ok(mappings.Select(m => new SkuMappingDto(m.MappingId, m.EbaySku, m.InventorySku, m.Status, m.UpdatedAt)).ToList());
    }

    [HttpGet("mappings/paged")]
    public async Task<ActionResult<PagedResult<SkuMappingDto>>> GetMappingsPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var paged = await _repo.GetSkuMappingsPagedAsync(_tenant.TenantId!.Value, page, pageSize, search, ct);
        var dtos = paged.Items.Select(m => new SkuMappingDto(m.MappingId, m.EbaySku, m.InventorySku, m.Status, m.UpdatedAt)).ToList();
        return Ok(new PagedResult<SkuMappingDto>(dtos, paged.Page, paged.PageSize, paged.Total));
    }

    [HttpPut("mappings/{id:guid}")]
    public async Task<ActionResult<SkuMappingDto>> UpdateMapping(
        Guid id,
        [FromBody] UpdateSkuMappingRequest request,
        [FromServices] IValidator<UpdateSkuMappingRequest> validator,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var updated = await _repo.UpdateSkuMappingAsync(_tenant.TenantId!.Value, id, request.InventorySku, request.Status, _clock.UtcNow, ct);
        if (updated is null) return NotFound();
        return Ok(new SkuMappingDto(updated.MappingId, updated.EbaySku, updated.InventorySku, updated.Status, updated.UpdatedAt));
    }
}

[ApiController]
[Route("api/v1")]
public sealed class WebhooksAndDashboardController : ControllerBase
{
    private readonly ITenantContext _tenant;
    private readonly RelisterDbContext _db;
    private readonly IRelisterRepository _repo;
    private readonly RelistWorkflowService _workflow;
    private readonly EbayIntegrationOptions _ebayOptions;
    private readonly IClock _clock;

    public WebhooksAndDashboardController(
        ITenantContext tenant,
        RelisterDbContext db,
        IRelisterRepository repo,
        RelistWorkflowService workflow,
        IOptions<EbayIntegrationOptions> ebayOptions,
        IClock clock)
    {
        _tenant = tenant;
        _db = db;
        _repo = repo;
        _workflow = workflow;
        _ebayOptions = ebayOptions.Value;
        _clock = clock;
    }

    [Authorize]
    [HttpGet("dashboard/summary")]
    public async Task<ActionResult<DashboardSummaryDto>> Summary(CancellationToken ct)
    {
        var tenantId = _tenant.TenantId!.Value;
        var todayUtc = new DateTimeOffset(_clock.UtcNow.UtcDateTime.Date, TimeSpan.Zero);
        var rawSummary = await _repo.GetDashboardSummaryAsync(tenantId, todayUtc, ct);
        var ended = await _workflow.GetListingsAsync(tenantId, ListingStatus.Ended, null, ct);
        var eligibleCount = ended.Count(x => x.IsEligible);

        return Ok(rawSummary with
        {
            EligibleCandidatesCount = eligibleCount,
            BlockedCandidatesCount = ended.Count - eligibleCount
        });
    }

    [Authorize]
    [HttpGet("dashboard/health")]
    public async Task<ActionResult<ListingHealthDto>> Health(CancellationToken ct)
    {
        var health = await _repo.GetListingHealthAsync(_tenant.TenantId!.Value, ct);
        return Ok(health);
    }

    /// <summary>
    /// eBay Marketplace Account Deletion challenge verification (GET).
    /// </summary>
    [AllowAnonymous]
    [HttpGet("webhooks/ebay")]
    public ActionResult<AccountDeletionChallengeResponse> EbayChallenge([FromQuery(Name = "challenge_code")] string challengeCode)
    {
        var responseHash = EbayAccountDeletionChallengeHelper.ComputeChallengeResponse(
            challengeCode,
            _ebayOptions.AccountDeletionVerificationToken,
            _ebayOptions.AccountDeletionEndpointUrl);
        return Ok(new AccountDeletionChallengeResponse(responseHash));
    }

    /// <summary>
    /// eBay Marketplace Account Deletion notification receiver (POST).
    /// Persists deduplicated webhook event and acknowledges quickly with 200 OK.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("webhooks/ebay")]
    public async Task<IActionResult> EbayWebhook(CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var payload = await reader.ReadToEndAsync(ct);
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

        var signatureHeader = Request.Headers["X-EBAY-SIGNATURE"].FirstOrDefault();
        var eventId = Request.Headers["X-EBAY-NOTIFICATION-ID"].FirstOrDefault() ?? payloadHash;

        var exists = await _db.WebhookEvents.AnyAsync(x => x.EventId == eventId, ct);
        if (!exists)
        {
            Guid? resolvedTenantId = null;
            var ebayUserId = TryExtractEbayUserId(payload);
            if (!string.IsNullOrWhiteSpace(ebayUserId))
            {
                var acc = await _db.EbayAccounts.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(x => x.EbayUserId == ebayUserId, ct);
                resolvedTenantId = acc?.TenantId;
            }

            _db.WebhookEvents.Add(new WebhookEvent
            {
                WebhookEventRowId = Guid.NewGuid(),
                EventId = eventId,
                TenantId = resolvedTenantId,
                Provider = "eBay",
                Type = "MarketplaceAccountDeletion",
                PayloadHash = payloadHash,
                ReceivedAt = _clock.UtcNow,
                SignatureValid = !string.IsNullOrWhiteSpace(signatureHeader) || _ebayOptions.UseMock
            });
            await _db.SaveChangesAsync(ct);
        }

        return Ok();
    }

    private static string? TryExtractEbayUserId(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("notification", out var notif) &&
                notif.TryGetProperty("data", out var data) &&
                data.TryGetProperty("userId", out var uid))
            {
                return uid.GetString();
            }

            if (doc.RootElement.TryGetProperty("userId", out var topUid))
            {
                return topUid.GetString();
            }
        }
        catch
        {
            // Non-JSON payload ignored; signature/dedup still logged
        }

        return null;
    }

    [Authorize(Roles = "Admin")]
    [HttpPost("admin/pause-tenant")]
    public async Task<IActionResult> SetTenantPause([FromQuery] Guid tenantId, [FromQuery] bool paused, CancellationToken ct = default)
    {
        await _repo.SetTenantPauseAsync(tenantId, paused, _clock.UtcNow, ct);
        return NoContent();
    }

    [Authorize(Roles = "Admin")]
    [HttpPost("admin/global-pause")]
    public async Task<IActionResult> SetGlobalPause([FromQuery] bool paused, [FromQuery] string? reason = null, CancellationToken ct = default)
    {
        var flag = await _db.SystemFlags.FirstOrDefaultAsync(x => x.FlagKey == "GlobalPause", ct);
        if (flag is null)
        {
            _db.SystemFlags.Add(new SystemFlag
            {
                FlagKey = "GlobalPause",
                IsEnabled = paused,
                Reason = reason,
                UpdatedAt = _clock.UtcNow
            });
        }
        else
        {
            flag.IsEnabled = paused;
            flag.Reason = reason;
            flag.UpdatedAt = _clock.UtcNow;
        }

        await _db.SaveChangesAsync(ct);
        return NoContent();
    }
}

[Authorize]
[ApiController]
[Route("api/v1/account")]
public sealed class AccountController : ControllerBase
{
    private readonly ITenantContext _tenant;
    private readonly RelisterDbContext _db;
    private readonly IRelisterRepository _repo;
    private readonly RelistWorkflowService _workflow;
    private readonly IClock _clock;

    public AccountController(
        ITenantContext tenant,
        RelisterDbContext db,
        IRelisterRepository repo,
        RelistWorkflowService workflow,
        IClock clock)
    {
        _tenant = tenant;
        _db = db;
        _repo = repo;
        _workflow = workflow;
        _clock = clock;
    }

    [HttpGet("safety-limits")]
    public async Task<ActionResult<SafetyLimitsDto>> GetSafetyLimits(CancellationToken ct)
    {
        var limits = await _workflow.GetSafetyLimitsAsync(_tenant.TenantId!.Value, ct);
        return Ok(limits);
    }

    [HttpPut("safety-limits")]
    public async Task<ActionResult<SafetyLimitsDto>> UpdateSafetyLimits(
        [FromBody] UpdateSafetyLimitsRequest request,
        [FromServices] IValidator<UpdateSafetyLimitsRequest> validator,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));

        var updated = await _workflow.UpdateSafetyLimitsAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, request, ct);
        return Ok(updated);
    }

    [HttpGet("export")]
    public async Task<IActionResult> Export(CancellationToken ct)
    {
        var csv = await _workflow.ExportAccountCsvAsync(_tenant.TenantId!.Value, ct);
        var bytes = Encoding.UTF8.GetBytes(csv);
        return File(bytes, "text/csv; charset=utf-8", $"relister-export-{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    [HttpGet("team")]
    public async Task<ActionResult<IReadOnlyList<TeamMemberDto>>> GetTeamMembers(CancellationToken ct)
    {
        var tenantId = _tenant.TenantId!.Value;
        var currentUserId = _tenant.UserId!.Value;

        var members = await _db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderBy(x => x.CreatedAt)
            .Select(x => new TeamMemberDto(
                x.UserId,
                x.Email,
                x.Role,
                x.CreatedAt,
                x.UserId == currentUserId))
            .ToListAsync(ct);

        return Ok(members);
    }

    [HttpPost("team")]
    public async Task<ActionResult<TeamMemberDto>> AddTeamMember(
        [FromBody] AddTeamMemberRequest request,
        [FromServices] IValidator<AddTeamMemberRequest> validator,
        CancellationToken ct)
    {
        if (!User.IsInRole("Owner"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Status = 403,
                Title = "OWNER_REQUIRED",
                Detail = "Only a workspace Owner can add team members."
            });
        }

        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var tenantId = _tenant.TenantId!.Value;
        var currentUserId = _tenant.UserId!.Value;
        var normalizedEmail = request.Email.Trim().ToLowerInvariant();

        var exists = await _db.Users.IgnoreQueryFilters()
            .AnyAsync(x => x.Email == normalizedEmail, ct);
        if (exists)
        {
            return Conflict(new ProblemDetails
            {
                Status = 409,
                Title = "EMAIL_ALREADY_EXISTS",
                Detail = "That email is already registered to an account."
            });
        }

        var now = _clock.UtcNow;
        var member = new User
        {
            UserId = Guid.NewGuid(),
            TenantId = tenantId,
            Email = normalizedEmail,
            PasswordHash = PasswordHasher.Hash(request.Password),
            Role = request.Role,
            EmailVerified = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Users.Add(member);
        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = currentUserId,
            Action = "TeamMemberAdded",
            EntityType = "User",
            EntityId = member.UserId.ToString("N"),
            At = now,
            DetailsJson = JsonSerializer.Serialize(new { member.Email, member.Role })
        });

        await _db.SaveChangesAsync(ct);

        return StatusCode(
            StatusCodes.Status201Created,
            new TeamMemberDto(member.UserId, member.Email, member.Role, member.CreatedAt, false));
    }

    [HttpDelete("team/{memberUserId:guid}")]
    public async Task<IActionResult> RemoveTeamMember(Guid memberUserId, CancellationToken ct)
    {
        if (!User.IsInRole("Owner"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Status = 403,
                Title = "OWNER_REQUIRED",
                Detail = "Only a workspace Owner can remove team members."
            });
        }

        var tenantId = _tenant.TenantId!.Value;
        var currentUserId = _tenant.UserId!.Value;

        if (memberUserId == currentUserId)
        {
            return BadRequest(new ProblemDetails
            {
                Status = 400,
                Title = "CANNOT_REMOVE_SELF",
                Detail = "You cannot remove your own account from the team list."
            });
        }

        var target = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.UserId == memberUserId, ct);
        if (target is null)
        {
            return NotFound();
        }

        if (string.Equals(target.Role, "Owner", StringComparison.OrdinalIgnoreCase))
        {
            var ownerCount = await _db.Users.IgnoreQueryFilters()
                .CountAsync(x => x.TenantId == tenantId && x.Role == "Owner", ct);
            if (ownerCount <= 1)
            {
                return BadRequest(new ProblemDetails
                {
                    Status = 400,
                    Title = "LAST_OWNER_REQUIRED",
                    Detail = "A workspace must keep at least one Owner."
                });
            }
        }

        var now = _clock.UtcNow;
        var userTokens = await _db.RefreshTokens
            .Where(x => x.TenantId == tenantId && x.UserId == memberUserId)
            .ToListAsync(ct);
        var resetTokens = await _db.PasswordResetTokens
            .Where(x => x.TenantId == tenantId && x.UserId == memberUserId)
            .ToListAsync(ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        if (userTokens.Count > 0 || resetTokens.Count > 0)
        {
            if (userTokens.Count > 0) _db.RefreshTokens.RemoveRange(userTokens);
            if (resetTokens.Count > 0) _db.PasswordResetTokens.RemoveRange(resetTokens);
            await _db.SaveChangesAsync(ct);
        }

        _db.Users.Remove(target);
        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = currentUserId,
            Action = "TeamMemberRemoved",
            EntityType = "User",
            EntityId = memberUserId.ToString("N"),
            At = now,
            DetailsJson = JsonSerializer.Serialize(new { target.Email, target.Role })
        });

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    [HttpPost("team/{memberUserId:guid}/reset-password")]
    public async Task<IActionResult> ResetTeamMemberPassword(
        Guid memberUserId,
        [FromBody] OwnerResetMemberPasswordRequest request,
        [FromServices] IValidator<OwnerResetMemberPasswordRequest> validator,
        CancellationToken ct)
    {
        if (!User.IsInRole("Owner"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Status = 403,
                Title = "OWNER_REQUIRED",
                Detail = "Only a workspace Owner can reset a team member's password."
            });
        }

        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var tenantId = _tenant.TenantId!.Value;
        var currentUserId = _tenant.UserId!.Value;
        var target = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.UserId == memberUserId, ct);
        if (target is null)
        {
            return NotFound();
        }

        var now = _clock.UtcNow;
        target.PasswordHash = PasswordHasher.Hash(request.NewPassword);
        target.FailedLoginCount = 0;
        target.LockoutEnd = null;
        target.UpdatedAt = now;

        var activeTokens = await _db.RefreshTokens
            .Where(x => x.TenantId == tenantId && x.UserId == memberUserId && x.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var tok in activeTokens)
        {
            tok.RevokedAt = now;
        }

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = currentUserId,
            Action = "TeamMemberPasswordReset",
            EntityType = "User",
            EntityId = memberUserId.ToString("N"),
            At = now,
            DetailsJson = JsonSerializer.Serialize(new { target.Email })
        });

        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpGet("notifications")]
    public async Task<ActionResult<NotificationSettingsDto>> GetNotificationSettings(
        [FromServices] IListingChangeNotifier notifier,
        CancellationToken ct)
    {
        var dto = await notifier.GetSettingsAsync(_tenant.TenantId!.Value, ct);
        return Ok(dto);
    }

    [HttpPut("notifications")]
    public async Task<ActionResult<NotificationSettingsDto>> UpdateNotificationSettings(
        [FromBody] UpdateNotificationSettingsRequest request,
        [FromServices] IListingChangeNotifier notifier,
        CancellationToken ct)
    {
        var dto = await notifier.UpdateSettingsAsync(_tenant.TenantId!.Value, _tenant.UserId!.Value, request, ct);
        return Ok(dto);
    }

    [HttpPost("notifications/test")]
    public async Task<ActionResult<TestEmailResponse>> SendTestNotification(
        [FromServices] IListingChangeNotifier notifier,
        CancellationToken ct)
    {
        var email = User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value
            ?? User.FindFirst("email")?.Value
            ?? string.Empty;
        var res = await notifier.SendTestEmailAsync(_tenant.TenantId!.Value, email, ct);
        return Ok(new TestEmailResponse(res.Sent, res.Mode, res.Message));
    }

    [HttpDelete]
    public async Task<IActionResult> Delete(
        [FromBody] DeleteAccountRequest request,
        [FromServices] IValidator<DeleteAccountRequest> validator,
        CancellationToken ct)
    {
        if (!User.IsInRole("Owner"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Status = 403,
                Title = "OWNER_REQUIRED",
                Detail = "Only a workspace Owner can delete the workspace."
            });
        }

        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var tenantId = _tenant.TenantId!.Value;
        var userId = _tenant.UserId!.Value;
        var user = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.UserId == userId, ct);

        if (user is null || !PasswordHasher.Verify(request.Password, user.PasswordHash))
        {
            return Unauthorized(new ProblemDetails
            {
                Status = 401,
                Title = "REAUTHENTICATION_FAILED",
                Detail = "Password verification is required before deleting your account."
            });
        }

        await _repo.AnonymizeAndDeleteAccountAsync(tenantId, userId, _clock.UtcNow, ct);
        Response.Cookies.Delete("relister_refresh");
        return NoContent();
    }
}
