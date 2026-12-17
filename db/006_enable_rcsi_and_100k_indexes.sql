-- Run against RelisterDb to enable Read Committed Snapshot Isolation (RCSI)
-- and covering indexes for 100,000-row Bulk CSV/Excel workloads.
-- Idempotent and safe to run multiple times.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- Azure SQL Database (EngineEdition = 5) enables RCSI by default and does not expose sys.databases inside a user DB.
IF CAST(SERVERPROPERTY('EngineEdition') AS INT) <> 5
BEGIN
    IF EXISTS (SELECT 1 FROM sys.databases WHERE name = DB_NAME() AND is_read_committed_snapshot_on = 0)
    BEGIN
        DECLARE @sql NVARCHAR(MAX) = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;';
        EXEC(@sql);
    END
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BulkImportRows_Batch_State_Row' AND object_id = OBJECT_ID('dbo.BulkImportRows'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_BulkImportRows_Batch_State_Row
        ON dbo.BulkImportRows (TenantId, BatchId, IsDeleted, PushState, RowNumber)
        INCLUDE (Sku, CreatedEbayItemId, PushTimestamp);
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BulkImportRows_Batch_Sku' AND object_id = OBJECT_ID('dbo.BulkImportRows'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_BulkImportRows_Batch_Sku
        ON dbo.BulkImportRows (TenantId, BatchId, Sku)
        WHERE Sku IS NOT NULL;
END
GO

SELECT DB_NAME() AS DatabaseName, SERVERPROPERTY('EngineEdition') AS EngineEdition;
GO
