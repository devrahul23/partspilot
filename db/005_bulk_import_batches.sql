-- Run this script in SSMS against RelisterDb to enable SQL-backed Bulk CSV Batch Storage.
-- Safe to run multiple times (idempotent).

IF OBJECT_ID('dbo.BulkImportBatches', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BulkImportBatches (
        BatchId      UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
        TenantId     UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Tenants(TenantId),
        FileName     NVARCHAR(255) NOT NULL,
        InfoPreamble NVARCHAR(500) NULL,
        ColumnsJson  NVARCHAR(MAX) NOT NULL,
        Status       NVARCHAR(32) NOT NULL DEFAULT 'Draft',
        TotalRows    INT NOT NULL DEFAULT 0,
        ValidRows    INT NOT NULL DEFAULT 0,
        BlockedRows  INT NOT NULL DEFAULT 0,
        PushedRows   INT NOT NULL DEFAULT 0,
        FailedRows   INT NOT NULL DEFAULT 0,
        CreatedBy    UNIQUEIDENTIFIER NOT NULL,
        CreatedAt    DATETIMEOFFSET(7) NOT NULL,
        UpdatedAt    DATETIMEOFFSET(7) NOT NULL
    );

    CREATE INDEX IX_BulkImportBatches_Tenant_Created ON dbo.BulkImportBatches (TenantId, CreatedAt DESC);
END
GO

IF OBJECT_ID('dbo.BulkImportRows', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BulkImportRows (
        RowId                UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
        TenantId             UNIQUEIDENTIFIER NOT NULL,
        BatchId              UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.BulkImportBatches(BatchId) ON DELETE CASCADE,
        RowNumber            INT NOT NULL,
        Sku                  NVARCHAR(128) NULL,
        CellsJson            NVARCHAR(MAX) NOT NULL,
        FitmentJson          NVARCHAR(MAX) NOT NULL,
        ValidationErrorsJson NVARCHAR(MAX) NOT NULL,
        PushState            NVARCHAR(32) NOT NULL DEFAULT 'pending',
        PushError            NVARCHAR(1000) NULL,
        PushTimestamp        DATETIMEOFFSET(7) NULL,
        CreatedEbayItemId    NVARCHAR(64) NULL,
        IsDeleted            BIT NOT NULL DEFAULT 0
    );

    CREATE INDEX IX_BulkImportRows_Tenant_Batch_Row ON dbo.BulkImportRows (TenantId, BatchId, RowNumber);
END
GO

-- Attach both tables to existing Row-Level Security policy if present
IF EXISTS (SELECT 1 FROM sys.security_policies WHERE name = 'TenantIsolationPolicy' AND schema_id = SCHEMA_ID('security'))
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.security_predicates sp
        JOIN sys.security_policies p ON sp.object_id = p.object_id
        WHERE p.name = 'TenantIsolationPolicy' AND sp.target_object_id = OBJECT_ID('dbo.BulkImportBatches')
    )
    BEGIN
        EXEC(N'ALTER SECURITY POLICY security.TenantIsolationPolicy
            ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.BulkImportBatches,
            ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.BulkImportBatches;');
    END

    IF NOT EXISTS (
        SELECT 1 FROM sys.security_predicates sp
        JOIN sys.security_policies p ON sp.object_id = p.object_id
        WHERE p.name = 'TenantIsolationPolicy' AND sp.target_object_id = OBJECT_ID('dbo.BulkImportRows')
    )
    BEGIN
        EXEC(N'ALTER SECURITY POLICY security.TenantIsolationPolicy
            ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.BulkImportRows,
            ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.BulkImportRows;');
    END
END
GO
