using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Relister.Domain.Enums;

namespace Relister.Domain.Services;

/// <summary>
/// Computes a deterministic SHA-256 preview fingerprint so seller approval is bound
/// to the exact listing snapshot, stock policy, and quantity shown in the UI.
/// </summary>
public static class PreviewHashCalculator
{
    public static string Compute(
        Guid tenantId,
        Guid ebayAccountId,
        Guid listingId,
        string ebayItemId,
        OperationAction action,
        decimal price,
        string currency,
        int proposedQuantity,
        long listingRowVersion,
        InventoryPolicyMode policyMode,
        Guid? inventoryCsvImportId)
    {
        var canonical = string.Join(
            "|",
            tenantId.ToString("N"),
            ebayAccountId.ToString("N"),
            listingId.ToString("N"),
            ebayItemId.Trim(),
            action.ToString(),
            price.ToString("F4", CultureInfo.InvariantCulture),
            currency.Trim().ToUpperInvariant(),
            proposedQuantity.ToString(CultureInfo.InvariantCulture),
            listingRowVersion.ToString(CultureInfo.InvariantCulture),
            policyMode.ToString(),
            inventoryCsvImportId?.ToString("N") ?? "none");

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }
}
