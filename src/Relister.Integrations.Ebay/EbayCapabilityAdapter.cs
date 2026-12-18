using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Application.Services;
using Relister.Domain.Enums;
using Relister.Integrations.Ebay.Clients;

namespace Relister.Integrations.Ebay;

public sealed class EbayRateLimitOptions
{
    public int FeedApiDailyLimit { get; set; } = 100_000;
    public int InventoryApiDailyLimit { get; set; } = 2_000_000;
    public int TradingApiDailyLimit { get; set; } = 5_000;
    public int TaxonomyApiDailyLimit { get; set; } = 5_000;
    public int MetadataApiDailyLimit { get; set; } = 5_000;
    public int LmsFxDefaultDailyCalls { get; set; } = 5_000;
    public int MediaImageDailyLimit { get; set; } = 200_000;
    public int MediaDocumentDailyLimit { get; set; } = 1_000_000;
    public int MediaVideoDailyLimit { get; set; } = 5_000;
    public int MediaPostBurstCount { get; set; } = 50;
    public int MediaPostBurstWindowSeconds { get; set; } = 5;
    public long SellerHubMaxFileSizeBytes { get; set; } = 15_623_782; // 14.9 MB
    public int SellerHubMaxLines { get; set; } = 150_000;
    public long LmsMaxFileSizeBytes { get; set; } = 15_728_640; // 15 MB
    public int FitmentCacheTtlHours { get; set; } = 168; // 7 days
    public int ConditionPolicyCacheTtlHours { get; set; } = 24; // 24 hours
}

public sealed class EbayIntegrationOptions
{
    public const string SectionName = "Ebay";

    /// <summary>
    /// Keep true until eBay Developer Sandbox credentials are configured.
    /// </summary>
    public bool UseMock { get; set; } = true;
    public string Environment { get; set; } = "Sandbox";
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string RedirectUri { get; set; } = string.Empty;
    public string Scopes { get; set; } =
        "https://api.ebay.com/oauth/api_scope " +
        "https://api.ebay.com/oauth/api_scope/sell.inventory " +
        "https://api.ebay.com/oauth/api_scope/sell.listing " +
        "https://api.ebay.com/oauth/api_scope/sell.account " +
        "https://api.ebay.com/oauth/api_scope/sell.account.readonly " +
        "https://api.ebay.com/oauth/api_scope/sell.fulfillment.readonly " +
        "https://api.ebay.com/oauth/api_scope/commerce.identity.readonly";
    public string AccountDeletionVerificationToken { get; set; } = string.Empty;
    public string AccountDeletionEndpointUrl { get; set; } = string.Empty;
    public EbayRateLimitOptions Limits { get; set; } = new();

    public bool IsProduction =>
        string.Equals(Environment, "Production", StringComparison.OrdinalIgnoreCase);

    public string OAuthBaseUrl =>
        IsProduction
            ? "https://auth.ebay.com"
            : "https://auth.sandbox.ebay.com";

    public string ApiBaseUrl =>
        IsProduction
            ? "https://api.ebay.com"
            : "https://api.sandbox.ebay.com";

    public string GraphQlBaseUrl =>
        IsProduction
            ? "https://graphqlapi.ebay.com"
            : "https://graphqlapi.sandbox.ebay.com";

    public string MediaBaseUrl =>
        IsProduction
            ? "https://apim.ebay.com"
            : "https://apim.sandbox.ebay.com";
}

/// <summary>
/// Implements eBay Marketplace Account Deletion endpoint challenge validation:
/// SHA-256(challengeCode + verificationToken + endpointUrl) -> lowercase hex.
/// </summary>
public static class EbayAccountDeletionChallengeHelper
{
    public static string ComputeChallengeResponse(string challengeCode, string verificationToken, string endpointUrl)
    {
        if (string.IsNullOrWhiteSpace(challengeCode))
            throw new ArgumentException("Challenge code is required.", nameof(challengeCode));
        if (string.IsNullOrWhiteSpace(verificationToken))
            throw new InvalidOperationException("eBay AccountDeletionVerificationToken is not configured.");
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new InvalidOperationException("eBay AccountDeletionEndpointUrl is not configured.");

        var payload = challengeCode + verificationToken + endpointUrl;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash);
    }
}

/// <summary>
/// Production-ready route-aware eBay capability adapter.
/// Uses MockEbayListingOperations when UseMock=true, and live eBay REST/GraphQL/Sell Feed clients
/// when Sandbox or Production credentials are configured.
/// </summary>
public sealed class EbayCapabilityAdapter : IEbayListingOperations
{
    private sealed record CachedToken(EbayOAuthTokenResult Result, DateTimeOffset ExpiresAtUtc);
    private sealed record CachedPolicies(EbayBusinessPoliciesResult Result, DateTimeOffset ExpiresAtUtc);
    private sealed record CachedImage(string ResolvedUrl, DateTimeOffset ExpiresAtUtc);

    // Process-wide caches eliminate redundant OAuth refreshes, Sell Account policy lookups,
    // and duplicate Media API EPS uploads across bulk CSV/Excel rows (cuts HTTP calls/row from ~12 down to ~4).
    private static readonly ConcurrentDictionary<string, CachedToken> TokenCache = new();
    private static readonly ConcurrentDictionary<string, CachedPolicies> PolicyCache = new();
    private static readonly ConcurrentDictionary<string, CachedImage> ImageCache = new();

    private readonly EbayIntegrationOptions _options;
    private readonly HttpClient _http;
    private readonly MockEbayListingOperations _mock;
    private readonly ILogger<EbayCapabilityAdapter> _logger;
    private readonly EbaySellInventoryClient _inventoryClient;
    private readonly EbayGraphQlListingClient _graphQlClient;
    private readonly EbayTradingApiClient _tradingClient;
    private readonly EbaySellFulfillmentClient _fulfillmentClient;
    private readonly EbaySellFeedClient _sellFeedClient;
    private readonly EbayIdentityAndAccountClient _identityAndAccountClient;
    private readonly EbayMediaAndMetadataClient _mediaAndMetadataClient;

    public EbayCapabilityAdapter(
        IOptions<EbayIntegrationOptions> options,
        HttpClient http,
        MockEbayListingOperations mock,
        ILogger<EbayCapabilityAdapter> logger,
        MediaPostRateThrottle? mediaThrottle = null)
    {
        _options = options.Value;
        _http = http;
        _mock = mock;
        _logger = logger;
        _inventoryClient = new EbaySellInventoryClient(http, _options);
        _graphQlClient = new EbayGraphQlListingClient(http, _options);
        _tradingClient = new EbayTradingApiClient(http, _options);
        _fulfillmentClient = new EbaySellFulfillmentClient(http, _options);
        _sellFeedClient = new EbaySellFeedClient(http, _options);
        _identityAndAccountClient = new EbayIdentityAndAccountClient(http, _options);
        _mediaAndMetadataClient = new EbayMediaAndMetadataClient(
            http,
            _options,
            mediaThrottle ?? new MediaPostRateThrottle(_options.Limits.MediaPostBurstCount, TimeSpan.FromSeconds(_options.Limits.MediaPostBurstWindowSeconds)));
    }

    public string BuildAuthorizationUrl(string state, string redirectUri)
    {
        if (_options.UseMock)
        {
            return _mock.BuildAuthorizationUrl(state, redirectUri);
        }

        // In live eBay mode, eBay OAuth expects the configured RuName in redirect_uri (not the browser URL).
        var ruNameOrUri = !string.IsNullOrWhiteSpace(_options.RedirectUri) ? _options.RedirectUri : redirectUri;
        return $"{_options.OAuthBaseUrl}/oauth2/authorize" +
               $"?client_id={Uri.EscapeDataString(_options.ClientId)}" +
               $"&response_type=code" +
               $"&redirect_uri={Uri.EscapeDataString(ruNameOrUri)}" +
               $"&scope={Uri.EscapeDataString(_options.Scopes)}" +
               $"&state={Uri.EscapeDataString(state)}";
    }

    public string? BuildListingUrl(string ebayItemId)
    {
        if (string.IsNullOrWhiteSpace(ebayItemId)) return null;
        var trimmed = ebayItemId.Trim();
        if (!trimmed.All(char.IsDigit)) return null;

        var host = _options.IsProduction ? "https://www.ebay.com" : "https://www.sandbox.ebay.com";
        return $"{host}/itm/{trimmed}";
    }

    public async Task<EbayOAuthTokenResult> ExchangeAuthorizationCodeAsync(string code, string redirectUri, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.ExchangeAuthorizationCodeAsync(code, redirectUri, ct);
        }

        var ruNameOrUri = !string.IsNullOrWhiteSpace(_options.RedirectUri) ? _options.RedirectUri : redirectUri;
        return await PostTokenRequestAsync(
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = ruNameOrUri
            },
            existingRefreshToken: null,
            ct);
    }

    public async Task<EbayOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.RefreshAccessTokenAsync(refreshToken, ct);
        }

        if (string.IsNullOrWhiteSpace(refreshToken) || refreshToken.StartsWith("mock-refresh-", StringComparison.OrdinalIgnoreCase))
        {
            throw new RelistWorkflowException(
                "EBAY_MOCK_TOKEN_IN_LIVE_MODE",
                "Your connected eBay account was saved in Mock mode. Go to eBay Account, click Disconnect, and connect your live eBay Sandbox account.",
                400);
        }

        var cacheKey = ComputeCacheKey($"{_options.Environment}|{_options.ClientId}|{refreshToken}");
        if (TokenCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cached.Result;
        }

        // Omit 'scope' on refresh_token grant so eBay refreshes with the exact scopes originally granted by the seller.
        // Passing _options.Scopes would cause 'invalid_scope' whenever a new scope is added after the seller connected.
        var fresh = await PostTokenRequestAsync(
            new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            },
            existingRefreshToken: refreshToken,
            ct);

        // eBay OAuth access tokens live ~2 hours; cache until 5 minutes before expiry (max 90m)
        var maxExpiry = DateTimeOffset.UtcNow.AddMinutes(90);
        var cacheUntil = fresh.AccessTokenExpiresAt.AddMinutes(-5);
        if (cacheUntil > maxExpiry) cacheUntil = maxExpiry;
        if (cacheUntil > DateTimeOffset.UtcNow.AddSeconds(30))
        {
            TokenCache[cacheKey] = new CachedToken(fresh, cacheUntil);
        }
        return fresh;
    }

    public Task RevokeTokenAsync(string refreshToken, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            TokenCache.TryRemove(ComputeCacheKey($"{_options.Environment}|{_options.ClientId}|{refreshToken}"), out _);
        }
        return _options.UseMock ? _mock.RevokeTokenAsync(refreshToken, ct) : Task.CompletedTask;
    }

    public async Task<EbayBusinessPoliciesResult> GetBusinessPoliciesAsync(string accessToken, string marketplaceId, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.GetBusinessPoliciesAsync(accessToken, marketplaceId, ct);
        }

        var cacheKey = ComputeCacheKey($"{_options.Environment}|{marketplaceId}|{accessToken}");
        if (PolicyCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cached.Result;
        }

        var policies = await _identityAndAccountClient.GetBusinessPoliciesAsync(accessToken, marketplaceId, ct);
        if (policies.FulfillmentPolicies.Count > 0 || policies.PaymentPolicies.Count > 0 || policies.ReturnPolicies.Count > 0)
        {
            PolicyCache[cacheKey] = new CachedPolicies(policies, DateTimeOffset.UtcNow.AddMinutes(15));
        }
        return policies;
    }

    private static string ComputeCacheKey(string raw) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    public Task<EbaySellerBootstrapResult> EnsureSellerSetupAsync(string accessToken, CancellationToken ct) =>
        _options.UseMock
            ? _mock.EnsureSellerSetupAsync(accessToken, ct)
            : _identityAndAccountClient.EnsureSellerSetupAsync(accessToken, ct);

    public async Task<IReadOnlyList<EbaySyncedListing>> SyncListingsAsync(string accessToken, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.SyncListingsAsync(accessToken, ct);
        }

        // Run Trading API (GetMyeBaySelling), Sell Inventory batch items, and GraphQL Listing API (with fast 5s timeout)
        // in PARALLEL, then cross-join by SKU in memory to eliminate 95%+ of individual GET /offer?sku=... calls!
        var rawInvTask = SafeSyncAsync(
            () => _inventoryClient.FetchRawInventoryItemsAsync(accessToken, ct),
            Array.Empty<EbaySellInventoryClient.ParsedInventoryItem>(),
            "eBay Sell Inventory batch item fetch");

        var tradingTask = SafeSyncAsync(
            () => _tradingClient.GetMyeBaySellingAsync(accessToken, ct),
            Array.Empty<EbaySyncedListing>(),
            "eBay Trading API GetMyeBaySelling sync");

        var gqlTask = SafeSyncAsync(
            async () =>
            {
                using var gqlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                gqlCts.CancelAfter(TimeSpan.FromSeconds(5));
                return await _graphQlClient.SyncSellerListingsAsync(accessToken, gqlCts.Token);
            },
            Array.Empty<EbaySyncedListing>(),
            "eBay GraphQL Listing API sync");

        await Task.WhenAll(rawInvTask, tradingTask, gqlTask);

        var rawInvItems = rawInvTask.Result;
        var tradingItems = tradingTask.Result;
        var gqlItems = gqlTask.Result;

        // Index Trading & GraphQL items by SKU so Inventory hydration skips per-SKU GET /offer round trips
        var skuLookup = new Dictionary<string, EbaySyncedListing>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in gqlItems)
        {
            if (!string.IsNullOrWhiteSpace(item.Sku)) skuLookup[item.Sku] = item;
        }
        foreach (var item in tradingItems)
        {
            if (!string.IsNullOrWhiteSpace(item.Sku)) skuLookup[item.Sku] = item;
        }

        var invItems = await SafeSyncAsync(
            () => _inventoryClient.HydrateInventoryListingsAsync(accessToken, rawInvItems, skuLookup, ct),
            Array.Empty<EbaySyncedListing>(),
            "eBay Sell Inventory hydration");

        var merged = new Dictionary<string, EbaySyncedListing>(StringComparer.Ordinal);
        foreach (var item in tradingItems) merged[item.EbayItemId] = item;
        foreach (var item in gqlItems) merged[item.EbayItemId] = item;
        foreach (var item in invItems) merged[item.EbayItemId] = item;
        return merged.Values.ToList();
    }

    private async Task<T> SafeSyncAsync<T>(Func<Task<T>> action, T fallback, string label)
    {
        try
        {
            return await action();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Label} returned an error; continuing with remaining routes.", label);
            return fallback;
        }
    }

    public Task<IReadOnlyList<EbaySoldLineItem>> GetRecentSoldLineItemsAsync(string accessToken, DateTimeOffset sinceUtc, CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetRecentSoldLineItemsAsync(accessToken, sinceUtc, ct)
            : _fulfillmentClient.GetRecentSoldLineItemsAsync(accessToken, sinceUtc, ct);

    public Task<IReadOnlyList<EbayOrderDto>> GetRecentOrdersAsync(string accessToken, DateTimeOffset sinceUtc, int limit, CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetRecentOrdersAsync(accessToken, sinceUtc, limit, ct)
            : _fulfillmentClient.GetRecentOrdersAsync(accessToken, sinceUtc, limit, ct);

    public Task<EbayObservedState> GetCurrentListingStateAsync(string accessToken, string ebayItemId, EbayManagementSource source, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return _mock.GetCurrentListingStateAsync(accessToken, ebayItemId, source, ct);
        }

        return source switch
        {
            EbayManagementSource.InventoryApi => _inventoryClient.GetOfferStateBySkuAsync(accessToken, ebayItemId, ct),
            EbayManagementSource.TradingApi or EbayManagementSource.ThirdPartyTool => _tradingClient.GetItemStateAsync(accessToken, ebayItemId, ct),
            _ => _graphQlClient.GetListingStateAsync(accessToken, ebayItemId, ct)
        };
    }

    public async Task<EbayActionResult> CreateListingOnEbayAsync(string accessToken, EbayCreateListingCommand command, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.CreateListingOnEbayAsync(accessToken, command, ct);
        }

        var hostedImages = await EnsureEbayHostedImagesAsync(accessToken, command.ImageUrls, ct);
        var effectiveCmd = command with { ImageUrls = hostedImages };
        return await _inventoryClient.CreateAndPublishAsync(accessToken, effectiveCmd, ct);
    }

    public async Task<IReadOnlyDictionary<string, EbayActionResult>> BulkCreateListingsOnEbayAsync(
        string accessToken,
        IReadOnlyList<EbayCreateListingCommand> commands,
        CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.BulkCreateListingsOnEbayAsync(accessToken, commands, ct);
        }

        if (commands.Count == 0)
        {
            return new Dictionary<string, EbayActionResult>(StringComparer.OrdinalIgnoreCase);
        }

        // Warm EPS image cache in parallel across all unique source URLs in this bulk chunk (5 concurrent)
        var uniqueExternalUrls = commands
            .SelectMany(c => c.ImageUrls)
            .Select(u => u?.Trim())
            .Where(u => !string.IsNullOrWhiteSpace(u)
                && !u!.Contains("ebayimg.com", StringComparison.OrdinalIgnoreCase)
                && !u.Contains("ebaystatic.com", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        if (uniqueExternalUrls.Count > 0)
        {
            using var imgGate = new SemaphoreSlim(5, 5);
            await Task.WhenAll(uniqueExternalUrls.Select(async url =>
            {
                await imgGate.WaitAsync(ct);
                try
                {
                    await EnsureEbayHostedImagesAsync(accessToken, [url], ct);
                }
                finally
                {
                    imgGate.Release();
                }
            }));
        }

        var enriched = new List<EbayCreateListingCommand>(commands.Count);
        foreach (var cmd in commands)
        {
            var hosted = await EnsureEbayHostedImagesAsync(accessToken, cmd.ImageUrls, ct);
            enriched.Add(cmd with { ImageUrls = hosted });
        }

        return await _inventoryClient.BulkCreateAndPublishAsync(accessToken, enriched, ct);
    }

    public async Task<EbayActionResult> ReviseListingOnEbayAsync(string accessToken, EbayReviseListingCommand command, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.ReviseListingOnEbayAsync(accessToken, command, ct);
        }

        var effectiveCmd = command;
        if (command.ImageUrls is { Count: > 0 })
        {
            var hostedImages = await EnsureEbayHostedImagesAsync(accessToken, command.ImageUrls, ct);
            effectiveCmd = command with { ImageUrls = hostedImages };
        }

        // Route strictly by management source: InventoryApi vs legacy TradingApi (Seller Hub/eLink) vs GraphQL
        return effectiveCmd.ManagementSource switch
        {
            EbayManagementSource.InventoryApi => await _inventoryClient.ReviseListingAsync(accessToken, effectiveCmd, ct),
            EbayManagementSource.TradingApi or EbayManagementSource.ThirdPartyTool => await _tradingClient.ReviseFixedPriceItemAsync(accessToken, effectiveCmd, ct),
            _ => await _graphQlClient.UpdateListingAsync(accessToken, effectiveCmd, ct)
        };
    }

    /// <summary>
    /// Re-hosts external image URLs onto eBay Picture Services (EPS) via Commerce Media API
    /// (https://i.ebayimg.com/...) so eBay's Gallery processor never flags external CDN/query-string images.
    /// Gracefully falls back to the original URL if EPS rejects a source image in Sandbox or external host.
    /// </summary>
    private async Task<IReadOnlyList<string>> EnsureEbayHostedImagesAsync(
        string accessToken,
        IReadOnlyList<string> sourceUrls,
        CancellationToken ct)
    {
        if (sourceUrls.Count == 0) return sourceUrls;

        var result = new List<string>(sourceUrls.Count);
        foreach (var rawUrl in sourceUrls)
        {
            var url = rawUrl?.Trim();
            if (string.IsNullOrWhiteSpace(url)) continue;

            if (url.Contains("ebayimg.com", StringComparison.OrdinalIgnoreCase)
                || url.Contains("ebaystatic.com", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(url);
                continue;
            }

            var imgKey = $"{_options.Environment}|{url}";
            if (ImageCache.TryGetValue(imgKey, out var cachedImg) && cachedImg.ExpiresAtUtc > DateTimeOffset.UtcNow)
            {
                result.Add(cachedImg.ResolvedUrl);
                continue;
            }

            try
            {
                var uploaded = await _mediaAndMetadataClient.CreateImageFromUrlAsync(accessToken, url, ct);
                if (!string.IsNullOrWhiteSpace(uploaded.ImageUrl))
                {
                    ImageCache[imgKey] = new CachedImage(uploaded.ImageUrl, DateTimeOffset.UtcNow.AddHours(6));
                    result.Add(uploaded.ImageUrl);
                    continue;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "eBay Media API EPS re-host skipped for {Url}; falling back to source URL.", url);
            }

            // Cache fallback for 10 min so bulk rows reusing an un-hostable URL don't stall on repeated EPS timeouts
            ImageCache[imgKey] = new CachedImage(url, DateTimeOffset.UtcNow.AddMinutes(10));
            result.Add(url);
        }

        return result;
    }

    public async Task<EbayActionResult> DelistListingOnEbayAsync(string accessToken, EbayDelistCommand command, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.DelistListingOnEbayAsync(accessToken, command, ct);
        }

        if (command.ManagementSource == EbayManagementSource.InventoryApi)
        {
            var invRes = await _inventoryClient.WithdrawOfferAsync(accessToken, command, ct);
            var needsTradingConfirm =
                long.TryParse(command.EbayItemId, out _)
                && ((invRes.Outcome == EbayRelistOutcomeKind.FailedKnown
                     && string.Equals(invRes.ErrorCode, "OFFER_NOT_FOUND", StringComparison.OrdinalIgnoreCase))
                    || (invRes.Outcome == EbayRelistOutcomeKind.Succeeded
                        && string.Equals(invRes.ErrorCode, "OFFER_ALREADY_UNPUBLISHED", StringComparison.OrdinalIgnoreCase)));

            if (needsTradingConfirm)
            {
                var tradingRes = await _tradingClient.EndFixedPriceItemAsync(accessToken, command, ct);
                if (tradingRes.Outcome == EbayRelistOutcomeKind.Succeeded)
                {
                    return tradingRes;
                }
                // If Inventory offer was already UNPUBLISHED and Trading API confirms item already ended, treat as Succeeded.
                if (string.Equals(invRes.ErrorCode, "OFFER_ALREADY_UNPUBLISHED", StringComparison.OrdinalIgnoreCase)
                    && (tradingRes.ErrorCode is "1047" or "21916799" or "21916293"
                        || (tradingRes.SanitizedErrorMessage?.Contains("already ended", StringComparison.OrdinalIgnoreCase) ?? false)
                        || (tradingRes.SanitizedErrorMessage?.Contains("has ended", StringComparison.OrdinalIgnoreCase) ?? false)))
                {
                    return invRes;
                }
                return tradingRes;
            }
            return invRes;
        }

        return command.ManagementSource switch
        {
            EbayManagementSource.TradingApi or EbayManagementSource.ThirdPartyTool => await _tradingClient.EndFixedPriceItemAsync(accessToken, command, ct),
            _ => await _graphQlClient.EndListingAsync(accessToken, command, ct)
        };
    }

    /// <summary>
    /// High-throughput concurrent Bulk Delist (10-way parallel withdraw/EndFixedPriceItem) with per-item failure isolation.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, EbayActionResult>> BulkDelistListingsOnEbayAsync(
        string accessToken,
        IReadOnlyList<EbayDelistCommand> commands,
        CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.BulkDelistListingsOnEbayAsync(accessToken, commands, ct);
        }

        var results = new ConcurrentDictionary<string, EbayActionResult>(StringComparer.OrdinalIgnoreCase);
        if (commands.Count == 0) return results;

        using var gate = new SemaphoreSlim(10);
        var tasks = commands.Select(async cmd =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var res = await DelistListingOnEbayAsync(accessToken, cmd, ct);
                results[cmd.EbayItemId] = res;
            }
            catch (Exception ex)
            {
                results[cmd.EbayItemId] = new EbayActionResult(EbayRelistOutcomeKind.FailedKnown, cmd.EbayItemId, cmd.OfferId, null, "DELIST_EXCEPTION", ex.Message);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        return results;
    }

    public Task<EbayRelistResult> RelistListingAsync(string accessToken, EbayRelistCommand command, CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return _mock.RelistListingAsync(accessToken, command, ct);
        }

        return command.ManagementSource switch
        {
            EbayManagementSource.InventoryApi => _inventoryClient.RelistViaInventoryOfferAsync(accessToken, command, ct),
            EbayManagementSource.TradingApi or EbayManagementSource.ThirdPartyTool => _tradingClient.RelistFixedPriceItemAsync(accessToken, command, ct),
            _ => _graphQlClient.RelistAsync(accessToken, command, ct)
        };
    }

    /// <summary>
    /// High-throughput concurrent Bulk Relist (10-way parallel publish/RelistFixedPriceItem) with per-item failure isolation.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, EbayRelistResult>> BulkRelistListingsOnEbayAsync(
        string accessToken,
        IReadOnlyList<EbayRelistCommand> commands,
        CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return await _mock.BulkRelistListingsOnEbayAsync(accessToken, commands, ct);
        }

        var results = new ConcurrentDictionary<string, EbayRelistResult>(StringComparer.OrdinalIgnoreCase);
        if (commands.Count == 0) return results;

        using var gate = new SemaphoreSlim(10);
        var tasks = commands.Select(async cmd =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var res = await RelistListingAsync(accessToken, cmd, ct);
                results[cmd.EbayItemId] = res;
            }
            catch (Exception ex)
            {
                results[cmd.EbayItemId] = new EbayRelistResult(EbayRelistOutcomeKind.FailedKnown, null, null, null, "RELIST_EXCEPTION", ex.Message);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        return results;
    }

    public Task<EbayObservedState> VerifyListingAsync(
        string accessToken,
        string ebayItemId,
        string? newItemId,
        string? externalTaskId,
        EbayManagementSource source,
        CancellationToken ct)
    {
        if (_options.UseMock)
        {
            return _mock.VerifyListingAsync(accessToken, ebayItemId, newItemId, externalTaskId, source, ct);
        }

        var targetId = !string.IsNullOrWhiteSpace(newItemId) ? newItemId : ebayItemId;
        return source == EbayManagementSource.InventoryApi
            ? _inventoryClient.GetOfferStateBySkuAsync(accessToken, targetId, ct)
            : _graphQlClient.GetListingStateAsync(accessToken, targetId, ct);
    }

    public Task<EbayFeedTaskStatus> SubmitCsvFeedTaskAsync(string accessToken, string csvContent, CancellationToken ct) =>
        _options.UseMock
            ? _mock.SubmitCsvFeedTaskAsync(accessToken, csvContent, ct)
            : _sellFeedClient.SubmitFxListingCsvAsync(accessToken, csvContent, ct);

    public Task<EbayFeedTaskStatus> GetCsvFeedTaskStatusAsync(string accessToken, string taskId, CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetCsvFeedTaskStatusAsync(accessToken, taskId, ct)
            : _sellFeedClient.GetTaskStatusAndResultAsync(accessToken, taskId, ct);

    public Task<EbayMediaUploadResult> CreateImageFromUrlAsync(string accessToken, string sourceImageUrl, CancellationToken ct) =>
        _options.UseMock
            ? _mock.CreateImageFromUrlAsync(accessToken, sourceImageUrl, ct)
            : _mediaAndMetadataClient.CreateImageFromUrlAsync(accessToken, sourceImageUrl, ct);

    public Task<EbayCategoryConditionPolicy?> GetItemConditionPolicyAsync(string accessToken, string marketplaceId, string categoryId, CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetItemConditionPolicyAsync(accessToken, marketplaceId, categoryId, ct)
            : _mediaAndMetadataClient.GetItemConditionPolicyAsync(accessToken, marketplaceId, categoryId, ct);

    public Task<EbayCompatibilityPolicy?> GetAutomotivePartsCompatibilityPolicyAsync(string accessToken, string marketplaceId, string categoryId, CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetAutomotivePartsCompatibilityPolicyAsync(accessToken, marketplaceId, categoryId, ct)
            : _mediaAndMetadataClient.GetAutomotivePartsCompatibilityPolicyAsync(accessToken, marketplaceId, categoryId, ct);

    public Task<EbayCompatibilityValuesResult> GetCompatibilityPropertyValuesAsync(
        string accessToken,
        string categoryTreeId,
        string categoryId,
        string compatibilityProperty,
        IReadOnlyDictionary<string, string>? filter,
        CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetCompatibilityPropertyValuesAsync(accessToken, categoryTreeId, categoryId, compatibilityProperty, filter, ct)
            : _mediaAndMetadataClient.GetCompatibilityPropertyValuesAsync(accessToken, categoryTreeId, categoryId, compatibilityProperty, filter, ct);

    public Task<IReadOnlyList<EbayRateLimitEntry>> GetRateLimitsAsync(string accessToken, string? apiName, CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetRateLimitsAsync(accessToken, apiName, ct)
            : _mediaAndMetadataClient.GetRateLimitsAsync(accessToken, apiName, ct);

    public Task<IReadOnlyList<EbayCategorySuggestion>> GetCategorySuggestionsAsync(string accessToken, string query, string categoryTreeId, CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetCategorySuggestionsAsync(accessToken, query, categoryTreeId, ct)
            : _mediaAndMetadataClient.GetCategorySuggestionsAsync(accessToken, query, categoryTreeId, ct);

    public Task<IReadOnlyList<EbayCategoryAspect>> GetItemAspectsForCategoryAsync(string accessToken, string categoryTreeId, string categoryId, CancellationToken ct) =>
        _options.UseMock
            ? _mock.GetItemAspectsForCategoryAsync(accessToken, categoryTreeId, categoryId, ct)
            : _mediaAndMetadataClient.GetItemAspectsForCategoryAsync(accessToken, categoryTreeId, categoryId, ct);

    private async Task<EbayOAuthTokenResult> PostTokenRequestAsync(
        Dictionary<string, string> form,
        string? existingRefreshToken,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
        {
            throw new InvalidOperationException("eBay ClientId/ClientSecret must be configured when Ebay:UseMock is false.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_options.ApiBaseUrl}/identity/v1/oauth2/token");
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        req.Content = new FormUrlEncodedContent(form);

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = ExtractOAuthErrorDetail(body);
            _logger.LogWarning("eBay OAuth token endpoint returned HTTP {StatusCode}: {Detail}", (int)resp.StatusCode, detail);
            throw new RelistWorkflowException(
                "EBAY_OAUTH_ERROR",
                $"eBay OAuth failed (HTTP {(int)resp.StatusCode}): {detail}. Try disconnecting and reconnecting your eBay account.",
                400);
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = root.GetProperty("access_token").GetString()!;
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? existingRefreshToken ?? string.Empty : existingRefreshToken ?? string.Empty;
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 7200;

        // Fetch real eBay Seller username/userId via Commerce Identity API
        var ebayUserId = await _identityAndAccountClient.TryFetchUserIdAsync(accessToken, ct)
            ?? "ebay-connected-seller";

        return new EbayOAuthTokenResult(
            EbayUserId: ebayUserId,
            AccessToken: accessToken,
            RefreshToken: refreshToken,
            AccessTokenExpiresAt: DateTimeOffset.UtcNow.AddSeconds(expiresIn),
            Scopes: _options.Scopes);
    }

    private static string ExtractOAuthErrorDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "Empty response from eBay OAuth.";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var err = doc.RootElement.TryGetProperty("error", out var eEl) ? eEl.GetString() : null;
            var desc = doc.RootElement.TryGetProperty("error_description", out var dEl) ? dEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(err) && !string.IsNullOrWhiteSpace(desc)) return $"{err} — {desc}";
            if (!string.IsNullOrWhiteSpace(desc)) return desc;
            if (!string.IsNullOrWhiteSpace(err)) return err;
        }
        catch
        {
            // Non-JSON error body
        }
        return body.Length > 200 ? body[..200] : body;
    }
}
