-- eBay Relister MVP Schema (Azure SQL / SQL Server)
-- Implements v0.4 Section 7 with composite tenant safety and active-only operation uniqueness.
-- Idempotent: safe to re-run if interrupted mid-script.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('dbo.Tenants', 'U') IS NULL
CREATE TABLE dbo.Tenants (
    TenantId    UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    Name        NVARCHAR(200) NOT NULL,
    Status      NVARCHAR(50) NOT NULL,
    CreatedAt   DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt   DATETIMEOFFSET(7) NOT NULL
);

IF OBJECT_ID('dbo.Users', 'U') IS NULL
CREATE TABLE dbo.Users (
    UserId          UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId        UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Tenants(TenantId),
    Email           NVARCHAR(320) NOT NULL UNIQUE,
    PasswordHash    NVARCHAR(500) NOT NULL,
    Role            NVARCHAR(50) NOT NULL,
    EmailVerified   BIT NOT NULL DEFAULT 0,
    MfaEnabled      BIT NOT NULL DEFAULT 0,
    FailedLoginCount INT NOT NULL DEFAULT 0,
    LockoutEnd      DATETIMEOFFSET(7) NULL,
    CreatedAt       DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt       DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT UQ_Users_Tenant_User UNIQUE (TenantId, UserId)
);

IF OBJECT_ID('dbo.RefreshTokens', 'U') IS NULL
CREATE TABLE dbo.RefreshTokens (
    RefreshTokenId    UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId          UNIQUEIDENTIFIER NOT NULL,
    UserId            UNIQUEIDENTIFIER NOT NULL,
    TokenHash         NVARCHAR(128) NOT NULL UNIQUE,
    ExpiresAt         DATETIMEOFFSET(7) NOT NULL,
    RevokedAt         DATETIMEOFFSET(7) NULL,
    ReplacedByTokenId UNIQUEIDENTIFIER NULL,
    CreatedAt         DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT FK_RefreshTokens_Users FOREIGN KEY (TenantId, UserId) REFERENCES dbo.Users(TenantId, UserId)
);

IF OBJECT_ID('dbo.EbayAccounts', 'U') IS NULL
CREATE TABLE dbo.EbayAccounts (
    EbayAccountId         UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId              UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Tenants(TenantId),
    EbayUserId            NVARCHAR(128) NOT NULL,
    EncryptedRefreshToken NVARCHAR(MAX) NOT NULL,
    KeyVersion            INT NOT NULL,
    Scopes                NVARCHAR(1000) NOT NULL,
    Status                INT NOT NULL,
    LastSyncAt            DATETIMEOFFSET(7) NULL,
    CreatedAt             DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt             DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT UQ_EbayAccounts_Tenant_Account UNIQUE (TenantId, EbayAccountId),
    CONSTRAINT UQ_EbayAccounts_Tenant_EbayUser UNIQUE (TenantId, EbayUserId)
);

IF OBJECT_ID('dbo.Listings', 'U') IS NULL
CREATE TABLE dbo.Listings (
    ListingId        UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId         UNIQUEIDENTIFIER NOT NULL,
    EbayAccountId    UNIQUEIDENTIFIER NOT NULL,
    EbayItemId       NVARCHAR(64) NOT NULL,
    Sku              NVARCHAR(128) NULL,
    MarketplaceId    NVARCHAR(32) NOT NULL,
    CategoryId       NVARCHAR(64) NOT NULL,
    Title            NVARCHAR(256) NOT NULL,
    Price            DECIMAL(18, 4) NOT NULL,
    Currency         NVARCHAR(10) NOT NULL,
    Quantity         INT NOT NULL,
    Status           INT NOT NULL,
    Format           INT NOT NULL,
    ManagementSource INT NOT NULL,
    HasVariations    BIT NOT NULL DEFAULT 0,
    HasFitment       BIT NOT NULL DEFAULT 0,
    EndedAt          DATETIMEOFFSET(7) NULL,
    LastSyncedAt     DATETIMEOFFSET(7) NOT NULL,
    RowVersion       BIGINT NOT NULL DEFAULT 1,
    CreatedAt        DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt        DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT FK_Listings_EbayAccounts FOREIGN KEY (TenantId, EbayAccountId) REFERENCES dbo.EbayAccounts(TenantId, EbayAccountId),
    CONSTRAINT UQ_Listings_Tenant_Listing UNIQUE (TenantId, ListingId),
    CONSTRAINT UQ_Listings_Tenant_Account_Item UNIQUE (TenantId, EbayAccountId, EbayItemId)
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Listings_Tenant_Status' AND object_id = OBJECT_ID('dbo.Listings'))
    CREATE INDEX IX_Listings_Tenant_Status ON dbo.Listings (TenantId, Status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Listings_Tenant_Sku' AND object_id = OBJECT_ID('dbo.Listings'))
    CREATE INDEX IX_Listings_Tenant_Sku ON dbo.Listings (TenantId, Sku);

IF OBJECT_ID('dbo.ListingSnapshots', 'U') IS NULL
CREATE TABLE dbo.ListingSnapshots (
    SnapshotId   UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId     UNIQUEIDENTIFIER NOT NULL,
    ListingId    UNIQUEIDENTIFIER NOT NULL,
    SnapshotJson NVARCHAR(MAX) NOT NULL,
    CapturedAt   DATETIMEOFFSET(7) NOT NULL,
    CreatedAt    DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt    DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT FK_ListingSnapshots_Listings FOREIGN KEY (TenantId, ListingId) REFERENCES dbo.Listings(TenantId, ListingId)
);

IF OBJECT_ID('dbo.InventoryCsvImports', 'U') IS NULL
CREATE TABLE dbo.InventoryCsvImports (
    ImportId          UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId          UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Tenants(TenantId),
    FileName          NVARCHAR(255) NOT NULL,
    ImportedAt        DATETIMEOFFSET(7) NOT NULL,
    Status            NVARCHAR(32) NOT NULL,
    [RowCount]        INT NOT NULL,
    ValidationSummary NVARCHAR(MAX) NULL,
    CreatedAt         DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt         DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT UQ_InventoryCsvImports_Tenant_Import UNIQUE (TenantId, ImportId)
);

IF OBJECT_ID('dbo.InventoryCsvRows', 'U') IS NULL
CREATE TABLE dbo.InventoryCsvRows (
    RowId    UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId UNIQUEIDENTIFIER NOT NULL,
    ImportId UNIQUEIDENTIFIER NOT NULL,
    Sku      NVARCHAR(128) NOT NULL,
    Quantity INT NOT NULL,
    CONSTRAINT FK_InventoryCsvRows_Imports FOREIGN KEY (TenantId, ImportId) REFERENCES dbo.InventoryCsvImports(TenantId, ImportId)
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_InventoryCsvRows_Lookup' AND object_id = OBJECT_ID('dbo.InventoryCsvRows'))
    CREATE INDEX IX_InventoryCsvRows_Lookup ON dbo.InventoryCsvRows (TenantId, ImportId, Sku);

IF OBJECT_ID('dbo.SkuMappings', 'U') IS NULL
CREATE TABLE dbo.SkuMappings (
    MappingId    UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId     UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Tenants(TenantId),
    EbaySku      NVARCHAR(128) NOT NULL,
    InventorySku NVARCHAR(128) NOT NULL,
    Status       NVARCHAR(32) NOT NULL,
    CreatedAt    DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt    DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT UQ_SkuMappings_Tenant_EbaySku UNIQUE (TenantId, EbaySku)
);

IF OBJECT_ID('dbo.ListingOperations', 'U') IS NULL
CREATE TABLE dbo.ListingOperations (
    OperationId     UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId        UNIQUEIDENTIFIER NOT NULL,
    ListingId       UNIQUEIDENTIFIER NOT NULL,
    EbayAccountId   UNIQUEIDENTIFIER NOT NULL,
    Action          INT NOT NULL,
    State           INT NOT NULL,
    IdempotencyKey  NVARCHAR(256) NOT NULL,
    RequestHash     NVARCHAR(128) NOT NULL,
    PreviewHash     NVARCHAR(128) NOT NULL,
    ApprovedBy      UNIQUEIDENTIFIER NOT NULL,
    ApprovedAt      DATETIMEOFFSET(7) NOT NULL,
    Attempts        INT NOT NULL DEFAULT 0,
    NextRetryAt     DATETIMEOFFSET(7) NULL,
    ExternalIdsJson NVARCHAR(MAX) NULL,
    FailureCode     NVARCHAR(128) NULL,
    FailureReason   NVARCHAR(1000) NULL,
    RowVersion      BIGINT NOT NULL DEFAULT 1,
    CreatedAt       DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt       DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT FK_ListingOperations_Listings FOREIGN KEY (TenantId, ListingId) REFERENCES dbo.Listings(TenantId, ListingId),
    CONSTRAINT FK_ListingOperations_Accounts FOREIGN KEY (TenantId, EbayAccountId) REFERENCES dbo.EbayAccounts(TenantId, EbayAccountId),
    CONSTRAINT UQ_ListingOperations_Tenant_Idempotency UNIQUE (TenantId, IdempotencyKey),
    CONSTRAINT UQ_ListingOperations_Tenant_Op UNIQUE (TenantId, OperationId)
);

-- Active-only uniqueness prevents concurrent duplicate relist operations while allowing future cycles after terminal states
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ListingOperations_ActiveLock' AND object_id = OBJECT_ID('dbo.ListingOperations'))
CREATE UNIQUE INDEX UX_ListingOperations_ActiveLock
    ON dbo.ListingOperations (TenantId, ListingId, Action)
    WHERE State IN (1, 2, 3, 4, 5, 9); -- Non-terminal states: PendingApproval(1), Approved(2), Queued(3), Running(4), Verifying(5), RequiresReconciliation(9)

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ListingOperations_State_Retry' AND object_id = OBJECT_ID('dbo.ListingOperations'))
    CREATE INDEX IX_ListingOperations_State_Retry ON dbo.ListingOperations (State, NextRetryAt);

IF OBJECT_ID('dbo.OperationEvents', 'U') IS NULL
CREATE TABLE dbo.OperationEvents (
    EventId     UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId    UNIQUEIDENTIFIER NOT NULL,
    OperationId UNIQUEIDENTIFIER NOT NULL,
    FromState   INT NULL,
    ToState     INT NOT NULL,
    At          DATETIMEOFFSET(7) NOT NULL,
    DetailJson  NVARCHAR(MAX) NULL,
    CONSTRAINT FK_OperationEvents_Ops FOREIGN KEY (TenantId, OperationId) REFERENCES dbo.ListingOperations(TenantId, OperationId)
);

IF OBJECT_ID('dbo.ListingLineages', 'U') IS NULL
CREATE TABLE dbo.ListingLineages (
    LineageId      UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId       UNIQUEIDENTIFIER NOT NULL,
    OriginalItemId NVARCHAR(64) NOT NULL,
    NewItemId      NVARCHAR(64) NOT NULL,
    OperationId    UNIQUEIDENTIFIER NOT NULL,
    CreatedAt      DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT FK_ListingLineages_Ops FOREIGN KEY (TenantId, OperationId) REFERENCES dbo.ListingOperations(TenantId, OperationId)
);

IF OBJECT_ID('dbo.OutboxMessages', 'U') IS NULL
CREATE TABLE dbo.OutboxMessages (
    Id           UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId     UNIQUEIDENTIFIER NOT NULL,
    Type         NVARCHAR(64) NOT NULL,
    OperationId  UNIQUEIDENTIFIER NOT NULL,
    CreatedAt    DATETIMEOFFSET(7) NOT NULL,
    DispatchedAt DATETIMEOFFSET(7) NULL
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OutboxMessages_Pending' AND object_id = OBJECT_ID('dbo.OutboxMessages'))
    CREATE INDEX IX_OutboxMessages_Pending ON dbo.OutboxMessages (DispatchedAt, CreatedAt);

IF OBJECT_ID('dbo.WebhookEvents', 'U') IS NULL
CREATE TABLE dbo.WebhookEvents (
    WebhookEventRowId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    EventId           NVARCHAR(128) NOT NULL UNIQUE,
    TenantId          UNIQUEIDENTIFIER NULL,
    Provider          NVARCHAR(32) NOT NULL,
    Type              NVARCHAR(128) NOT NULL,
    PayloadHash       NVARCHAR(128) NOT NULL,
    ReceivedAt        DATETIMEOFFSET(7) NOT NULL,
    SignatureValid    BIT NOT NULL,
    ProcessedAt       DATETIMEOFFSET(7) NULL
);

IF OBJECT_ID('dbo.TenantLimits', 'U') IS NULL
CREATE TABLE dbo.TenantLimits (
    TenantId          UNIQUEIDENTIFIER NOT NULL PRIMARY KEY REFERENCES dbo.Tenants(TenantId),
    DailyOperationCap INT NOT NULL DEFAULT 50,
    DailyCreateCap    INT NOT NULL DEFAULT 500,
    DailyReviseCap    INT NOT NULL DEFAULT 1000,
    DailyRelistCap    INT NOT NULL DEFAULT 50,
    DailyDelistCap    INT NOT NULL DEFAULT 100,
    TenantPause       BIT NOT NULL DEFAULT 0,
    CsvMaxAgeHours    INT NOT NULL DEFAULT 24,
    InventoryPolicy   INT NOT NULL DEFAULT 1,
    CreatedAt         DATETIMEOFFSET(7) NOT NULL,
    UpdatedAt         DATETIMEOFFSET(7) NOT NULL
);

IF OBJECT_ID('dbo.SystemFlags', 'U') IS NULL
CREATE TABLE dbo.SystemFlags (
    FlagKey   NVARCHAR(128) NOT NULL PRIMARY KEY,
    IsEnabled BIT NOT NULL,
    Reason    NVARCHAR(500) NULL,
    UpdatedAt DATETIMEOFFSET(7) NOT NULL
);

IF OBJECT_ID('dbo.AuditLogs', 'U') IS NULL
CREATE TABLE dbo.AuditLogs (
    AuditLogId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    TenantId   UNIQUEIDENTIFIER NOT NULL,
    UserId     UNIQUEIDENTIFIER NULL,
    Action     NVARCHAR(128) NOT NULL,
    EntityType NVARCHAR(128) NOT NULL,
    EntityId   NVARCHAR(128) NOT NULL,
    At         DATETIMEOFFSET(7) NOT NULL,
    DetailsJson NVARCHAR(MAX) NULL
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AuditLogs_Tenant_At' AND object_id = OBJECT_ID('dbo.AuditLogs'))
    CREATE INDEX IX_AuditLogs_Tenant_At ON dbo.AuditLogs (TenantId, At);
GO
