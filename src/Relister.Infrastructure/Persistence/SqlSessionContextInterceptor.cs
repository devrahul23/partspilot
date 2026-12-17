using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Relister.Application.Abstractions;

namespace Relister.Infrastructure.Persistence;

/// <summary>
/// Sets and resets SQL Server SESSION_CONTEXT('TenantId') on pooled connections
/// so SQL Row-Level Security policies never leak tenant context across requests.
/// </summary>
public sealed class SqlSessionContextInterceptor : DbConnectionInterceptor
{
    private readonly ITenantContext _tenantContext;

    public SqlSessionContextInterceptor(ITenantContext tenantContext)
    {
        _tenantContext = tenantContext;
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (connection.GetType().Name.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase))
        {
            ApplyTenantContext(connection);
        }
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (connection.GetType().Name.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase))
        {
            await ApplyTenantContextAsync(connection, cancellationToken);
        }
    }

    private void ApplyTenantContext(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "EXEC sys.sp_set_session_context @key = N'TenantId', @value = @tenantId, @read_only = 0;";
        var param = cmd.CreateParameter();
        param.ParameterName = "@tenantId";
        param.DbType = DbType.Guid;
        param.Value = _tenantContext.TenantId.HasValue ? _tenantContext.TenantId.Value : DBNull.Value;
        cmd.Parameters.Add(param);
        cmd.ExecuteNonQuery();
    }

    private async Task ApplyTenantContextAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "EXEC sys.sp_set_session_context @key = N'TenantId', @value = @tenantId, @read_only = 0;";
        var param = cmd.CreateParameter();
        param.ParameterName = "@tenantId";
        param.DbType = DbType.Guid;
        param.Value = _tenantContext.TenantId.HasValue ? _tenantContext.TenantId.Value : DBNull.Value;
        cmd.Parameters.Add(param);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
