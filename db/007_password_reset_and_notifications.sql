-- Password Reset Tokens + Workspace Email Notification Settings (SQL Server / Azure SQL)
-- Safe to run repeatedly (idempotent).

SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.PasswordResetTokens', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PasswordResetTokens (
        PasswordResetTokenId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
        TenantId             UNIQUEIDENTIFIER NOT NULL,
        UserId               UNIQUEIDENTIFIER NOT NULL,
        TokenHash            NVARCHAR(128) NOT NULL UNIQUE,
        ExpiresAt            DATETIMEOFFSET(7) NOT NULL,
        UsedAt               DATETIMEOFFSET(7) NULL,
        CreatedAt            DATETIMEOFFSET(7) NOT NULL,
        CONSTRAINT FK_PasswordResetTokens_Users FOREIGN KEY (TenantId, UserId) REFERENCES dbo.Users(TenantId, UserId)
    );
    CREATE INDEX IX_PasswordResetTokens_User_Expires ON dbo.PasswordResetTokens (UserId, ExpiresAt);
END
GO

IF OBJECT_ID(N'dbo.WorkspaceNotificationSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WorkspaceNotificationSettings (
        TenantId                  UNIQUEIDENTIFIER NOT NULL PRIMARY KEY REFERENCES dbo.Tenants(TenantId),
        EnableListingChangeEmails BIT NOT NULL DEFAULT 1,
        NotifyOnCreate            BIT NOT NULL DEFAULT 1,
        NotifyOnEdit              BIT NOT NULL DEFAULT 1,
        NotifyOnDelist            BIT NOT NULL DEFAULT 1,
        NotifyOnRelist            BIT NOT NULL DEFAULT 1,
        NotifyOnBulkSummary       BIT NOT NULL DEFAULT 1,
        RecipientEmails           NVARCHAR(1000) NULL,
        CreatedAt                 DATETIMEOFFSET(7) NOT NULL,
        UpdatedAt                 DATETIMEOFFSET(7) NOT NULL
    );
END
GO

IF OBJECT_ID(N'security.TenantIsolationPolicy', N'SP') IS NOT NULL
   AND NOT EXISTS (
       SELECT 1
       FROM sys.security_predicates sp
       WHERE sp.object_id = OBJECT_ID(N'security.TenantIsolationPolicy')
         AND sp.target_object_id = OBJECT_ID(N'dbo.WorkspaceNotificationSettings')
   )
BEGIN
    ALTER SECURITY POLICY security.TenantIsolationPolicy
        ADD FILTER PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.WorkspaceNotificationSettings,
        ADD BLOCK  PREDICATE security.fn_TenantAccessPredicate(TenantId) ON dbo.WorkspaceNotificationSettings;
END
GO
