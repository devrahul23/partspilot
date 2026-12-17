using System.Security.Cryptography;
using System.Text;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;
using Relister.Infrastructure.Persistence;
using Relister.Infrastructure.Queue;
using Relister.Infrastructure.Security;

namespace Relister.Api.Controllers;

[ApiController]
[Route("api/v1/auth")]
public sealed class AuthController : ControllerBase
{
    private const string RefreshCookieName = "relister_refresh";
    private readonly RelisterDbContext _db;
    private readonly JwtTokenService _jwt;
    private readonly IClock _clock;
    private readonly HttpTenantContext _tenantContext;
    private readonly IConfiguration _config;
    private readonly IHostEnvironment _env;
    private readonly IEmailSender _emailSender;

    public AuthController(
        RelisterDbContext db,
        JwtTokenService jwt,
        IClock clock,
        HttpTenantContext tenantContext,
        IConfiguration config,
        IHostEnvironment env,
        IEmailSender emailSender)
    {
        _db = db;
        _jwt = jwt;
        _clock = clock;
        _tenantContext = tenantContext;
        _config = config;
        _env = env;
        _emailSender = emailSender;
    }

    [AllowAnonymous]
    [HttpGet("registration-config")]
    public ActionResult<RegistrationConfigDto> GetRegistrationConfig()
    {
        var enabled = _config.GetValue("Auth:RegistrationEnabled", true);
        var inviteCode = _config["Auth:InviteCode"];
        return Ok(new RegistrationConfigDto(
            RegistrationEnabled: enabled,
            InviteCodeRequired: !string.IsNullOrWhiteSpace(inviteCode),
            IsDevelopment: _env.IsDevelopment()));
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("register")]
    public async Task<ActionResult<LoginResponse>> Register(
        [FromBody] RegisterRequest request,
        [FromServices] IValidator<RegisterRequest> validator,
        CancellationToken ct)
    {
        var registrationEnabled = _config.GetValue("Auth:RegistrationEnabled", true);
        if (!registrationEnabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Status = 403,
                Title = "REGISTRATION_DISABLED",
                Detail = "Self-serve workspace registration is currently closed. Contact your administrator."
            });
        }

        var requiredInvite = _config["Auth:InviteCode"];
        if (!string.IsNullOrWhiteSpace(requiredInvite))
        {
            var provided = request.InviteCode?.Trim() ?? string.Empty;
            var expectedBytes = Encoding.UTF8.GetBytes(requiredInvite.Trim());
            var providedBytes = Encoding.UTF8.GetBytes(provided);
            if (providedBytes.Length != expectedBytes.Length
                || !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
                {
                    Status = 403,
                    Title = "INVALID_INVITE_CODE",
                    Detail = "A valid invite code is required to create a workspace."
                });
            }
        }

        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var normalizedEmail = request.Email.Trim().ToLowerInvariant();
        var workspaceName = request.WorkspaceName.Trim();

        var emailExists = await _db.Users.IgnoreQueryFilters()
            .AnyAsync(x => x.Email == normalizedEmail, ct);
        if (emailExists)
        {
            return Conflict(new ProblemDetails
            {
                Status = 409,
                Title = "EMAIL_ALREADY_EXISTS",
                Detail = "An account with this email already exists. Please sign in instead."
            });
        }

        var now = _clock.UtcNow;
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        // Set tenant context before saving so SQL Server RLS BLOCK PREDICATEs allow inserting the new tenant's rows.
        _tenantContext.TenantId = tenantId;
        _tenantContext.UserId = userId;

        var tenant = new Tenant
        {
            TenantId = tenantId,
            Name = workspaceName,
            Status = "Active",
            CreatedAt = now,
            UpdatedAt = now
        };

        var user = new User
        {
            UserId = userId,
            TenantId = tenantId,
            Email = normalizedEmail,
            PasswordHash = PasswordHasher.Hash(request.Password),
            Role = "Owner",
            EmailVerified = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        var limits = new TenantLimit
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

        var (accessToken, expiresAt) = _jwt.CreateAccessToken(user.UserId, user.TenantId, user.Email, user.Role);
        var (rawRefresh, refreshHash) = JwtTokenService.CreateRefreshToken();

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // Save in strict FK dependency order: Tenant -> User -> TenantLimits / RefreshToken / AuditLog.
        // EF Core doesn't define navigation FKs between these aggregates, so batching them together
        // can violate SQL Server FK_RefreshTokens_Users / TenantLimits -> Tenants ordering.
        _db.Tenants.Add(tenant);
        await _db.SaveChangesAsync(ct);

        _db.Users.Add(user);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            await tx.RollbackAsync(ct);
            return Conflict(new ProblemDetails
            {
                Status = 409,
                Title = "EMAIL_ALREADY_EXISTS",
                Detail = "An account with this email already exists. Please sign in instead."
            });
        }

        _db.TenantLimits.Add(limits);
        _db.RefreshTokens.Add(new RefreshToken
        {
            RefreshTokenId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            TokenHash = refreshHash,
            ExpiresAt = now.AddDays(14),
            CreatedAt = now
        });
        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "WorkspaceRegistered",
            EntityType = "Tenant",
            EntityId = tenantId.ToString("N"),
            At = now
        });

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        AppendRefreshCookie(rawRefresh, now.AddDays(14));
        return StatusCode(
            StatusCodes.Status201Created,
            new LoginResponse(accessToken, expiresAt, user.UserId, user.TenantId, user.Email, user.Role, tenant.Name));
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        var msg = ex.InnerException?.Message ?? ex.Message;
        return msg.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Cannot insert duplicate", StringComparison.OrdinalIgnoreCase);
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    public async Task<ActionResult<LoginResponse>> Login(
        [FromBody] LoginRequest request,
        [FromServices] IValidator<LoginRequest> validator,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }
        var normalizedEmail = request.Email.Trim().ToLowerInvariant();
        var user = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Email == normalizedEmail, ct);

        var now = _clock.UtcNow;
        if (user is null)
        {
            return Unauthorized(new ProblemDetails { Status = 401, Title = "INVALID_CREDENTIALS", Detail = "Invalid email or password." });
        }

        if (user.LockoutEnd.HasValue && user.LockoutEnd > now)
        {
            return StatusCode(429, new ProblemDetails { Status = 429, Title = "ACCOUNT_LOCKED", Detail = "Too many failed login attempts. Try again later." });
        }

        if (!PasswordHasher.Verify(request.Password, user.PasswordHash))
        {
            user.FailedLoginCount += 1;
            if (user.FailedLoginCount >= 5)
            {
                user.LockoutEnd = now.AddMinutes(Math.Min(30, user.FailedLoginCount * 2));
            }
            user.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);

            return Unauthorized(new ProblemDetails { Status = 401, Title = "INVALID_CREDENTIALS", Detail = "Invalid email or password." });
        }

        user.FailedLoginCount = 0;
        user.LockoutEnd = null;
        user.UpdatedAt = now;

        _tenantContext.TenantId = user.TenantId;
        _tenantContext.UserId = user.UserId;

        var tenantName = await _db.Tenants
            .Where(t => t.TenantId == user.TenantId)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(ct);

        var (accessToken, expiresAt) = _jwt.CreateAccessToken(user.UserId, user.TenantId, user.Email, user.Role);
        var (rawRefresh, refreshHash) = JwtTokenService.CreateRefreshToken();

        _db.RefreshTokens.Add(new RefreshToken
        {
            RefreshTokenId = Guid.NewGuid(),
            TenantId = user.TenantId,
            UserId = user.UserId,
            TokenHash = refreshHash,
            ExpiresAt = now.AddDays(14),
            CreatedAt = now
        });

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = user.TenantId,
            UserId = user.UserId,
            Action = "UserLoggedIn",
            EntityType = "User",
            EntityId = user.UserId.ToString("N"),
            At = now
        });

        await _db.SaveChangesAsync(ct);

        AppendRefreshCookie(rawRefresh, now.AddDays(14));
        return Ok(new LoginResponse(accessToken, expiresAt, user.UserId, user.TenantId, user.Email, user.Role, tenantName));
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("refresh")]
    public async Task<ActionResult<LoginResponse>> Refresh([FromServices] IConfiguration config, CancellationToken ct)
    {
        if (!IsAllowedOrigin(config))
        {
            return Forbid();
        }

        if (!Request.Cookies.TryGetValue(RefreshCookieName, out var rawRefresh) || string.IsNullOrWhiteSpace(rawRefresh))
        {
            return Unauthorized();
        }

        var hash = JwtTokenService.HashToken(rawRefresh);
        var token = await _db.RefreshTokens.FirstOrDefaultAsync(x => x.TokenHash == hash, ct);
        var now = _clock.UtcNow;

        if (token is null)
        {
            return Unauthorized();
        }

        // Reuse detection: if a previously revoked refresh token is presented, revoke the entire user token family.
        if (token.RevokedAt.HasValue)
        {
            await _db.RefreshTokens
                .Where(x => x.UserId == token.UserId && x.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
            return Unauthorized(new ProblemDetails { Status = 401, Title = "TOKEN_REUSE_DETECTED", Detail = "Session revoked for security." });
        }

        if (token.ExpiresAt <= now)
        {
            return Unauthorized();
        }

        var user = await _db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.UserId == token.UserId, ct);
        if (user is null)
        {
            return Unauthorized();
        }

        var (newRawRefresh, newHash) = JwtTokenService.CreateRefreshToken();
        var replacementId = Guid.NewGuid();
        token.RevokedAt = now;
        token.ReplacedByTokenId = replacementId;

        _db.RefreshTokens.Add(new RefreshToken
        {
            RefreshTokenId = replacementId,
            TenantId = user.TenantId,
            UserId = user.UserId,
            TokenHash = newHash,
            ExpiresAt = now.AddDays(14),
            CreatedAt = now
        });

        await _db.SaveChangesAsync(ct);

        var tenantName = await _db.Tenants
            .Where(t => t.TenantId == user.TenantId)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(ct);

        var (accessToken, expiresAt) = _jwt.CreateAccessToken(user.UserId, user.TenantId, user.Email, user.Role);
        AppendRefreshCookie(newRawRefresh, now.AddDays(14));
        return Ok(new LoginResponse(accessToken, expiresAt, user.UserId, user.TenantId, user.Email, user.Role, tenantName));
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        if (Request.Cookies.TryGetValue(RefreshCookieName, out var rawRefresh) && !string.IsNullOrWhiteSpace(rawRefresh))
        {
            var hash = JwtTokenService.HashToken(rawRefresh);
            var token = await _db.RefreshTokens.FirstOrDefaultAsync(x => x.TokenHash == hash, ct);
            if (token is not null && !token.RevokedAt.HasValue)
            {
                token.RevokedAt = _clock.UtcNow;
                await _db.SaveChangesAsync(ct);
            }
        }

        Response.Cookies.Delete(RefreshCookieName);
        return NoContent();
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("forgot-password")]
    public async Task<ActionResult<ForgotPasswordResponse>> ForgotPassword(
        [FromBody] ForgotPasswordRequest request,
        [FromServices] IValidator<ForgotPasswordRequest> validator,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        const string genericMessage = "If an account exists for that email, a password reset link has been sent.";
        var normalizedEmail = request.Email.Trim().ToLowerInvariant();
        var user = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Email == normalizedEmail, ct);

        if (user is null)
        {
            return Ok(new ForgotPasswordResponse(genericMessage));
        }

        var now = _clock.UtcNow;
        _tenantContext.TenantId = user.TenantId;
        _tenantContext.UserId = user.UserId;

        var rawToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        var tokenHash = JwtTokenService.HashToken(rawToken);

        // Invalidate any prior unused tokens for this user
        var priorTokens = await _db.PasswordResetTokens
            .Where(x => x.UserId == user.UserId && x.UsedAt == null)
            .ToListAsync(ct);
        foreach (var prior in priorTokens)
        {
            prior.UsedAt = now;
        }

        _db.PasswordResetTokens.Add(new PasswordResetToken
        {
            PasswordResetTokenId = Guid.NewGuid(),
            TenantId = user.TenantId,
            UserId = user.UserId,
            TokenHash = tokenHash,
            ExpiresAt = now.AddMinutes(30),
            CreatedAt = now
        });

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = user.TenantId,
            UserId = user.UserId,
            Action = "PasswordResetRequested",
            EntityType = "User",
            EntityId = user.UserId.ToString("N"),
            At = now
        });

        await _db.SaveChangesAsync(ct);

        var origin = Request.Headers.Origin.FirstOrDefault();
        var appBaseUrl = !string.IsNullOrWhiteSpace(origin) && IsAllowedOrigin(_config)
            ? origin.TrimEnd('/')
            : _emailSender.PublicAppUrl;
        var resetUrl = $"{appBaseUrl}/reset-password?token={Uri.EscapeDataString(rawToken)}";

        var textBody = $"Reset your eBay Manager password:\n\n{resetUrl}\n\nThis link expires in 30 minutes. If you did not request a password reset, you can safely ignore this email.";
        var htmlBody = $"""
            <div style="font-family:Inter,Segoe UI,Arial,sans-serif;max-width:540px;margin:0 auto;color:#0f172a;border:1px solid #e2e8f0;border-radius:10px;padding:24px;">
              <h2 style="margin:0 0 10px;font-size:18px;">Reset your eBay Manager password</h2>
              <p style="margin:0 0 16px;color:#334155;font-size:14px;">Click the button below to choose a new password. This link expires in 30 minutes and can only be used once.</p>
              <a href="{System.Net.WebUtility.HtmlEncode(resetUrl)}" style="display:inline-block;background:#4f46e5;color:#ffffff;text-decoration:none;padding:10px 18px;border-radius:8px;font-weight:600;font-size:14px;">Reset Password</a>
              <p style="margin:16px 0 0;color:#64748b;font-size:12px;">If you didn't request this reset, you can safely ignore this email.</p>
            </div>
            """;

        await _emailSender.SendAsync([user.Email], "[eBay Manager] Reset your password", htmlBody, textBody, ct);

        // Only expose direct reset URL in local Development when SMTP is not configured yet.
        var devResetUrl = _env.IsDevelopment() && !_emailSender.IsSmtpConfigured ? resetUrl : null;
        return Ok(new ForgotPasswordResponse(genericMessage, devResetUrl));
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword(
        [FromBody] ResetPasswordRequest request,
        [FromServices] IValidator<ResetPasswordRequest> validator,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var now = _clock.UtcNow;
        var hash = JwtTokenService.HashToken(request.Token.Trim());
        var resetToken = await _db.PasswordResetTokens
            .FirstOrDefaultAsync(x => x.TokenHash == hash && x.UsedAt == null && x.ExpiresAt > now, ct);

        if (resetToken is null)
        {
            return BadRequest(new ProblemDetails
            {
                Status = 400,
                Title = "INVALID_OR_EXPIRED_TOKEN",
                Detail = "This password reset link is invalid or has expired. Please request a new one."
            });
        }

        var user = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == resetToken.TenantId && x.UserId == resetToken.UserId, ct);
        if (user is null)
        {
            return BadRequest(new ProblemDetails
            {
                Status = 400,
                Title = "INVALID_OR_EXPIRED_TOKEN",
                Detail = "This password reset link is invalid or has expired."
            });
        }

        _tenantContext.TenantId = user.TenantId;
        _tenantContext.UserId = user.UserId;

        user.PasswordHash = PasswordHasher.Hash(request.NewPassword);
        user.FailedLoginCount = 0;
        user.LockoutEnd = null;
        user.UpdatedAt = now;
        resetToken.UsedAt = now;

        // Revoke all active refresh tokens on password reset so stolen sessions are logged out.
        var activeTokens = await _db.RefreshTokens
            .Where(x => x.TenantId == user.TenantId && x.UserId == user.UserId && x.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var tok in activeTokens)
        {
            tok.RevokedAt = now;
        }

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = user.TenantId,
            UserId = user.UserId,
            Action = "PasswordResetCompleted",
            EntityType = "User",
            EntityId = user.UserId.ToString("N"),
            At = now
        });

        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "Your password has been reset. You can now sign in." });
    }

    [Authorize]
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangePasswordRequest request,
        [FromServices] IValidator<ChangePasswordRequest> validator,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var tenantId = _tenantContext.TenantId!.Value;
        var userId = _tenantContext.UserId!.Value;
        var user = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.UserId == userId, ct);

        if (user is null || !PasswordHasher.Verify(request.CurrentPassword, user.PasswordHash))
        {
            return Unauthorized(new ProblemDetails
            {
                Status = 401,
                Title = "INVALID_CURRENT_PASSWORD",
                Detail = "Your current password is incorrect."
            });
        }

        var now = _clock.UtcNow;
        user.PasswordHash = PasswordHasher.Hash(request.NewPassword);
        user.UpdatedAt = now;

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "PasswordChanged",
            EntityType = "User",
            EntityId = userId.ToString("N"),
            At = now
        });

        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "Password updated successfully." });
    }

    [Authorize]
    [HttpPost("change-email")]
    public async Task<ActionResult<LoginResponse>> ChangeEmail(
        [FromBody] ChangeEmailRequest request,
        [FromServices] IValidator<ChangeEmailRequest> validator,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));
        }

        var tenantId = _tenantContext.TenantId!.Value;
        var userId = _tenantContext.UserId!.Value;
        var user = await _db.Users.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.UserId == userId, ct);

        if (user is null || !PasswordHasher.Verify(request.CurrentPassword, user.PasswordHash))
        {
            return Unauthorized(new ProblemDetails
            {
                Status = 401,
                Title = "INVALID_CURRENT_PASSWORD",
                Detail = "Your current password is incorrect."
            });
        }

        var oldEmail = user.Email;
        var newEmail = request.NewEmail.Trim().ToLowerInvariant();
        if (string.Equals(oldEmail, newEmail, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new ProblemDetails
            {
                Status = 400,
                Title = "SAME_EMAIL",
                Detail = "The new email address is the same as your current email."
            });
        }

        var emailTaken = await _db.Users.IgnoreQueryFilters()
            .AnyAsync(x => x.Email == newEmail && x.UserId != userId, ct);
        if (emailTaken)
        {
            return Conflict(new ProblemDetails
            {
                Status = 409,
                Title = "EMAIL_ALREADY_EXISTS",
                Detail = "That email address is already registered to another account."
            });
        }

        var now = _clock.UtcNow;
        user.Email = newEmail;
        user.UpdatedAt = now;

        // If workspace alert recipients explicitly listed the old email, keep it synced to the new email.
        var notif = await _db.WorkspaceNotificationSettings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (notif is not null && !string.IsNullOrWhiteSpace(notif.RecipientEmails))
        {
            var list = notif.RecipientEmails
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => string.Equals(e, oldEmail, StringComparison.OrdinalIgnoreCase) ? newEmail : e)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            notif.RecipientEmails = string.Join(", ", list);
            notif.UpdatedAt = now;
        }

        var tenantName = await _db.Tenants
            .Where(t => t.TenantId == tenantId)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(ct);

        var (accessToken, expiresAt) = _jwt.CreateAccessToken(user.UserId, user.TenantId, user.Email, user.Role);
        var (rawRefresh, refreshHash) = JwtTokenService.CreateRefreshToken();

        _db.RefreshTokens.Add(new RefreshToken
        {
            RefreshTokenId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            TokenHash = refreshHash,
            ExpiresAt = now.AddDays(14),
            CreatedAt = now
        });

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "EmailChanged",
            EntityType = "User",
            EntityId = userId.ToString("N"),
            At = now,
            DetailsJson = System.Text.Json.JsonSerializer.Serialize(new { oldEmail, newEmail })
        });

        await _db.SaveChangesAsync(ct);

        // Notify both old and new email addresses as a security notice
        var noticeText = $"Your eBay Manager sign-in email was changed from {oldEmail} to {newEmail} at {now:yyyy-MM-dd HH:mm:ss} UTC. If you did not make this change, contact your workspace owner immediately.";
        var noticeHtml = $"<div style=\"font-family:Inter,Segoe UI,Arial,sans-serif;max-width:540px;color:#0f172a;\"><h2 style=\"margin:0 0 8px;\">Account Email Updated</h2><p style=\"margin:0;color:#334155;\">Your eBay Manager sign-in email was changed from <strong>{System.Net.WebUtility.HtmlEncode(oldEmail)}</strong> to <strong>{System.Net.WebUtility.HtmlEncode(newEmail)}</strong>.</p></div>";
        await _emailSender.SendAsync([oldEmail, newEmail], "[eBay Manager] Your sign-in email was updated", noticeHtml, noticeText, ct);

        AppendRefreshCookie(rawRefresh, now.AddDays(14));
        return Ok(new LoginResponse(accessToken, expiresAt, user.UserId, user.TenantId, user.Email, user.Role, tenantName));
    }

    private void AppendRefreshCookie(string rawToken, DateTimeOffset expiresAt)
    {
        Response.Cookies.Append(RefreshCookieName, rawToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Expires = expiresAt,
            Path = "/api/v1/auth"
        });
    }

    private bool IsAllowedOrigin(IConfiguration config)
    {
        var origin = Request.Headers.Origin.FirstOrDefault();
        if (string.IsNullOrEmpty(origin))
        {
            return true; // Non-browser / same-origin test clients
        }

        // Automatically permit same-origin requests when the Angular SPA is hosted directly by Relister.Api.
        var requestOrigin = $"{Request.Scheme}://{Request.Host}";
        if (string.Equals(origin, requestOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var allowed = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? ["http://localhost:4200"];
        return allowed.Contains(origin, StringComparer.OrdinalIgnoreCase);
    }
}
