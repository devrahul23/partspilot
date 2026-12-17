using System.Text.Json;
using Relister.Application.Abstractions;

namespace Relister.Integrations.Ebay.Clients;

/// <summary>
/// Thread-safe sliding-window rate throttle enforcing eBay Media API POST burst limit
/// (50 POST requests per 5 seconds, configurable via Ebay:Limits).
/// </summary>
public sealed class MediaPostRateThrottle
{
    private readonly int _maxRequests;
    private readonly TimeSpan _window;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Queue<DateTimeOffset> _timestamps = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MediaPostRateThrottle(
        int maxRequests = 50,
        TimeSpan? window = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _maxRequests = Math.Max(1, maxRequests);
        _window = window ?? TimeSpan.FromSeconds(5);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    public int MaxRequests => _maxRequests;
    public TimeSpan Window => _window;

    public async Task WaitForSlotAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan waitTime;
            await _gate.WaitAsync(ct);
            try
            {
                var now = _utcNow();
                while (_timestamps.Count > 0 && now - _timestamps.Peek() >= _window)
                {
                    _timestamps.Dequeue();
                }

                if (_timestamps.Count < _maxRequests)
                {
                    _timestamps.Enqueue(now);
                    return;
                }

                waitTime = _window - (now - _timestamps.Peek());
                if (waitTime < TimeSpan.FromMilliseconds(10))
                {
                    waitTime = TimeSpan.FromMilliseconds(10);
                }
            }
            finally
            {
                _gate.Release();
            }

            await _delay(waitTime, ct);
        }
    }
}

/// <summary>
/// Live eBay Media API (apim.ebay.com), Sell Metadata API (condition &amp; parts-compatibility policies),
/// Commerce Taxonomy API (EBAY_MOTORS_US tree 100 vehicle fitment values), and Developer Analytics API (rate limits).
/// </summary>
internal sealed class EbayMediaAndMetadataClient
{
    private readonly HttpClient _http;
    private readonly EbayIntegrationOptions _options;
    private readonly MediaPostRateThrottle _mediaThrottle;

    public EbayMediaAndMetadataClient(HttpClient http, EbayIntegrationOptions options, MediaPostRateThrottle mediaThrottle)
    {
        _http = http;
        _options = options;
        _mediaThrottle = mediaThrottle;
    }

    /// <summary>
    /// Official Media API endpoint: POST https://apim.ebay.com/commerce/media/v1_beta/image/create_image_from_url
    /// Throttled to 50 POST requests / 5 seconds per eBay API Call Limits.
    /// </summary>
    public async Task<EbayMediaUploadResult> CreateImageFromUrlAsync(string accessToken, string sourceImageUrl, CancellationToken ct)
    {
        await _mediaThrottle.WaitForSlotAsync(ct);

        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Post,
            $"{_options.MediaBaseUrl}/commerce/media/v1_beta/image/create_image_from_url",
            accessToken,
            null,
            new { imageUrl = sourceImageUrl });

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var (_, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(resp.StatusCode, body);
            throw new InvalidOperationException($"eBay Media API createImageFromUrl failed ({code}): {msg}");
        }

        string? hostedUrl = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("imageUrl", out var uEl))
                {
                    hostedUrl = uEl.GetString();
                }
            }
            catch
            {
                // 201 Created may return an empty body with Location header only.
            }
        }

        return new EbayMediaUploadResult(
            ImageUrl: hostedUrl,
            LocationHeader: resp.Headers.Location?.ToString(),
            HttpStatusCode: (int)resp.StatusCode);
    }

    /// <summary>
    /// Official Sell Metadata API: GET /sell/metadata/v1/marketplace/{marketplace_id}/get_item_condition_policies
    /// </summary>
    public async Task<EbayCategoryConditionPolicy?> GetItemConditionPolicyAsync(
        string accessToken,
        string marketplaceId,
        string categoryId,
        CancellationToken ct)
    {
        var filter = Uri.EscapeDataString($"categoryIds:{{{categoryId}}}");
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/metadata/v1/marketplace/{Uri.EscapeDataString(marketplaceId)}/get_item_condition_policies?filter={filter}",
            accessToken,
            marketplaceId);

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("itemConditionPolicies", out var policies)
            || policies.ValueKind != JsonValueKind.Array
            || policies.GetArrayLength() == 0)
        {
            return null;
        }

        var first = policies[0];
        var required = first.TryGetProperty("itemConditionRequired", out var reqEl) && reqEl.GetBoolean();
        var allowed = new List<EbayConditionOption>();
        if (first.TryGetProperty("itemConditions", out var conds) && conds.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in conds.EnumerateArray())
            {
                var cid = c.TryGetProperty("conditionId", out var idEl) ? idEl.GetString() : null;
                var desc = c.TryGetProperty("conditionDescription", out var dEl) ? dEl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(cid))
                {
                    allowed.Add(new EbayConditionOption(cid, desc));
                }
            }
        }

        return new EbayCategoryConditionPolicy(marketplaceId, categoryId, required, allowed);
    }

    /// <summary>
    /// Official Sell Metadata API: GET /sell/metadata/v1/marketplace/{marketplace_id}/get_automotive_parts_compatibility_policies
    /// Confirms whether a leaf category supports parts compatibility (SPECIFICATIONS / ASSEMBLY).
    /// </summary>
    public async Task<EbayCompatibilityPolicy?> GetAutomotivePartsCompatibilityPolicyAsync(
        string accessToken,
        string marketplaceId,
        string categoryId,
        CancellationToken ct)
    {
        var filter = Uri.EscapeDataString($"categoryIds:{{{categoryId}}}");
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/metadata/v1/marketplace/{Uri.EscapeDataString(marketplaceId)}/get_automotive_parts_compatibility_policies?filter={filter}",
            accessToken,
            marketplaceId);

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("automotivePartsCompatibilityPolicies", out var policies)
            || policies.ValueKind != JsonValueKind.Array
            || policies.GetArrayLength() == 0)
        {
            return null;
        }

        var first = policies[0];
        var compatType = first.TryGetProperty("compatibilityBasedOn", out var cbEl)
            ? cbEl.GetString() ?? "SPECIFICATIONS"
            : "SPECIFICATIONS";
        return new EbayCompatibilityPolicy(marketplaceId, categoryId, compatType);
    }

    /// <summary>
    /// Official Commerce Taxonomy API: GET /commerce/taxonomy/v1/category_tree/{category_tree_id}/get_compatibility_property_values
    /// Use categoryTreeId = "100" for EBAY_MOTORS_US. Results MUST be cached in SQL (5,000 calls/day limit).
    /// </summary>
    public async Task<EbayCompatibilityValuesResult> GetCompatibilityPropertyValuesAsync(
        string accessToken,
        string categoryTreeId,
        string categoryId,
        string compatibilityProperty,
        IReadOnlyDictionary<string, string>? filter,
        CancellationToken ct)
    {
        var query = $"category_id={Uri.EscapeDataString(categoryId)}&compatibility_property={Uri.EscapeDataString(compatibilityProperty)}";
        if (filter is { Count: > 0 })
        {
            var filterExpr = string.Join(",", filter.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}:{kv.Value}"));
            query += $"&filter={Uri.EscapeDataString(filterExpr)}";
        }

        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/commerce/taxonomy/v1/category_tree/{Uri.EscapeDataString(categoryTreeId)}/get_compatibility_property_values?{query}",
            accessToken,
            marketplaceId: null);

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new EbayCompatibilityValuesResult(categoryTreeId, categoryId, compatibilityProperty, Array.Empty<string>());
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var values = new List<string>();
        if (doc.RootElement.TryGetProperty("compatibilityPropertyValues", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.TryGetProperty("value", out var vEl) && !string.IsNullOrWhiteSpace(vEl.GetString()))
                {
                    values.Add(vEl.GetString()!);
                }
            }
        }

        return new EbayCompatibilityValuesResult(categoryTreeId, categoryId, compatibilityProperty, values);
    }

    /// <summary>
    /// Official Developer Analytics API: GET /developer/analytics/v1_beta/rate_limit/
    /// </summary>
    public async Task<IReadOnlyList<EbayRateLimitEntry>> GetRateLimitsAsync(string accessToken, string? apiName, CancellationToken ct)
    {
        var url = $"{_options.ApiBaseUrl}/developer/analytics/v1_beta/rate_limit/";
        if (!string.IsNullOrWhiteSpace(apiName))
        {
            url += $"?api_name={Uri.EscapeDataString(apiName)}";
        }

        using var req = EbayHttpHelpers.CreateAuthorizedRequest(HttpMethod.Get, url, accessToken, marketplaceId: null);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return Array.Empty<EbayRateLimitEntry>();

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var entries = new List<EbayRateLimitEntry>();
        if (!doc.RootElement.TryGetProperty("rateLimits", out var limits) || limits.ValueKind != JsonValueKind.Array)
        {
            return entries;
        }

        foreach (var lim in limits.EnumerateArray())
        {
            var name = lim.TryGetProperty("apiName", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
            if (!lim.TryGetProperty("resources", out var resources) || resources.ValueKind != JsonValueKind.Array) continue;

            foreach (var res in resources.EnumerateArray())
            {
                var resName = res.TryGetProperty("name", out var rEl) ? rEl.GetString() ?? string.Empty : string.Empty;
                if (!res.TryGetProperty("rates", out var rates) || rates.ValueKind != JsonValueKind.Array) continue;

                foreach (var rate in rates.EnumerateArray())
                {
                    var limit = rate.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out var l) ? l : 0;
                    var remaining = rate.TryGetProperty("remaining", out var remEl) && remEl.TryGetInt32(out var rem) ? rem : 0;
                    var window = rate.TryGetProperty("timeWindow", out var wEl) && wEl.TryGetInt32(out var w) ? w : 0;
                    DateTimeOffset? reset = rate.TryGetProperty("reset", out var resetEl) && DateTimeOffset.TryParse(resetEl.GetString(), out var dt)
                        ? dt
                        : null;
                    entries.Add(new EbayRateLimitEntry(name, resName, limit, remaining, window, reset));
                }
            }
        }

        return entries;
    }

    /// <summary>
    /// Official Commerce Taxonomy API: GET /commerce/taxonomy/v1/category_tree/{category_tree_id}/get_category_suggestions?q={query}
    /// Use treeId "0" for EBAY_US (including Parts &amp; Accessories) or "100" for EBAY_MOTORS_US.
    /// </summary>
    public async Task<IReadOnlyList<EbayCategorySuggestion>> GetCategorySuggestionsAsync(
        string accessToken,
        string query,
        string categoryTreeId,
        CancellationToken ct)
    {
        var tree = string.IsNullOrWhiteSpace(categoryTreeId) ? "0" : categoryTreeId.Trim();
        var url = $"{_options.ApiBaseUrl}/commerce/taxonomy/v1/category_tree/{Uri.EscapeDataString(tree)}/get_category_suggestions?q={Uri.EscapeDataString(query)}";
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(HttpMethod.Get, url, accessToken, marketplaceId: null);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return Array.Empty<EbayCategorySuggestion>();

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<EbayCategorySuggestion>();

        using var doc = JsonDocument.Parse(body);
        var list = new List<EbayCategorySuggestion>();
        if (!doc.RootElement.TryGetProperty("categorySuggestions", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var el in arr.EnumerateArray())
        {
            if (!el.TryGetProperty("category", out var cat)) continue;
            var id = cat.TryGetProperty("categoryId", out var idEl) ? idEl.GetString() : null;
            var name = cat.TryGetProperty("categoryName", out var nEl) ? nEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;

            var ancestors = new List<string>();
            if (el.TryGetProperty("categoryTreeNodeAncestors", out var anc) && anc.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in anc.EnumerateArray().OrderBy(x => x.TryGetProperty("categoryTreeNodeLevel", out var lvl) ? lvl.GetInt32() : 99))
                {
                    if (a.TryGetProperty("categoryName", out var an) && !string.IsNullOrWhiteSpace(an.GetString()))
                    {
                        ancestors.Add(an.GetString()!);
                    }
                }
            }

            ancestors.Add(name);
            list.Add(new EbayCategorySuggestion(id, name, tree, string.Join(" > ", ancestors)));
        }

        return list;
    }

    /// <summary>
    /// Official Commerce Taxonomy API: GET /commerce/taxonomy/v1/category_tree/{category_tree_id}/get_item_aspects_for_category
    /// Returns required and recommended C:* Item Specifics for a target US Motors leaf category.
    /// </summary>
    public async Task<IReadOnlyList<EbayCategoryAspect>> GetItemAspectsForCategoryAsync(
        string accessToken,
        string categoryTreeId,
        string categoryId,
        CancellationToken ct)
    {
        var tree = string.IsNullOrWhiteSpace(categoryTreeId) ? "100" : categoryTreeId.Trim();
        var url = $"{_options.ApiBaseUrl}/commerce/taxonomy/v1/category_tree/{Uri.EscapeDataString(tree)}/get_item_aspects_for_category?category_id={Uri.EscapeDataString(categoryId.Trim())}";
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(HttpMethod.Get, url, accessToken, marketplaceId: null);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return Array.Empty<EbayCategoryAspect>();

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<EbayCategoryAspect>();

        using var doc = JsonDocument.Parse(body);
        var list = new List<EbayCategoryAspect>();
        if (!doc.RootElement.TryGetProperty("aspects", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var el in arr.EnumerateArray())
        {
            var name = el.TryGetProperty("localizedAspectName", out var nEl) ? nEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name)) continue;

            var required = false;
            var usage = "OPTIONAL";
            if (el.TryGetProperty("aspectConstraint", out var con))
            {
                if (con.TryGetProperty("aspectRequired", out var reqEl) && reqEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    required = reqEl.GetBoolean();
                if (con.TryGetProperty("aspectUsage", out var useEl) && !string.IsNullOrWhiteSpace(useEl.GetString()))
                    usage = useEl.GetString()!;
            }

            var samples = new List<string>();
            if (el.TryGetProperty("aspectValues", out var vals) && vals.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in vals.EnumerateArray().Take(8))
                {
                    if (v.TryGetProperty("localizedValue", out var lv) && !string.IsNullOrWhiteSpace(lv.GetString()))
                        samples.Add(lv.GetString()!);
                }
            }

            list.Add(new EbayCategoryAspect(name, required, usage, samples));
        }

        return list;
    }
}
