-- Run this patch in SSMS against RelisterDb to enable per-action daily safety caps (#5).
-- Safe to run multiple times (idempotent).

IF COL_LENGTH('dbo.TenantLimits', 'DailyCreateCap') IS NULL
    ALTER TABLE dbo.TenantLimits ADD DailyCreateCap INT NOT NULL CONSTRAINT DF_TenantLimits_DailyCreateCap DEFAULT (500);
GO

IF COL_LENGTH('dbo.TenantLimits', 'DailyReviseCap') IS NULL
    ALTER TABLE dbo.TenantLimits ADD DailyReviseCap INT NOT NULL CONSTRAINT DF_TenantLimits_DailyReviseCap DEFAULT (1000);
GO

IF COL_LENGTH('dbo.TenantLimits', 'DailyRelistCap') IS NULL
    ALTER TABLE dbo.TenantLimits ADD DailyRelistCap INT NOT NULL CONSTRAINT DF_TenantLimits_DailyRelistCap DEFAULT (50);
GO

IF COL_LENGTH('dbo.TenantLimits', 'DailyDelistCap') IS NULL
    ALTER TABLE dbo.TenantLimits ADD DailyDelistCap INT NOT NULL CONSTRAINT DF_TenantLimits_DailyDelistCap DEFAULT (100);
GO
