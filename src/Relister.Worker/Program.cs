using Hangfire;
using Microsoft.EntityFrameworkCore;
using Relister.Application.Abstractions;
using Relister.Application.Services;
using Relister.Infrastructure.Notifications;
using Relister.Infrastructure.Persistence;
using Relister.Infrastructure.Queue;
using Relister.Infrastructure.Security;
using Relister.Integrations.Ebay;
using Relister.Integrations.Ebay.Clients;
using Relister.Worker;
using Serilog;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSerilog((_, cfg) =>
    cfg.MinimumLevel.Information()
       .Enrich.FromLogContext());

builder.Services.Configure<TokenVaultOptions>(builder.Configuration.GetSection(TokenVaultOptions.SectionName));
builder.Services.Configure<EbayIntegrationOptions>(builder.Configuration.GetSection(EbayIntegrationOptions.SectionName));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.SectionName));

builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<ITokenVault, AesGcmTokenVault>();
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

// Worker operates across tenants by loading opaque OperationId and deriving TenantId from SQL
builder.Services.AddScoped<ITenantContext>(_ => new HttpTenantContext());
builder.Services.AddScoped<SqlSessionContextInterceptor>();

var dbProvider = builder.Configuration["Database:Provider"] ?? "Sqlite";
var connStr = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=../Relister.Api/relister_dev.db";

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
builder.Services.AddScoped<RelistWorkflowService>();
builder.Services.AddScoped<ListingSyncService>();

if (string.Equals(dbProvider, "SqlServer", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHangfire(cfg => cfg.UseSqlServerStorage(connStr));
    builder.Services.AddHangfireServer();
    builder.Services.AddScoped<IOperationQueue, HangfireOperationQueue>();
}
else
{
    builder.Services.AddSingleton<IOperationQueue, DirectScopeOperationQueue>();
}

builder.Services.AddHostedService<OutboxDispatcherWorker>();
builder.Services.AddHostedService<PeriodicSyncAndWebhookWorker>();

var host = builder.Build();
host.Run();
