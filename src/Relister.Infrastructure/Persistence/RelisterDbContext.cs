using Microsoft.EntityFrameworkCore;
using Relister.Application.Abstractions;
using Relister.Domain.Entities;
using Relister.Domain.Enums;

namespace Relister.Infrastructure.Persistence;

public sealed class RelisterDbContext : DbContext
{
    private readonly ITenantContext _tenantContext;

    public RelisterDbContext(
        DbContextOptions<RelisterDbContext> options,
        ITenantContext tenantContext)
        : base(options)
    {
        _tenantContext = tenantContext;
    }

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<WorkspaceNotificationSetting> WorkspaceNotificationSettings => Set<WorkspaceNotificationSetting>();
    public DbSet<EbayAccount> EbayAccounts => Set<EbayAccount>();
    public DbSet<Listing> Listings => Set<Listing>();
    public DbSet<ListingSnapshot> ListingSnapshots => Set<ListingSnapshot>();
    public DbSet<InventoryCsvImport> InventoryCsvImports => Set<InventoryCsvImport>();
    public DbSet<InventoryCsvRow> InventoryCsvRows => Set<InventoryCsvRow>();
    public DbSet<SkuMapping> SkuMappings => Set<SkuMapping>();
    public DbSet<ListingOperation> ListingOperations => Set<ListingOperation>();
    public DbSet<OperationEvent> OperationEvents => Set<OperationEvent>();
    public DbSet<ListingLineage> ListingLineages => Set<ListingLineage>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();
    public DbSet<TenantLimit> TenantLimits => Set<TenantLimit>();
    public DbSet<SystemFlag> SystemFlags => Set<SystemFlag>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<BulkImportBatch> BulkImportBatches => Set<BulkImportBatch>();
    public DbSet<BulkImportRow> BulkImportRows => Set<BulkImportRow>();
    public DbSet<FitmentCompatibilityCacheEntry> FitmentCompatibilityCacheEntries => Set<FitmentCompatibilityCacheEntry>();
    public DbSet<CategoryConditionPolicyCacheEntry> CategoryConditionPolicyCacheEntries => Set<CategoryConditionPolicyCacheEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Tenant>(e =>
        {
            e.HasKey(x => x.TenantId);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Status).HasMaxLength(50).IsRequired();
        });

        modelBuilder.Entity<User>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasIndex(x => x.Email).IsUnique();
            e.Property(x => x.Email).HasMaxLength(320).IsRequired();
            e.Property(x => x.PasswordHash).HasMaxLength(500).IsRequired();
            e.Property(x => x.Role).HasMaxLength(50).IsRequired();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<RefreshToken>(e =>
        {
            e.HasKey(x => x.RefreshTokenId);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.Property(x => x.TokenHash).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<PasswordResetToken>(e =>
        {
            e.HasKey(x => x.PasswordResetTokenId);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.UserId, x.ExpiresAt });
            e.Property(x => x.TokenHash).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<WorkspaceNotificationSetting>(e =>
        {
            e.HasKey(x => x.TenantId);
            e.Property(x => x.RecipientEmails).HasMaxLength(1000);
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<EbayAccount>(e =>
        {
            e.HasKey(x => x.EbayAccountId);
            e.HasIndex(x => new { x.TenantId, x.EbayUserId }).IsUnique();
            e.Property(x => x.EbayUserId).HasMaxLength(128).IsRequired();
            e.Property(x => x.EncryptedRefreshToken).IsRequired(); // NVARCHAR(MAX): eBay OAuth tokens are up to 2 KB Base64 before AES-GCM wrapping; MAX keeps ample headroom.
            e.Property(x => x.Scopes).HasMaxLength(1000).IsRequired();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<Listing>(e =>
        {
            e.HasKey(x => x.ListingId);
            e.HasIndex(x => new { x.TenantId, x.EbayAccountId, x.EbayItemId }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Status });
            e.HasIndex(x => new { x.TenantId, x.Sku });
            e.Property(x => x.EbayItemId).HasMaxLength(64).IsRequired();
            e.Property(x => x.Sku).HasMaxLength(128);
            e.Property(x => x.MarketplaceId).HasMaxLength(32).IsRequired();
            e.Property(x => x.CategoryId).HasMaxLength(64).IsRequired();
            e.Property(x => x.Title).HasMaxLength(256).IsRequired();
            e.Property(x => x.Price).HasPrecision(18, 4);
            e.Property(x => x.Currency).HasMaxLength(10).IsRequired();
            e.Property(x => x.RowVersion).IsConcurrencyToken();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<ListingSnapshot>(e =>
        {
            e.HasKey(x => x.SnapshotId);
            e.HasIndex(x => new { x.TenantId, x.ListingId, x.CapturedAt });
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<InventoryCsvImport>(e =>
        {
            e.HasKey(x => x.ImportId);
            e.HasIndex(x => new { x.TenantId, x.ImportedAt });
            e.Property(x => x.FileName).HasMaxLength(255).IsRequired();
            e.Property(x => x.Status).HasMaxLength(32).IsRequired();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<InventoryCsvRow>(e =>
        {
            e.HasKey(x => x.RowId);
            e.HasIndex(x => new { x.TenantId, x.ImportId, x.Sku });
            e.Property(x => x.Sku).HasMaxLength(128).IsRequired();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<SkuMapping>(e =>
        {
            e.HasKey(x => x.MappingId);
            e.HasIndex(x => new { x.TenantId, x.EbaySku }).IsUnique();
            e.Property(x => x.EbaySku).HasMaxLength(128).IsRequired();
            e.Property(x => x.InventorySku).HasMaxLength(128).IsRequired();
            e.Property(x => x.Status).HasMaxLength(32).IsRequired();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<ListingOperation>(e =>
        {
            e.HasKey(x => x.OperationId);
            e.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            // Active-only lock per listing/action so failed/cancelled/completed listings can be attempted again later
            e.HasIndex(x => new { x.TenantId, x.ListingId, x.Action })
                .IsUnique()
                .HasFilter($"State IN ({(int)OperationState.PendingApproval}, {(int)OperationState.Approved}, {(int)OperationState.Queued}, {(int)OperationState.Running}, {(int)OperationState.Verifying}, {(int)OperationState.RequiresReconciliation})");
            e.HasIndex(x => new { x.State, x.NextRetryAt });
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.Property(x => x.IdempotencyKey).HasMaxLength(256).IsRequired();
            e.Property(x => x.RequestHash).HasMaxLength(128).IsRequired();
            e.Property(x => x.PreviewHash).HasMaxLength(128).IsRequired();
            e.Property(x => x.RowVersion).IsConcurrencyToken();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<OperationEvent>(e =>
        {
            e.HasKey(x => x.EventId);
            e.HasIndex(x => new { x.TenantId, x.OperationId, x.At });
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<ListingLineage>(e =>
        {
            e.HasKey(x => x.LineageId);
            e.HasIndex(x => new { x.TenantId, x.OriginalItemId });
            e.Property(x => x.OriginalItemId).HasMaxLength(64).IsRequired();
            e.Property(x => x.NewItemId).HasMaxLength(64).IsRequired();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<OutboxMessage>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.DispatchedAt, x.CreatedAt });
            e.Property(x => x.Type).HasMaxLength(64).IsRequired();
        });

        modelBuilder.Entity<WebhookEvent>(e =>
        {
            e.HasKey(x => x.WebhookEventRowId);
            e.HasIndex(x => x.EventId).IsUnique();
            e.Property(x => x.EventId).HasMaxLength(128).IsRequired();
            e.Property(x => x.Provider).HasMaxLength(32).IsRequired();
            e.Property(x => x.Type).HasMaxLength(128).IsRequired();
            e.Property(x => x.PayloadHash).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<TenantLimit>(e =>
        {
            e.HasKey(x => x.TenantId);
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<SystemFlag>(e =>
        {
            e.HasKey(x => x.FlagKey);
            e.Property(x => x.FlagKey).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<AuditLog>(e =>
        {
            e.HasKey(x => x.AuditLogId);
            e.HasIndex(x => new { x.TenantId, x.At });
            e.Property(x => x.Action).HasMaxLength(128).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(128).IsRequired();
            e.Property(x => x.EntityId).HasMaxLength(128).IsRequired();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<BulkImportBatch>(e =>
        {
            e.HasKey(x => x.BatchId);
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.Property(x => x.FileName).HasMaxLength(255).IsRequired();
            e.Property(x => x.InfoPreamble).HasMaxLength(500);
            e.Property(x => x.Status).HasMaxLength(32).IsRequired();
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<BulkImportRow>(e =>
        {
            e.HasKey(x => x.RowId);
            e.HasIndex(x => new { x.TenantId, x.BatchId, x.RowNumber });
            e.HasIndex(x => new { x.TenantId, x.BatchId, x.IsDeleted, x.PushState, x.RowNumber })
                .HasDatabaseName("IX_BulkImportRows_Batch_State_Row");
            e.HasIndex(x => new { x.TenantId, x.BatchId, x.Sku })
                .HasDatabaseName("IX_BulkImportRows_Batch_Sku")
                .HasFilter("[Sku] IS NOT NULL");
            e.Property(x => x.Sku).HasMaxLength(128);
            e.Property(x => x.PushState).HasMaxLength(32).IsRequired();
            e.Property(x => x.PushError).HasMaxLength(1000);
            e.Property(x => x.CreatedEbayItemId).HasMaxLength(64);
            e.HasQueryFilter(x => !_tenantContext.TenantId.HasValue || x.TenantId == _tenantContext.TenantId.Value);
        });

        modelBuilder.Entity<FitmentCompatibilityCacheEntry>(e =>
        {
            e.HasKey(x => x.CacheId);
            e.HasIndex(x => new { x.CategoryTreeId, x.CategoryId, x.PropertyName, x.FilterHash }).IsUnique();
            e.HasIndex(x => x.ExpiresAt);
            e.Property(x => x.CategoryTreeId).HasMaxLength(16).IsRequired();
            e.Property(x => x.CategoryId).HasMaxLength(32).IsRequired();
            e.Property(x => x.PropertyName).HasMaxLength(64).IsRequired();
            e.Property(x => x.FilterHash).HasMaxLength(64).IsRequired();
        });

        modelBuilder.Entity<CategoryConditionPolicyCacheEntry>(e =>
        {
            e.HasKey(x => x.CacheId);
            e.HasIndex(x => new { x.MarketplaceId, x.CategoryId }).IsUnique();
            e.HasIndex(x => x.ExpiresAt);
            e.Property(x => x.MarketplaceId).HasMaxLength(32).IsRequired();
            e.Property(x => x.CategoryId).HasMaxLength(32).IsRequired();
        });

        // SQLite does not support ORDER BY on DateTimeOffset natively; binary conversion keeps SQL Server native DATETIMEOFFSET(7) intact.
        if (Database.IsSqlite())
        {
            var dtoConverter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter();
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(DateTimeOffset) || property.ClrType == typeof(DateTimeOffset?))
                    {
                        property.SetValueConverter(dtoConverter);
                    }
                }
            }
        }
    }
}
