using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Relister.Application.Abstractions;
using Relister.Domain.Entities;
using Relister.Domain.Enums;

namespace Relister.Application.Services;

/// <summary>
/// DB-backed cache service for eBay Taxonomy (5,000 calls/day) fitment values (EBAY_MOTORS_US tree 100)
/// and Sell Metadata API per-category item condition policies.
/// Never calls Taxonomy/Metadata live per CSV row; always reads from SQL cache first and refreshes only on expiry.
/// </summary>
public sealed class EbayMetadataCacheService
{
    public const string EbayMotorsUsTreeId = "100";

    private static readonly IReadOnlyList<EbayConditionOption> FallbackConditions =
    [
        new("1000", "New"),
        new("1500", "New other (see details)"),
        new("2000", "Certified - Refurbished"),
        new("2500", "Seller refurbished"),
        new("3000", "Used"),
        new("7000", "For parts or not working")
    ];

    private readonly IRelisterRepository _repo;
    private readonly IEbayListingOperations _ebay;
    private readonly ITokenVault _vault;
    private readonly IClock _clock;
    private readonly ILogger<EbayMetadataCacheService> _logger;

    public EbayMetadataCacheService(
        IRelisterRepository repo,
        IEbayListingOperations ebay,
        ITokenVault vault,
        IClock clock,
        ILogger<EbayMetadataCacheService> logger)
    {
        _repo = repo;
        _ebay = ebay;
        _vault = vault;
        _clock = clock;
        _logger = logger;
    }

    public async Task<EbayCompatibilityValuesResult> GetFitmentValuesCachedAsync(
        Guid tenantId,
        string categoryId,
        string compatibilityProperty,
        IReadOnlyDictionary<string, string>? filter,
        int cacheTtlHours = 168,
        CancellationToken ct = default)
    {
        var now = _clock.UtcNow;
        var canonicalFilter = BuildCanonicalFilter(filter);
        var filterHash = ComputeSha256Hex(canonicalFilter);

        var cached = await _repo.GetFitmentCacheAsync(EbayMotorsUsTreeId, categoryId.Trim(), compatibilityProperty.Trim(), filterHash, now, ct);
        if (cached is not null)
        {
            var cachedValues = JsonSerializer.Deserialize<List<string>>(cached.ValuesJson) ?? [];
            return new EbayCompatibilityValuesResult(EbayMotorsUsTreeId, categoryId, compatibilityProperty, cachedValues);
        }

        var accessToken = await TryGetAccessTokenAsync(tenantId, ct);
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return new EbayCompatibilityValuesResult(EbayMotorsUsTreeId, categoryId, compatibilityProperty, Array.Empty<string>());
        }

        var live = await _ebay.GetCompatibilityPropertyValuesAsync(
            accessToken,
            EbayMotorsUsTreeId,
            categoryId.Trim(),
            compatibilityProperty.Trim(),
            filter,
            ct);

        await _repo.UpsertFitmentCacheAsync(new FitmentCompatibilityCacheEntry
        {
            CacheId = Guid.NewGuid(),
            CategoryTreeId = EbayMotorsUsTreeId,
            CategoryId = categoryId.Trim(),
            PropertyName = compatibilityProperty.Trim(),
            FilterHash = filterHash,
            FilterJson = canonicalFilter,
            ValuesJson = JsonSerializer.Serialize(live.Values),
            FetchedAt = now,
            ExpiresAt = now.AddHours(Math.Max(1, cacheTtlHours))
        }, ct);

        _logger.LogInformation("Cached {Count} Taxonomy fitment values for tree={Tree}, category={Category}, property={Prop} (TTL {Ttl}h).",
            live.Values.Count, EbayMotorsUsTreeId, categoryId, compatibilityProperty, cacheTtlHours);

        return live;
    }

    public async Task<EbayCategoryConditionPolicy> GetCategoryConditionPolicyCachedAsync(
        Guid tenantId,
        string marketplaceId,
        string categoryId,
        int cacheTtlHours = 24,
        CancellationToken ct = default)
    {
        var now = _clock.UtcNow;
        var mp = string.IsNullOrWhiteSpace(marketplaceId) ? "EBAY_MOTORS_US" : marketplaceId.Trim();
        var cat = categoryId.Trim();

        var cached = await _repo.GetCategoryConditionPolicyCacheAsync(mp, cat, now, ct);
        if (cached is not null)
        {
            var allowed = JsonSerializer.Deserialize<List<EbayConditionOption>>(cached.AllowedConditionsJson) ?? [];
            return new EbayCategoryConditionPolicy(mp, cat, cached.ItemConditionRequired, allowed.Count > 0 ? allowed : FallbackConditions);
        }

        var accessToken = await TryGetAccessTokenAsync(tenantId, ct);
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            var live = await _ebay.GetItemConditionPolicyAsync(accessToken, mp, cat, ct);
            if (live is not null && live.AllowedConditions.Count > 0)
            {
                await _repo.UpsertCategoryConditionPolicyCacheAsync(new CategoryConditionPolicyCacheEntry
                {
                    CacheId = Guid.NewGuid(),
                    MarketplaceId = mp,
                    CategoryId = cat,
                    ItemConditionRequired = live.ItemConditionRequired,
                    AllowedConditionsJson = JsonSerializer.Serialize(live.AllowedConditions),
                    FetchedAt = now,
                    ExpiresAt = now.AddHours(Math.Max(1, cacheTtlHours))
                }, ct);

                return live;
            }
        }

        return new EbayCategoryConditionPolicy(mp, cat, ItemConditionRequired: true, FallbackConditions);
    }

    private async Task<string?> TryGetAccessTokenAsync(Guid tenantId, CancellationToken ct)
    {
        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        if (account is null || account.Status != EbayAccountStatus.Active) return null;

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var token = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
        return token.AccessToken;
    }

    private static string BuildCanonicalFilter(IReadOnlyDictionary<string, string>? filter)
    {
        if (filter is null || filter.Count == 0) return "{}";
        var ordered = filter
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(kv => kv.Key.Trim(), kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);
        return JsonSerializer.Serialize(ordered);
    }

    private static string ComputeSha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }
}
