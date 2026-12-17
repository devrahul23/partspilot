-- ============================================================================
-- Migration 006: Shared eBay Taxonomy Fitment & Metadata Condition Policy Cache
-- Idempotent SQL Server script (safe to re-run in SSMS).
-- Prevents per-row live calls against eBay's 5,000 calls/day Taxonomy & Metadata limits.
-- ============================================================================

IF OBJECT_ID(N'dbo.FitmentCompatibilityCacheEntries', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.FitmentCompatibilityCacheEntries (
        CacheId        UNIQUEIDENTIFIER   NOT NULL CONSTRAINT PK_FitmentCompatibilityCacheEntries PRIMARY KEY,
        CategoryTreeId NVARCHAR(16)       NOT NULL CONSTRAINT DF_FitmentCache_TreeId DEFAULT (N'100'),
        CategoryId     NVARCHAR(32)       NOT NULL,
        PropertyName   NVARCHAR(64)       NOT NULL,
        FilterHash     NVARCHAR(64)       NOT NULL,
        FilterJson     NVARCHAR(MAX)      NOT NULL CONSTRAINT DF_FitmentCache_FilterJson DEFAULT (N'{}'),
        ValuesJson     NVARCHAR(MAX)      NOT NULL CONSTRAINT DF_FitmentCache_ValuesJson DEFAULT (N'[]'),
        FetchedAt      DATETIMEOFFSET(7)  NOT NULL,
        ExpiresAt      DATETIMEOFFSET(7)  NOT NULL
    );

    CREATE UNIQUE INDEX UX_FitmentCache_Lookup
        ON dbo.FitmentCompatibilityCacheEntries (CategoryTreeId, CategoryId, PropertyName, FilterHash);

    CREATE INDEX IX_FitmentCache_ExpiresAt
        ON dbo.FitmentCompatibilityCacheEntries (ExpiresAt);
END;
GO

IF OBJECT_ID(N'dbo.CategoryConditionPolicyCacheEntries', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CategoryConditionPolicyCacheEntries (
        CacheId                UNIQUEIDENTIFIER  NOT NULL CONSTRAINT PK_CategoryConditionPolicyCacheEntries PRIMARY KEY,
        MarketplaceId          NVARCHAR(32)      NOT NULL CONSTRAINT DF_ConditionCache_Mp DEFAULT (N'EBAY_MOTORS_US'),
        CategoryId             NVARCHAR(32)      NOT NULL,
        ItemConditionRequired  BIT               NOT NULL CONSTRAINT DF_ConditionCache_Req DEFAULT (1),
        AllowedConditionsJson  NVARCHAR(MAX)     NOT NULL CONSTRAINT DF_ConditionCache_Json DEFAULT (N'[]'),
        FetchedAt              DATETIMEOFFSET(7) NOT NULL,
        ExpiresAt              DATETIMEOFFSET(7) NOT NULL
    );

    CREATE UNIQUE INDEX UX_ConditionPolicyCache_Lookup
        ON dbo.CategoryConditionPolicyCacheEntries (MarketplaceId, CategoryId);

    CREATE INDEX IX_ConditionPolicyCache_ExpiresAt
        ON dbo.CategoryConditionPolicyCacheEntries (ExpiresAt);
END;
GO
