using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Infrastructure.Persistence;

namespace Relister.Infrastructure.Notifications;

public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public bool Enabled { get; set; } = true;
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromEmail { get; set; } = "noreply@ebaymanager.local";
    public string FromName { get; set; } = "eBay Manager";
    public string PublicAppUrl { get; set; } = "https://localhost:4200";
}

/// <summary>
/// Sends transactional emails over TLS SMTP when configured (Gmail Workspace, Resend, SendGrid, Postmark, Brevo).
/// When SmtpHost is not configured (local dev), logs the full email preview to the console so flows can be tested without SMTP.
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    private readonly EmailOptions _options;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(IOptions<EmailOptions> options, ILogger<SmtpEmailSender> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public bool IsSmtpConfigured =>
        _options.Enabled && !string.IsNullOrWhiteSpace(_options.SmtpHost);

    public string PublicAppUrl =>
        string.IsNullOrWhiteSpace(_options.PublicAppUrl)
            ? "https://localhost:4200"
            : _options.PublicAppUrl.TrimEnd('/');

    public async Task<EmailSendResult> SendAsync(
        IReadOnlyList<string> toEmails,
        string subject,
        string htmlBody,
        string textBody,
        CancellationToken ct)
    {
        var recipients = toEmails
            .Where(e => !string.IsNullOrWhiteSpace(e) && e.Contains('@'))
            .Select(e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (recipients.Count == 0)
        {
            return new EmailSendResult(false, "Skipped", "No valid recipient email addresses configured.");
        }

        if (!IsSmtpConfigured)
        {
            _logger.LogInformation(
                "[EMAIL PREVIEW — SMTP not configured]\nTo: {Recipients}\nSubject: {Subject}\n{Body}",
                string.Join(", ", recipients),
                subject,
                textBody);
            return new EmailSendResult(
                true,
                "ConsolePreview",
                $"SMTP is not configured yet — email logged to API terminal for {string.Join(", ", recipients)}.");
        }

        try
        {
            using var message = new MailMessage
            {
                From = new MailAddress(_options.FromEmail, _options.FromName),
                Subject = subject,
                Body = htmlBody,
                IsBodyHtml = true
            };
            foreach (var r in recipients)
            {
                message.To.Add(r);
            }

            if (!string.IsNullOrWhiteSpace(textBody))
            {
                message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(textBody, Encoding.UTF8, "text/plain"));
                message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(htmlBody, Encoding.UTF8, "text/html"));
            }

            using var client = new SmtpClient(_options.SmtpHost, _options.SmtpPort)
            {
                EnableSsl = _options.EnableSsl,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 15_000
            };

            if (!string.IsNullOrWhiteSpace(_options.Username))
            {
                client.Credentials = new NetworkCredential(_options.Username, _options.Password);
            }

            await client.SendMailAsync(message, ct);
            return new EmailSendResult(true, "Smtp", $"Email sent via {_options.SmtpHost} to {string.Join(", ", recipients)}.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SMTP email delivery failed for subject '{Subject}' to {Recipients}.", subject, string.Join(", ", recipients));
            return new EmailSendResult(false, "SmtpError", $"SMTP delivery failed: {ex.Message}");
        }
    }
}

public sealed class WorkspaceEmailNotifier : IListingChangeNotifier
{
    private readonly RelisterDbContext _db;
    private readonly IEmailSender _emailSender;
    private readonly IClock _clock;
    private readonly ILogger<WorkspaceEmailNotifier> _logger;

    public WorkspaceEmailNotifier(
        RelisterDbContext db,
        IEmailSender emailSender,
        IClock clock,
        ILogger<WorkspaceEmailNotifier> logger)
    {
        _db = db;
        _emailSender = emailSender;
        _clock = clock;
        _logger = logger;
    }

    public async Task<NotificationSettingsDto> GetSettingsAsync(Guid tenantId, CancellationToken ct)
    {
        var setting = await _db.WorkspaceNotificationSettings.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);

        if (setting is null)
        {
            var ownerEmails = await GetDefaultOwnerEmailsAsync(tenantId, ct);
            return new NotificationSettingsDto(
                EnableListingChangeEmails: true,
                NotifyOnCreate: true,
                NotifyOnEdit: true,
                NotifyOnDelist: true,
                NotifyOnRelist: true,
                NotifyOnBulkSummary: true,
                RecipientEmails: string.Join(", ", ownerEmails),
                SmtpConfigured: _emailSender.IsSmtpConfigured);
        }

        return new NotificationSettingsDto(
            setting.EnableListingChangeEmails,
            setting.NotifyOnCreate,
            setting.NotifyOnEdit,
            setting.NotifyOnDelist,
            setting.NotifyOnRelist,
            setting.NotifyOnBulkSummary,
            setting.RecipientEmails ?? string.Empty,
            _emailSender.IsSmtpConfigured);
    }

    public async Task<NotificationSettingsDto> UpdateSettingsAsync(
        Guid tenantId,
        Guid userId,
        UpdateNotificationSettingsRequest request,
        CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var cleanedRecipients = string.Join(
            ", ",
            ParseRecipients(request.RecipientEmails));

        var setting = await _db.WorkspaceNotificationSettings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);

        if (setting is null)
        {
            setting = new WorkspaceNotificationSetting
            {
                TenantId = tenantId,
                EnableListingChangeEmails = request.EnableListingChangeEmails,
                NotifyOnCreate = request.NotifyOnCreate,
                NotifyOnEdit = request.NotifyOnEdit,
                NotifyOnDelist = request.NotifyOnDelist,
                NotifyOnRelist = request.NotifyOnRelist,
                NotifyOnBulkSummary = request.NotifyOnBulkSummary,
                RecipientEmails = cleanedRecipients,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.WorkspaceNotificationSettings.Add(setting);
        }
        else
        {
            setting.EnableListingChangeEmails = request.EnableListingChangeEmails;
            setting.NotifyOnCreate = request.NotifyOnCreate;
            setting.NotifyOnEdit = request.NotifyOnEdit;
            setting.NotifyOnDelist = request.NotifyOnDelist;
            setting.NotifyOnRelist = request.NotifyOnRelist;
            setting.NotifyOnBulkSummary = request.NotifyOnBulkSummary;
            setting.RecipientEmails = cleanedRecipients;
            setting.UpdatedAt = now;
        }

        _db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            Action = "NotificationSettingsUpdated",
            EntityType = "WorkspaceNotificationSetting",
            EntityId = tenantId.ToString("N"),
            At = now,
            DetailsJson = JsonSerializer.Serialize(new
            {
                setting.EnableListingChangeEmails,
                setting.RecipientEmails
            })
        });

        await _db.SaveChangesAsync(ct);

        return new NotificationSettingsDto(
            setting.EnableListingChangeEmails,
            setting.NotifyOnCreate,
            setting.NotifyOnEdit,
            setting.NotifyOnDelist,
            setting.NotifyOnRelist,
            setting.NotifyOnBulkSummary,
            setting.RecipientEmails ?? string.Empty,
            _emailSender.IsSmtpConfigured);
    }

    public async Task<EmailSendResult> SendTestEmailAsync(Guid tenantId, string fallbackEmail, CancellationToken ct)
    {
        var settings = await GetSettingsAsync(tenantId, ct);
        var recipients = ParseRecipients(settings.RecipientEmails);
        if (recipients.Count == 0 && !string.IsNullOrWhiteSpace(fallbackEmail))
        {
            recipients.Add(fallbackEmail.Trim());
        }

        var tenantName = await _db.Tenants.AsNoTracking()
            .Where(t => t.TenantId == tenantId)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(ct) ?? "Your Workspace";

        var subject = $"[eBay Manager] Test Listing Alert — {tenantName}";
        var text = $"Hello from eBay Manager!\n\nYour listing-change email alerts for {tenantName} are working.\nYou will receive updates whenever products are created, edited, delisted, relisted, or finished in bulk.\n";
        var html = $"""
            <div style="font-family:Inter,Segoe UI,Arial,sans-serif;max-width:560px;margin:0 auto;color:#0f172a;">
              <h2 style="margin:0 0 8px;color:#4f46e5;">eBay Manager — Test Alert</h2>
              <p style="margin:0 0 12px;">Email notifications for <strong>{WebUtility.HtmlEncode(tenantName)}</strong> are active.</p>
              <p style="margin:0;color:#475569;font-size:13px;">You will receive formatted updates with before/after field diffs whenever listings are created, edited, delisted, relisted, or completed in bulk.</p>
            </div>
            """;

        return await _emailSender.SendAsync(recipients, subject, html, text, ct);
    }

    public async Task NotifyListingChangedAsync(ListingChangeNotification notification, CancellationToken ct)
    {
        try
        {
            var settings = await GetSettingsAsync(notification.TenantId, ct);
            if (!settings.EnableListingChangeEmails) return;

            var allowed = notification.EventType switch
            {
                ListingChangeEventType.Created => settings.NotifyOnCreate,
                ListingChangeEventType.Edited => settings.NotifyOnEdit,
                ListingChangeEventType.Delisted => settings.NotifyOnDelist,
                ListingChangeEventType.Relisted => settings.NotifyOnRelist,
                ListingChangeEventType.BulkSummary => settings.NotifyOnBulkSummary,
                _ => true
            };
            if (!allowed) return;

            var recipients = ParseRecipients(settings.RecipientEmails);
            if (recipients.Count == 0)
            {
                recipients = await GetDefaultOwnerEmailsAsync(notification.TenantId, ct);
            }
            if (recipients.Count == 0) return;

            var tenantName = await _db.Tenants.AsNoTracking()
                .Where(t => t.TenantId == notification.TenantId)
                .Select(t => t.Name)
                .FirstOrDefaultAsync(ct) ?? "Workspace";

            string? actorEmail = null;
            if (notification.ActorUserId.HasValue)
            {
                actorEmail = await _db.Users.IgnoreQueryFilters().AsNoTracking()
                    .Where(u => u.TenantId == notification.TenantId && u.UserId == notification.ActorUserId.Value)
                    .Select(u => u.Email)
                    .FirstOrDefaultAsync(ct);
            }

            var subject = $"[{tenantName}] Listing {notification.SubjectTag}: {Truncate(notification.Title, 64)}";
            var timestamp = _clock.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

            var textSb = new StringBuilder();
            textSb.AppendLine($"eBay Manager Listing Update ({tenantName})");
            textSb.AppendLine($"Action: {notification.SubjectTag}");
            textSb.AppendLine($"Product: {notification.Title}");
            if (!string.IsNullOrWhiteSpace(notification.Sku)) textSb.AppendLine($"SKU: {notification.Sku}");
            if (!string.IsNullOrWhiteSpace(notification.EbayItemId)) textSb.AppendLine($"eBay Item ID: {notification.EbayItemId}");
            if (notification.Price.HasValue) textSb.AppendLine($"Price: {notification.Price.Value:0.00} {notification.Currency ?? "USD"}");
            if (notification.Quantity.HasValue) textSb.AppendLine($"Quantity: {notification.Quantity.Value}");
            if (!string.IsNullOrWhiteSpace(actorEmail)) textSb.AppendLine($"Changed By: {actorEmail}");
            textSb.AppendLine($"Time: {timestamp}");
            if (!string.IsNullOrWhiteSpace(notification.Summary)) textSb.AppendLine($"\nSummary: {notification.Summary}");
            if (notification.Changes is { Count: > 0 })
            {
                textSb.AppendLine("\nField Changes:");
                foreach (var c in notification.Changes)
                {
                    textSb.AppendLine($"  - {c.Field}: {c.OldValue ?? "(empty)"} -> {c.NewValue ?? "(empty)"}");
                }
            }

            var diffsHtml = new StringBuilder();
            if (notification.Changes is { Count: > 0 })
            {
                diffsHtml.Append("<table style=\"width:100%;border-collapse:collapse;margin-top:12px;font-size:13px;\">");
                diffsHtml.Append("<thead><tr style=\"background:#f1f5f9;text-align:left;\"><th style=\"padding:6px 8px;border:1px solid #e2e8f0;\">Field</th><th style=\"padding:6px 8px;border:1px solid #e2e8f0;\">Before</th><th style=\"padding:6px 8px;border:1px solid #e2e8f0;\">After</th></tr></thead><tbody>");
                foreach (var c in notification.Changes)
                {
                    diffsHtml.Append($"<tr><td style=\"padding:6px 8px;border:1px solid #e2e8f0;font-weight:600;\">{WebUtility.HtmlEncode(c.Field)}</td><td style=\"padding:6px 8px;border:1px solid #e2e8f0;color:#64748b;\">{WebUtility.HtmlEncode(c.OldValue ?? "—")}</td><td style=\"padding:6px 8px;border:1px solid #e2e8f0;color:#059669;font-weight:600;\">{WebUtility.HtmlEncode(c.NewValue ?? "—")}</td></tr>");
                }
                diffsHtml.Append("</tbody></table>");
            }

            var metaRows = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(notification.Sku))
                metaRows.Append($"<div><strong>SKU:</strong> {WebUtility.HtmlEncode(notification.Sku)}</div>");
            if (!string.IsNullOrWhiteSpace(notification.EbayItemId))
                metaRows.Append($"<div><strong>eBay Item ID:</strong> {WebUtility.HtmlEncode(notification.EbayItemId)}</div>");
            if (notification.Price.HasValue)
                metaRows.Append($"<div><strong>Price:</strong> {notification.Price.Value:0.00} {WebUtility.HtmlEncode(notification.Currency ?? "USD")}</div>");
            if (notification.Quantity.HasValue)
                metaRows.Append($"<div><strong>Quantity:</strong> {notification.Quantity.Value}</div>");
            if (!string.IsNullOrWhiteSpace(actorEmail))
                metaRows.Append($"<div><strong>Changed By:</strong> {WebUtility.HtmlEncode(actorEmail)}</div>");
            metaRows.Append($"<div><strong>Time:</strong> {timestamp}</div>");

            var summaryHtml = !string.IsNullOrWhiteSpace(notification.Summary)
                ? $"<p style=\"margin:10px 0 0;padding:10px 12px;background:#f8fafc;border-left:3px solid #4f46e5;font-size:13px;\">{WebUtility.HtmlEncode(notification.Summary)}</p>"
                : string.Empty;

            var html = $"""
                <div style="font-family:Inter,Segoe UI,Arial,sans-serif;max-width:600px;margin:0 auto;color:#0f172a;border:1px solid #e2e8f0;border-radius:10px;padding:20px;">
                  <div style="font-size:11px;text-transform:uppercase;letter-spacing:0.06em;color:#4f46e5;font-weight:700;">{WebUtility.HtmlEncode(tenantName)} · Listing {WebUtility.HtmlEncode(notification.SubjectTag)}</div>
                  <h2 style="margin:6px 0 12px;font-size:18px;">{WebUtility.HtmlEncode(notification.Title)}</h2>
                  <div style="font-size:13px;line-height:1.65;color:#334155;">{metaRows}</div>
                  {summaryHtml}
                  {diffsHtml}
                  <div style="margin-top:16px;padding-top:12px;border-top:1px solid #e2e8f0;font-size:11.5px;color:#64748b;">
                    Manage alert preferences anytime under Settings → Email Alerts in <a href="{_emailSender.PublicAppUrl}/settings">eBay Manager</a>.
                  </div>
                </div>
                """;

            await _emailSender.SendAsync(recipients, subject, html, textSb.ToString(), ct);
        }
        catch (Exception ex)
        {
            // Never fail a live eBay operation because of an email notification error.
            _logger.LogWarning(ex, "Listing change email notification failed for tenant {TenantId}.", notification.TenantId);
        }
    }

    private async Task<List<string>> GetDefaultOwnerEmailsAsync(Guid tenantId, CancellationToken ct) =>
        await _db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.Role == "Owner")
            .Select(u => u.Email)
            .ToListAsync(ct);

    private static List<string> ParseRecipients(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(e => e.Contains('@') && e.Length <= 320)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..(maxLen - 1)] + "…";
}
