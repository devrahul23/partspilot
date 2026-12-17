-- Patch for existing RelisterDb instances created from earlier 001_initial_schema.sql
-- eBay OAuth / GraphQL tokens can reach 4,000 characters; AES-256-GCM envelope wrapping requires NVARCHAR(MAX).

ALTER TABLE dbo.EbayAccounts
    ALTER COLUMN EncryptedRefreshToken NVARCHAR(MAX) NOT NULL;
GO
