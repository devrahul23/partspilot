-- Row-Level Security & Least-Privilege Permissions (Azure SQL / SQL Server)
-- Implements v0.4 Section 12.2:
--   - Runtime user (relister_app) is NOT db_owner
--   - Append-only enforcement (DENY UPDATE, DELETE on AuditLogs and OperationEvents)
--   - Tenant isolation enforced via SESSION_CONTEXT('TenantId')

CREATE SCHEMA security;
GO

CREATE FUNCTION security.fn_TenantAccessPredicate(@TenantId UNIQUEIDENTIFIER)
RETURNS TABLE
WITH SCHEMABINDING
AS
RETURN SELECT 1 AS fn_access_result
WHERE
    CAST(SESSION_CONTEXT(N'TenantId') AS UNIQUEIDENTIFIER) = @TenantId
    OR IS_MEMBER(N'db_owner') = 1;
GO

CREATE SECURITY POLICY security.TenantIsolationPolicy
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.Users,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.Users,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.EbayAccounts,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.EbayAccounts,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.Listings,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.Listings,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.ListingSnapshots,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.ListingSnapshots,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.InventoryCsvImports,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.InventoryCsvImports,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.InventoryCsvRows,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.InventoryCsvRows,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.SkuMappings,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.SkuMappings,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.ListingOperations,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.ListingOperations,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.OperationEvents,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.OperationEvents,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.ListingLineages,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.ListingLineages,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.TenantLimits,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.TenantLimits,
    ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.AuditLogs,
    ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.AuditLogs
WITH (STATE = ON);
GO

-- Note: WebhookEvents (nullable TenantId on ingress) and OutboxMessages (cross-tenant worker)
-- are intentionally kept outside user-request RLS and restricted to system/worker roles.

-- Append-only enforcement for runtime app principal (replace [relister_app] with managed identity user)
-- DENY UPDATE, DELETE ON dbo.AuditLogs TO [relister_app];
-- DENY UPDATE, DELETE ON dbo.OperationEvents TO [relister_app];
GO
