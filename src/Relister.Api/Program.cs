using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Relister.Api.Middleware;
using Relister.Application.Abstractions;
using Relister.Application.Services;
using Relister.Application.Validators;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Infrastructure.Notifications;
using Relister.Infrastructure.Persistence;
using Relister.Infrastructure.Queue;
using Relister.Infrastructure.Security;
using Relister.Integrations.Ebay;
using Relister.Integrations.Ebay.Clients;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, cfg) =>
    cfg.ReadFrom.Configuration(ctx.Configuration)
       .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", Serilog.Events.LogEventLevel.Warning)
       .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
       .Enrich.FromLogContext()
       .WriteTo.Console());

builder.Services.Configure<TokenVaultOptions>(builder.Configuration.GetSection(TokenVaultOptions.SectionName));
builder.Services.Configure<JwtAuthOptions>(builder.Configuration.GetSection(JwtAuthOptions.SectionName));
builder.Services.Configure<EbayIntegrationOptions>(builder.Configuration.GetSection(EbayIntegrationOptions.SectionName));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.SectionName));

builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<ITokenVault, AesGcmTokenVault>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddSingleton<MockEbayListingOperations>();
builder.Services.AddSingleton(sp =>
{
    var ebayOpts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<EbayIntegrationOptions>>().Value;
    return new MediaPostRateThrottle(
        ebayOpts.Limits.MediaPostBurstCount,
        TimeSpan.FromSeconds(ebayOpts.Limits.MediaPostBurstWindowSeconds));
});
builder.Services.AddHttpClient<EbayCapabilityAdapter>();
builder.Services.AddScoped<IEbayListingOperations>(sp => sp.GetRequiredService<EbayCapabilityAdapter>());

builder.Services.AddScoped<HttpTenantContext>();
builder.Services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<HttpTenantContext>());
builder.Services.AddScoped<SqlSessionContextInterceptor>();

var dbProvider = builder.Configuration["Database:Provider"] ?? "Sqlite";
var connStr = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=relister_dev.db";

builder.Services.AddDbContext<RelisterDbContext>((sp, opts) =>
{
    var interceptor = sp.GetRequiredService<SqlSessionContextInterceptor>();
    if (string.Equals(dbProvider, "SqlServer", StringComparison.OrdinalIgnoreCase))
    {
        opts.UseSqlServer(connStr)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.SqlServerEventId.SavepointsDisabledBecauseOfMARS))
            .AddInterceptors(interceptor);
    }
    else
    {
        opts.UseSqlite(connStr);
    }
});

builder.Services.AddScoped<IRelisterRepository, EfRelisterRepository>();
builder.Services.AddScoped<IListingChangeNotifier, WorkspaceEmailNotifier>();
builder.Services.AddSingleton<IOperationQueue, DirectScopeOperationQueue>();
if (builder.Environment.IsDevelopment() || builder.Configuration.GetValue<bool>("Worker:EnableEmbedded"))
{
    builder.Services.AddHostedService<Relister.Api.EmbeddedOutboxWorker>();
}
builder.Services.AddScoped<RelistWorkflowService>();
builder.Services.AddScoped<ListingSyncService>();
builder.Services.AddScoped<InventoryCsvService>();
builder.Services.AddScoped<EbayMetadataCacheService>();
builder.Services.AddScoped<IValidator<LoginRequest>, LoginRequestValidator>();
builder.Services.AddScoped<IValidator<RegisterRequest>, RegisterRequestValidator>();
builder.Services.AddScoped<IValidator<RelistApprovalRequest>, RelistApprovalRequestValidator>();
builder.Services.AddScoped<IValidator<UpdateSkuMappingRequest>, UpdateSkuMappingRequestValidator>();
builder.Services.AddScoped<IValidator<DeleteAccountRequest>, DeleteAccountRequestValidator>();
builder.Services.AddScoped<IValidator<AddTeamMemberRequest>, AddTeamMemberRequestValidator>();
builder.Services.AddScoped<IValidator<ForgotPasswordRequest>, ForgotPasswordRequestValidator>();
builder.Services.AddScoped<IValidator<ResetPasswordRequest>, ResetPasswordRequestValidator>();
builder.Services.AddScoped<IValidator<ChangePasswordRequest>, ChangePasswordRequestValidator>();
builder.Services.AddScoped<IValidator<ChangeEmailRequest>, ChangeEmailRequestValidator>();
builder.Services.AddScoped<IValidator<OwnerResetMemberPasswordRequest>, OwnerResetMemberPasswordRequestValidator>();
builder.Services.AddScoped<IValidator<CreateListingRequest>, CreateListingRequestValidator>();
builder.Services.AddScoped<IValidator<UpdateListingRequest>, UpdateListingRequestValidator>();
builder.Services.AddScoped<IValidator<BulkPriceUpdateRequest>, BulkPriceUpdateRequestValidator>();
builder.Services.AddScoped<IValidator<BulkStockUpdateRequest>, BulkStockUpdateRequestValidator>();
builder.Services.AddScoped<IValidator<BulkDelistRequest>, BulkDelistRequestValidator>();
builder.Services.AddScoped<IValidator<UpdateSafetyLimitsRequest>, UpdateSafetyLimitsRequestValidator>();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var tenantClaim = context.User.FindFirst("tenant_id")?.Value;
        var key = !string.IsNullOrEmpty(tenantClaim)
            ? $"tenant:{tenantClaim}"
            : $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
});

var jwtOptions = builder.Configuration.GetSection(JwtAuthOptions.SectionName).Get<JwtAuthOptions>() ?? new JwtAuthOptions();
var signingKey = jwtOptions.SigningKey;
if (string.IsNullOrWhiteSpace(signingKey))
{
    if (!builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException("Jwt:SigningKey must be configured via secrets/environment variables outside Development.");
    }
    signingKey = "DEV_ONLY_LOCAL_FALLBACK_KEY_MIN_32_BYTES_LENGTH!!";
    builder.Services.PostConfigure<JwtAuthOptions>(opts =>
    {
        if (string.IsNullOrWhiteSpace(opts.SigningKey))
        {
            opts.SigningKey = signingKey;
        }
    });
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddCors(opts =>
{
    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
        ?? ["http://localhost:4200"];
    opts.AddPolicy("WebApp", policy =>
        policy.WithOrigins(origins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials());
});

builder.Services.AddResponseCompression(opts =>
{
    opts.EnableForHttps = true;
});
builder.Services.AddControllers()
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOpenApi();

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

var app = builder.Build();

// Ensure local dev database and optional dev owner account exist strictly in Development.
// Dev credentials must come from dotnet user-secrets or environment variables (DevSeed:Email, DevSeed:Password) — never hardcoded in source.
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<RelisterDbContext>();
    await db.Database.EnsureCreatedAsync();

    var devEmail = app.Configuration["DevSeed:Email"];
    var devPassword = app.Configuration["DevSeed:Password"];
    var devTenantName = app.Configuration["DevSeed:TenantName"] ?? "Benzeen Auto Parts";

    if (!string.IsNullOrWhiteSpace(devEmail) && !string.IsNullOrWhiteSpace(devPassword))
    {
        var normalizedEmail = devEmail.Trim().ToLowerInvariant();
        var existingUser = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync();
        if (existingUser is null)
        {
            var now = DateTimeOffset.UtcNow;
            var tenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
            db.Tenants.Add(new Tenant
            {
                TenantId = tenantId,
                Name = devTenantName,
                Status = "Active",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Users.Add(new User
            {
                UserId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                TenantId = tenantId,
                Email = normalizedEmail,
                PasswordHash = PasswordHasher.Hash(devPassword),
                Role = "Owner",
                EmailVerified = true,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }
        else if (!string.Equals(existingUser.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase)
            || !PasswordHasher.Verify(devPassword, existingUser.PasswordHash)
            || existingUser.FailedLoginCount > 0
            || existingUser.LockoutEnd is not null)
        {
            existingUser.Email = normalizedEmail;
            existingUser.PasswordHash = PasswordHasher.Hash(devPassword);
            existingUser.FailedLoginCount = 0;
            existingUser.LockoutEnd = null;
            existingUser.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
    }
    else
    {
        app.Logger.LogInformation("DevSeed:Email / DevSeed:Password not configured in user-secrets or env; skipping local dev user seed.");
    }

    app.MapOpenApi();
}

app.UseForwardedHeaders();
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseMiddleware<GlobalExceptionMiddleware>();
app.UseResponseCompression();

var webRoot = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
var spaIndexPath = Path.Combine(webRoot, "index.html");
var hasBundledSpa = File.Exists(spaIndexPath);
if (hasBundledSpa)
{
    app.UseDefaultFiles();
    app.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = ctx =>
        {
            var path = ctx.File.Name;
            if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Context.Response.Headers.CacheControl = "no-cache";
            }
            else
            {
                ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
        }
    });
}

app.UseCors("WebApp");
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<TenantContextMiddleware>();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/ready", async (RelisterDbContext db, CancellationToken ct) =>
{
    var canConnect = await db.Database.CanConnectAsync(ct);
    return canConnect ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503);
});

app.MapControllers();

if (hasBundledSpa)
{
    app.MapFallback(async context =>
    {
        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(spaIndexPath);
    });
}

app.Run();

public partial class Program { }
