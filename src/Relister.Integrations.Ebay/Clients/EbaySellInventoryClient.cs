using System.Globalization;
using System.Text.Json;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Domain.Enums;

namespace Relister.Integrations.Ebay.Clients;

/// <summary>
/// Live eBay Sell Inventory API client (2M calls/day) for SKU-managed listings & US Motors fitment.
/// </summary>
internal sealed class EbaySellInventoryClient
{
    private readonly HttpClient _http;
    private readonly EbayIntegrationOptions _options;

    public EbaySellInventoryClient(HttpClient http, EbayIntegrationOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<IReadOnlyList<EbaySyncedListing>> SyncInventoryListingsAsync(string accessToken, CancellationToken ct)
    {
        var raw = await FetchRawInventoryItemsAsync(accessToken, ct);
        return await HydrateInventoryListingsAsync(
            accessToken,
            raw,
            new Dictionary<string, EbaySyncedListing>(StringComparer.OrdinalIgnoreCase),
            ct);
    }

    /// <summary>
    /// Fast 100-item batch fetch of Sell Inventory items (photos, aspects, brand, MPN, dimensions) without per-SKU HTTP calls.
    /// </summary>
    internal async Task<IReadOnlyList<ParsedInventoryItem>> FetchRawInventoryItemsAsync(string accessToken, CancellationToken ct)
    {
        var all = new List<ParsedInventoryItem>();
        const int pageSize = 100;
        const int maxPages = 20;

        for (int page = 0; page < maxPages; page++)
        {
            var offset = page * pageSize;
            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Get,
                $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item?limit={pageSize}&offset={offset}",
                accessToken);

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode || resp.StatusCode == System.Net.HttpStatusCode.NoContent) break;

            var body = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(body)) break;

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("inventoryItems", out var items)
                || items.ValueKind != JsonValueKind.Array
                || items.GetArrayLength() == 0)
            {
                break;
            }

            foreach (var item in items.EnumerateArray())
            {
                var sku = item.TryGetProperty("sku", out var skuEl) ? skuEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(sku)) continue;

                var hasProd = item.TryGetProperty("product", out var prod) && prod.ValueKind == JsonValueKind.Object;
                var title = hasProd && prod.TryGetProperty("title", out var tEl)
                    ? tEl.GetString() ?? sku
                    : sku;
                var subtitle = hasProd && prod.TryGetProperty("subtitle", out var subEl) ? subEl.GetString() : null;
                var description = hasProd && prod.TryGetProperty("description", out var descEl) ? descEl.GetString() : null;
                var prodBrand = hasProd && prod.TryGetProperty("brand", out var brEl) ? brEl.GetString() : null;
                var prodMpn = hasProd && prod.TryGetProperty("mpn", out var mpnEl) ? mpnEl.GetString() : null;

                var imageUrls = new List<string>();
                if (hasProd && prod.TryGetProperty("imageUrls", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var img in imgs.EnumerateArray())
                    {
                        var u = img.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(u)) imageUrls.Add(u);
                    }
                }

                var aspects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (hasProd && prod.TryGetProperty("aspects", out var aspObj) && aspObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in aspObj.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
                        {
                            var firstVal = prop.Value[0].GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(firstVal)) aspects[prop.Name] = firstVal;
                        }
                    }
                }

                var conditionEnum = item.TryGetProperty("condition", out var condEl) ? condEl.GetString() : null;
                var conditionId = EbayHttpHelpers.MapInventoryEnumToConditionId(conditionEnum);
                var conditionDesc = item.TryGetProperty("conditionDescription", out var cdEl) ? cdEl.GetString() : null;

                decimal? weightLbs = null, lenIn = null, widIn = null, depIn = null;
                if (item.TryGetProperty("packageWeightAndSize", out var pkg) && pkg.ValueKind == JsonValueKind.Object)
                {
                    if (pkg.TryGetProperty("weight", out var wt) && wt.TryGetProperty("value", out var wv) && wv.TryGetDecimal(out var wd))
                        weightLbs = wd;
                    if (pkg.TryGetProperty("dimensions", out var dim))
                    {
                        if (dim.TryGetProperty("length", out var le) && le.TryGetDecimal(out var lv)) lenIn = lv;
                        if (dim.TryGetProperty("width", out var we) && we.TryGetDecimal(out var wiv)) widIn = wiv;
                        if (dim.TryGetProperty("height", out var he) && he.TryGetDecimal(out var hv)) depIn = hv;
                    }
                }

                var qty = item.TryGetProperty("availability", out var av)
                    && av.TryGetProperty("shipToLocationAvailability", out var ship)
                    && ship.TryGetProperty("quantity", out var qEl)
                    ? qEl.GetInt32()
                    : 0;

                all.Add(new ParsedInventoryItem(
                    sku, title, subtitle, description, prodBrand, prodMpn,
                    imageUrls, aspects, conditionId, conditionDesc,
                    weightLbs, lenIn, widIn, depIn, qty));
            }

            if (items.GetArrayLength() < pageSize) break;
        }

        return all;
    }

    /// <summary>
    /// Cross-joins raw Sell Inventory items with GetMyeBaySelling results by SKU in memory to eliminate 95%+
    /// of individual GET /offer?sku=... round trips. Falls back to 20-way concurrent offer hydration only for
    /// SKUs not already returned by Trading API.
    /// </summary>
    internal async Task<IReadOnlyList<EbaySyncedListing>> HydrateInventoryListingsAsync(
        string accessToken,
        IReadOnlyList<ParsedInventoryItem> rawItems,
        IReadOnlyDictionary<string, EbaySyncedListing> tradingBySku,
        CancellationToken ct)
    {
        if (rawItems.Count == 0) return Array.Empty<EbaySyncedListing>();

        const int hydrationConcurrency = 20;
        var hydrated = new System.Collections.Concurrent.ConcurrentBag<EbaySyncedListing>();
        using var gate = new SemaphoreSlim(hydrationConcurrency);

        var tasks = rawItems.Select(async parsed =>
        {
            var hasTradingMatch = tradingBySku.TryGetValue(parsed.Sku, out var tradingMatch)
                && tradingMatch is not null
                && !string.IsNullOrWhiteSpace(tradingMatch.EbayItemId)
                && tradingMatch.EbayItemId.All(char.IsDigit);

            string? listingId;
            string marketplaceId;
            string categoryId;
            decimal price;
            string currency;
            int quantity;
            ListingStatus status;
            DateTimeOffset? endedAt;
            string? offerDescription = null;
            IReadOnlyList<FitmentEntryDto> fitment = Array.Empty<FitmentEntryDto>();

            if (hasTradingMatch && !_options.IsProduction)
            {
                // Zero-HTTP fast path: all offer metadata already returned in bulk by GetMyeBaySelling!
                listingId = tradingMatch!.EbayItemId;
                marketplaceId = tradingMatch.MarketplaceId;
                categoryId = tradingMatch.CategoryId;
                price = tradingMatch.Price;
                currency = tradingMatch.Currency;
                quantity = tradingMatch.Quantity;
                status = tradingMatch.Status;
                endedAt = tradingMatch.EndedAt;
            }
            else
            {
                await gate.WaitAsync(ct);
                try
                {
                    if (hasTradingMatch)
                    {
                        listingId = tradingMatch!.EbayItemId;
                        marketplaceId = tradingMatch.MarketplaceId;
                        categoryId = tradingMatch.CategoryId;
                        price = tradingMatch.Price;
                        currency = tradingMatch.Currency;
                        quantity = tradingMatch.Quantity;
                        status = tradingMatch.Status;
                        endedAt = tradingMatch.EndedAt;
                    }
                    else
                    {
                        var offer = await TryGetPrimaryOfferAsync(accessToken, parsed.Sku, ct);
                        var isPublished = string.Equals(offer?.Status, "PUBLISHED", StringComparison.OrdinalIgnoreCase);

                        // Skip unpublished drafts that were never published to eBay (no ListingId)
                        if (!isPublished && string.IsNullOrWhiteSpace(offer?.ListingId))
                        {
                            return;
                        }

                        listingId = offer?.ListingId ?? $"INV-{parsed.Sku}";
                        marketplaceId = offer?.MarketplaceId ?? "EBAY_MOTORS_US";
                        categoryId = offer?.CategoryId ?? string.Empty;
                        price = offer?.Price ?? 0m;
                        currency = offer?.Currency ?? "USD";
                        quantity = offer?.Quantity ?? parsed.Qty;
                        status = isPublished ? ListingStatus.Active : ListingStatus.Ended;
                        endedAt = status == ListingStatus.Ended ? DateTimeOffset.UtcNow : null;
                        offerDescription = offer?.ListingDescription;
                    }

                    if (_options.IsProduction)
                    {
                        fitment = await TryGetProductCompatibilityAsync(accessToken, parsed.Sku, ct);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }

            string? GetAspect(params string[] names)
            {
                foreach (var n in names)
                {
                    if (parsed.Aspects.TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v)) return v;
                }
                return null;
            }

            var hydratedDetails = new ListingDetailsDto(
                Subtitle: parsed.Subtitle,
                ConditionId: parsed.ConditionId,
                ConditionDescription: parsed.ConditionDesc,
                Description: !string.IsNullOrWhiteSpace(offerDescription) ? offerDescription : parsed.Description,
                Brand: GetAspect("Brand") ?? parsed.ProdBrand,
                ManufacturerPartNumber: GetAspect("Manufacturer Part Number") ?? parsed.ProdMpn,
                OemPartNumber: GetAspect("OE/OEM Part Number"),
                InterchangePartNumber: GetAspect("Interchange Part Number"),
                PlacementOnVehicle: GetAspect("Placement on Vehicle"),
                UniversalFitment: string.Equals(GetAspect("Universal Fitment"), "Yes", StringComparison.OrdinalIgnoreCase),
                Warranty: GetAspect("Manufacturer Warranty"),
                Prop65Warning: GetAspect("California Prop 65 Warning"),
                ImageUrls: parsed.ImageUrls,
                WeightLbs: parsed.WeightLbs,
                PackageLengthIn: parsed.LenIn,
                PackageWidthIn: parsed.WidIn,
                PackageDepthIn: parsed.DepIn,
                DispatchTimeMax: 1,
                ShippingProfileName: null,
                ReturnProfileName: null,
                PaymentProfileName: null,
                FitmentVehicles: fitment,
                DonorVin: GetAspect("Donor Vehicle VIN", "VIN"),
                Mileage: GetAspect("Mileage"),
                PartGrade: GetAspect("Grade", "Condition Grade"),
                HollanderInterchange: GetAspect("Hollander Interchange", "Hollander"),
                StockNumber: GetAspect("Stock Number"));

            hydrated.Add(new EbaySyncedListing(
                EbayItemId: listingId!,
                Sku: parsed.Sku,
                MarketplaceId: marketplaceId,
                CategoryId: categoryId,
                Title: parsed.Title,
                Price: price,
                Currency: currency,
                Quantity: quantity,
                Status: status,
                Format: ListingFormat.FixedPrice,
                ManagementSource: EbayManagementSource.InventoryApi,
                HasVariations: false,
                HasFitment: fitment.Count > 0,
                EndedAt: endedAt,
                SanitizedSnapshotJson: JsonSerializer.Serialize(hydratedDetails)));
        });

        await Task.WhenAll(tasks);
        return hydrated.ToList();
    }

    internal sealed record ParsedInventoryItem(
        string Sku,
        string Title,
        string? Subtitle,
        string? Description,
        string? ProdBrand,
        string? ProdMpn,
        IReadOnlyList<string> ImageUrls,
        Dictionary<string, string> Aspects,
        string ConditionId,
        string? ConditionDesc,
        decimal? WeightLbs,
        decimal? LenIn,
        decimal? WidIn,
        decimal? DepIn,
        int Qty);

    private async Task<IReadOnlyList<FitmentEntryDto>> TryGetProductCompatibilityAsync(string accessToken, string sku, CancellationToken ct)
    {
        try
        {
            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Get,
                $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item/{Uri.EscapeDataString(sku)}/product_compatibility",
                accessToken,
                marketplaceId: null);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return Array.Empty<FitmentEntryDto>();

            var body = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(body)) return Array.Empty<FitmentEntryDto>();

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("compatibleProducts", out var prods) || prods.ValueKind != JsonValueKind.Array)
                return Array.Empty<FitmentEntryDto>();

            var list = new List<FitmentEntryDto>();
            foreach (var p in prods.EnumerateArray())
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (p.TryGetProperty("compatibilityProperties", out var props) && props.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pr in props.EnumerateArray())
                    {
                        var n = pr.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                        var v = pr.TryGetProperty("value", out var vEl) ? vEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(n) && !string.IsNullOrWhiteSpace(v)) map[n] = v;
                    }
                }
                if (map.TryGetValue("Year", out var yr) && map.TryGetValue("Make", out var mk) && map.TryGetValue("Model", out var md))
                {
                    list.Add(new FitmentEntryDto(
                        yr,
                        mk,
                        md,
                        map.TryGetValue("Trim", out var tr) ? tr : null,
                        map.TryGetValue("Engine", out var en) ? en : null,
                        p.TryGetProperty("notes", out var nt) ? nt.GetString() : null));
                }
            }
            return list;
        }
        catch
        {
            return Array.Empty<FitmentEntryDto>();
        }
    }

    public async Task<EbayObservedState> GetOfferStateBySkuAsync(string accessToken, string skuOrItemId, CancellationToken ct)
    {
        try
        {
            var offer = await TryGetPrimaryOfferAsync(accessToken, skuOrItemId, ct);
            if (offer is null)
            {
                return new EbayObservedState(false, ListingStatus.Unknown, null, 0, null);
            }

            var active = string.Equals(offer.Status, "PUBLISHED", StringComparison.OrdinalIgnoreCase);
            return new EbayObservedState(
                Found: true,
                Status: active ? ListingStatus.Active : ListingStatus.Ended,
                ActiveItemId: active ? offer.ListingId : null,
                Quantity: offer.Quantity,
                Price: offer.Price,
                IsAmbiguous: false,
                RawSummary: $"offerId={offer.OfferId},status={offer.Status}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayObservedState(false, ListingStatus.Unknown, null, 0, null, IsAmbiguous: true, RawSummary: ex.Message);
        }
    }

    public async Task<EbayActionResult> CreateAndPublishAsync(string accessToken, EbayCreateListingCommand cmd, CancellationToken ct)
    {
        try
        {
            // 1. PUT inventory_item/{sku}
            var invPayload = BuildInventoryItemPayload(cmd, includeSkuAndLocale: false);

            var encodedSku = Uri.EscapeDataString(cmd.Sku);
            using var putReq = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Put,
                $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item/{encodedSku}",
                accessToken,
                cmd.MarketplaceId,
                invPayload);
            using var putResp = await _http.SendAsync(putReq, ct);
            var putBody = await putResp.Content.ReadAsStringAsync(ct);
            var reqId = EbayHttpHelpers.ExtractRequestId(putResp);

            if (!putResp.IsSuccessStatusCode)
            {
                var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(putResp.StatusCode, putBody);
                return new EbayActionResult(outcome, null, null, reqId, code, msg);
            }

            // 2. Optional US Motors Vehicle Fitment (PUT /sell/inventory/v1/inventory_item/{sku}/product_compatibility)
            if (cmd.FitmentVehicles is { Count: > 0 })
            {
                var fitErr = await PutProductCompatibilityAsync(accessToken, cmd, ct);
                if (fitErr is not null)
                {
                    return fitErr;
                }
            }

            // 3. Create or update offer:
            // Official Sell Inventory API MarketplaceEnum uses "EBAY_MOTORS" (NOT "EBAY_MOTORS_US", which is Taxonomy/Metadata syntax).
            var effectiveMarketplace = NormalizeInventoryMarketplace(cmd.MarketplaceId);
            var merchantLocationKey = string.IsNullOrWhiteSpace(cmd.MerchantLocationKey)
                ? "benzeen-warehouse"
                : cmd.MerchantLocationKey;

            var offerPayload = BuildOfferPayload(cmd, effectiveMarketplace, merchantLocationKey);

            string offerId;
            var existingOffer = await TryGetPrimaryOfferAsync(accessToken, cmd.Sku, ct);
            if (existingOffer is not null
                && !string.IsNullOrWhiteSpace(existingOffer.OfferId)
                && !string.Equals(existingOffer.MarketplaceId, effectiveMarketplace, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(existingOffer.Status, "PUBLISHED", StringComparison.OrdinalIgnoreCase))
            {
                // Delete stale unpublished offer created under a different marketplace so we can recreate cleanly under EBAY_MOTORS
                using var delReq = EbayHttpHelpers.CreateAuthorizedRequest(
                    HttpMethod.Delete,
                    $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(existingOffer.OfferId)}",
                    accessToken,
                    existingOffer.MarketplaceId);
                using var _ = await _http.SendAsync(delReq, ct);
                existingOffer = null;
            }

            if (existingOffer is not null && !string.IsNullOrWhiteSpace(existingOffer.OfferId))
            {
                offerId = existingOffer.OfferId;
                using var updateOfferReq = EbayHttpHelpers.CreateAuthorizedRequest(
                    HttpMethod.Put,
                    $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(offerId)}",
                    accessToken,
                    effectiveMarketplace,
                    offerPayload);
                using var updateOfferResp = await _http.SendAsync(updateOfferReq, ct);
                if (!updateOfferResp.IsSuccessStatusCode)
                {
                    var upBody = await updateOfferResp.Content.ReadAsStringAsync(ct);
                    var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(updateOfferResp.StatusCode, upBody);
                    return new EbayActionResult(outcome, null, offerId, EbayHttpHelpers.ExtractRequestId(updateOfferResp), code, msg);
                }

                // If offer is already PUBLISHED, return its existing listingId right away
                if (string.Equals(existingOffer.Status, "PUBLISHED", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(existingOffer.ListingId))
                {
                    return new EbayActionResult(EbayRelistOutcomeKind.Succeeded, existingOffer.ListingId, offerId, EbayHttpHelpers.ExtractRequestId(updateOfferResp), null, null);
                }
            }
            else
            {
                using var offerReq = EbayHttpHelpers.CreateAuthorizedRequest(
                    HttpMethod.Post,
                    $"{_options.ApiBaseUrl}/sell/inventory/v1/offer",
                    accessToken,
                    effectiveMarketplace,
                    offerPayload);
                using var offerResp = await _http.SendAsync(offerReq, ct);
                var offerBody = await offerResp.Content.ReadAsStringAsync(ct);
                if (!offerResp.IsSuccessStatusCode)
                {
                    var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(offerResp.StatusCode, offerBody);
                    return new EbayActionResult(outcome, null, null, EbayHttpHelpers.ExtractRequestId(offerResp), code, msg);
                }

                using var offerDoc = JsonDocument.Parse(offerBody);
                offerId = offerDoc.RootElement.GetProperty("offerId").GetString()!;
            }

            // 4. POST offer/{offerId}/publish (with Sandbox MVL safeguard)
            return await PublishWithSandboxFallbackAsync(accessToken, cmd.Sku, offerId, effectiveMarketplace, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, null, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    /// <summary>
    /// High-throughput eBay Sell Inventory Bulk API pipeline (max 25 items per bulk call + 5-way parallel publish):
    /// 1) POST /sell/inventory/v1/bulk_create_or_replace_inventory_item (up to 25 SKUs in 1 HTTP call)
    /// 2) Production-only 5-way concurrent PUT /inventory_item/{sku}/product_compatibility for fitment rows
    /// 3) POST /sell/inventory/v1/bulk_create_offer (up to 25 offers in 1 HTTP call; handles existing-offer conflicts cleanly)
    /// 4) 5-way concurrent POST /sell/inventory/v1/offer/{offerId}/publish
    /// Cuts 50-item upload latency by ~8x-10x (~20-30s vs ~5 min sequential) while preserving per-SKU partial failure isolation.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, EbayActionResult>> BulkCreateAndPublishAsync(
        string accessToken,
        IReadOnlyList<EbayCreateListingCommand> commands,
        CancellationToken ct)
    {
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, EbayActionResult>(StringComparer.OrdinalIgnoreCase);
        if (commands.Count == 0) return results;

        const int maxBulkItemsPerCall = 25;
        const int maxPublishConcurrency = 5;

        foreach (var chunk in commands.Chunk(maxBulkItemsPerCall))
        {
            if (ct.IsCancellationRequested) break;

            // Step 1: bulk_create_or_replace_inventory_item (1 call for up to 25 SKUs)
            var invPayload = new
            {
                requests = chunk.Select(c => BuildInventoryItemPayload(c, includeSkuAndLocale: true)).ToList()
            };

            List<EbayCreateListingCommand> invSucceeded;
            try
            {
                using var bulkInvReq = EbayHttpHelpers.CreateAuthorizedRequest(
                    HttpMethod.Post,
                    $"{_options.ApiBaseUrl}/sell/inventory/v1/bulk_create_or_replace_inventory_item",
                    accessToken,
                    marketplaceId: null,
                    invPayload);
                using var bulkInvResp = await _http.SendAsync(bulkInvReq, ct);
                var bulkInvBody = await bulkInvResp.Content.ReadAsStringAsync(ct);
                var bulkInvReqId = EbayHttpHelpers.ExtractRequestId(bulkInvResp);

                if ((int)bulkInvResp.StatusCode is not (200 or 207))
                {
                    var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(bulkInvResp.StatusCode, bulkInvBody);
                    foreach (var c in chunk)
                    {
                        results[c.Sku] = new EbayActionResult(outcome, null, null, bulkInvReqId, code, msg);
                    }
                    if (outcome is EbayRelistOutcomeKind.TokenRevoked or EbayRelistOutcomeKind.RateLimited)
                    {
                        return results;
                    }
                    continue;
                }

                var parsedInv = ParseBulkResponsesJson(bulkInvBody);
                invSucceeded = new List<EbayCreateListingCommand>(chunk.Length);
                foreach (var c in chunk)
                {
                    if (parsedInv.TryGetValue(c.Sku, out var itemResp) && itemResp.Ok)
                    {
                        invSucceeded.Add(c);
                    }
                    else if (itemResp is not null)
                    {
                        var itemOutcome = MapBulkStatusToOutcome(itemResp.StatusCode);
                        results[c.Sku] = new EbayActionResult(
                            itemOutcome,
                            null,
                            null,
                            bulkInvReqId,
                            itemResp.ErrorCode ?? $"EBAY_{itemResp.StatusCode}",
                            itemResp.ErrorMessage ?? $"Bulk inventory item rejected (HTTP {itemResp.StatusCode}).");
                    }
                    else
                    {
                        results[c.Sku] = new EbayActionResult(
                            EbayRelistOutcomeKind.FailedKnown,
                            null,
                            null,
                            bulkInvReqId,
                            "BULK_MISSING_RESPONSE",
                            "eBay bulk_create_or_replace_inventory_item response omitted this SKU.");
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                foreach (var c in chunk)
                {
                    results[c.Sku] = new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, null, null, "HTTP_TIMEOUT", ex.Message);
                }
                continue;
            }

            if (invSucceeded.Count == 0) continue;

            // Step 2: Vehicle Fitment — Production runs 5-way concurrent PUT /product_compatibility.
            // In Sandbox, skip PUT /product_compatibility because Sandbox's incomplete Motors MVL rejects modern 2018-2025
            // vehicles at publish time (fitment stays saved in SQL ListingSnapshots; Step 4 still cleans any stale compatibility).
            var fitmentPassed = new System.Collections.Concurrent.ConcurrentBag<EbayCreateListingCommand>();
            if (_options.IsProduction)
            {
                using var fitGate = new SemaphoreSlim(maxPublishConcurrency);
                var fitTasks = invSucceeded.Select(async c =>
                {
                    if (c.FitmentVehicles is not { Count: > 0 })
                    {
                        fitmentPassed.Add(c);
                        return;
                    }
                    await fitGate.WaitAsync(ct);
                    try
                    {
                        var fitErr = await PutProductCompatibilityAsync(accessToken, c, ct);
                        if (fitErr is not null)
                        {
                            results[c.Sku] = fitErr;
                        }
                        else
                        {
                            fitmentPassed.Add(c);
                        }
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        results[c.Sku] = new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, null, null, "HTTP_TIMEOUT", ex.Message);
                    }
                    finally
                    {
                        fitGate.Release();
                    }
                });
                await Task.WhenAll(fitTasks);
            }
            else
            {
                foreach (var c in invSucceeded) fitmentPassed.Add(c);
            }

            var offerCandidates = fitmentPassed.ToList();
            if (offerCandidates.Count == 0) continue;

            // Step 3: bulk_create_offer grouped by normalized marketplace (normally 1 group: "EBAY_MOTORS")
            var offersToPublish = new System.Collections.Concurrent.ConcurrentBag<(EbayCreateListingCommand Cmd, string OfferId, string Marketplace)>();

            foreach (var mpGroup in offerCandidates.GroupBy(c => NormalizeInventoryMarketplace(c.MarketplaceId), StringComparer.OrdinalIgnoreCase))
            {
                var mp = mpGroup.Key;
                var groupItems = mpGroup.ToList();
                var bulkOfferPayload = new
                {
                    requests = groupItems.Select(c => BuildOfferPayload(
                        c,
                        mp,
                        string.IsNullOrWhiteSpace(c.MerchantLocationKey) ? "benzeen-warehouse" : c.MerchantLocationKey)).ToList()
                };

                List<(EbayCreateListingCommand Cmd, string? HintOfferId)> existingOfferFallbacks = [];
                try
                {
                    using var bulkOfferReq = EbayHttpHelpers.CreateAuthorizedRequest(
                        HttpMethod.Post,
                        $"{_options.ApiBaseUrl}/sell/inventory/v1/bulk_create_offer",
                        accessToken,
                        mp,
                        bulkOfferPayload);
                    using var bulkOfferResp = await _http.SendAsync(bulkOfferReq, ct);
                    var bulkOfferBody = await bulkOfferResp.Content.ReadAsStringAsync(ct);
                    var bulkOfferReqId = EbayHttpHelpers.ExtractRequestId(bulkOfferResp);

                    if ((int)bulkOfferResp.StatusCode is not (200 or 207))
                    {
                        var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(bulkOfferResp.StatusCode, bulkOfferBody);
                        foreach (var c in groupItems)
                        {
                            results[c.Sku] = new EbayActionResult(outcome, null, null, bulkOfferReqId, code, msg);
                        }
                        if (outcome is EbayRelistOutcomeKind.TokenRevoked or EbayRelistOutcomeKind.RateLimited)
                        {
                            return results;
                        }
                        continue;
                    }

                    var parsedOffers = ParseBulkResponsesJson(bulkOfferBody);
                    foreach (var c in groupItems)
                    {
                        if (parsedOffers.TryGetValue(c.Sku, out var oResp) && oResp.Ok && !string.IsNullOrWhiteSpace(oResp.OfferId))
                        {
                            offersToPublish.Add((c, oResp.OfferId, mp));
                        }
                        else if (oResp is not null && IsExistingOfferConflict(oResp))
                        {
                            existingOfferFallbacks.Add((c, oResp.OfferId));
                        }
                        else if (oResp is not null)
                        {
                            results[c.Sku] = new EbayActionResult(
                                MapBulkStatusToOutcome(oResp.StatusCode),
                                null,
                                oResp.OfferId,
                                bulkOfferReqId,
                                oResp.ErrorCode ?? $"EBAY_{oResp.StatusCode}",
                                oResp.ErrorMessage ?? $"Bulk offer creation rejected (HTTP {oResp.StatusCode}).");
                        }
                        else
                        {
                            results[c.Sku] = new EbayActionResult(
                                EbayRelistOutcomeKind.FailedKnown,
                                null,
                                null,
                                bulkOfferReqId,
                                "BULK_MISSING_RESPONSE",
                                "eBay bulk_create_offer response omitted this SKU.");
                        }
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    foreach (var c in groupItems)
                    {
                        results[c.Sku] = new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, null, null, "HTTP_TIMEOUT", ex.Message);
                    }
                    continue;
                }

                // Resolve any SKUs that already have an existing offer on eBay (e.g. retrying a previously failed publish)
                if (existingOfferFallbacks.Count > 0)
                {
                    using var resolveGate = new SemaphoreSlim(maxPublishConcurrency);
                    var resolveTasks = existingOfferFallbacks.Select(async item =>
                    {
                        await resolveGate.WaitAsync(ct);
                        try
                        {
                            var (c, hintOfferId) = item;
                            var merchantLocationKey = string.IsNullOrWhiteSpace(c.MerchantLocationKey) ? "benzeen-warehouse" : c.MerchantLocationKey;
                            var offerPayload = BuildOfferPayload(c, mp, merchantLocationKey);
                            var existing = await TryGetPrimaryOfferAsync(accessToken, c.Sku, ct);
                            var offerId = existing?.OfferId ?? hintOfferId;

                            if (existing is not null
                                && !string.IsNullOrWhiteSpace(existing.OfferId)
                                && !string.Equals(existing.MarketplaceId, mp, StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(existing.Status, "PUBLISHED", StringComparison.OrdinalIgnoreCase))
                            {
                                using var delReq = EbayHttpHelpers.CreateAuthorizedRequest(
                                    HttpMethod.Delete,
                                    $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(existing.OfferId)}",
                                    accessToken,
                                    existing.MarketplaceId);
                                using var _ = await _http.SendAsync(delReq, ct);

                                using var recreateReq = EbayHttpHelpers.CreateAuthorizedRequest(
                                    HttpMethod.Post,
                                    $"{_options.ApiBaseUrl}/sell/inventory/v1/offer",
                                    accessToken,
                                    mp,
                                    offerPayload);
                                using var recreateResp = await _http.SendAsync(recreateReq, ct);
                                var recreateBody = await recreateResp.Content.ReadAsStringAsync(ct);
                                if (!recreateResp.IsSuccessStatusCode)
                                {
                                    var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(recreateResp.StatusCode, recreateBody);
                                    results[c.Sku] = new EbayActionResult(outcome, null, null, EbayHttpHelpers.ExtractRequestId(recreateResp), code, msg);
                                    return;
                                }
                                using var rDoc = JsonDocument.Parse(recreateBody);
                                offerId = rDoc.RootElement.GetProperty("offerId").GetString();
                            }
                            else if (!string.IsNullOrWhiteSpace(offerId))
                            {
                                using var putReq = EbayHttpHelpers.CreateAuthorizedRequest(
                                    HttpMethod.Put,
                                    $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(offerId)}",
                                    accessToken,
                                    mp,
                                    offerPayload);
                                using var putResp = await _http.SendAsync(putReq, ct);
                                if (!putResp.IsSuccessStatusCode)
                                {
                                    var errBody = await putResp.Content.ReadAsStringAsync(ct);
                                    var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(putResp.StatusCode, errBody);
                                    results[c.Sku] = new EbayActionResult(outcome, null, offerId, EbayHttpHelpers.ExtractRequestId(putResp), code, msg);
                                    return;
                                }
                                if (existing is not null
                                    && string.Equals(existing.Status, "PUBLISHED", StringComparison.OrdinalIgnoreCase)
                                    && !string.IsNullOrWhiteSpace(existing.ListingId))
                                {
                                    results[c.Sku] = new EbayActionResult(EbayRelistOutcomeKind.Succeeded, existing.ListingId, offerId, EbayHttpHelpers.ExtractRequestId(putResp), null, null);
                                    return;
                                }
                            }

                            if (!string.IsNullOrWhiteSpace(offerId))
                            {
                                offersToPublish.Add((c, offerId, mp));
                            }
                            else
                            {
                                results[c.Sku] = new EbayActionResult(EbayRelistOutcomeKind.FailedKnown, null, null, null, "OFFER_RESOLVE_FAILED", "Could not resolve existing offerId for SKU.");
                            }
                        }
                        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                        {
                            results[item.Cmd.Sku] = new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, null, null, "HTTP_TIMEOUT", ex.Message);
                        }
                        finally
                        {
                            resolveGate.Release();
                        }
                    });
                    await Task.WhenAll(resolveTasks);
                }
            }

            // Step 4: 5-way concurrent POST /offer/{offerId}/publish
            if (!offersToPublish.IsEmpty)
            {
                using var pubGate = new SemaphoreSlim(maxPublishConcurrency);
                var pubTasks = offersToPublish.Select(async entry =>
                {
                    await pubGate.WaitAsync(ct);
                    try
                    {
                        var pubResult = await PublishWithSandboxFallbackAsync(accessToken, entry.Cmd.Sku, entry.OfferId, entry.Marketplace, ct);
                        results[entry.Cmd.Sku] = pubResult;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        results[entry.Cmd.Sku] = new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, entry.OfferId, null, "HTTP_TIMEOUT", ex.Message);
                    }
                    finally
                    {
                        pubGate.Release();
                    }
                });
                await Task.WhenAll(pubTasks);
            }
        }

        return results;
    }

    internal sealed record BulkItemResponse(
        string Sku,
        bool Ok,
        int StatusCode,
        string? OfferId,
        string? ErrorCode,
        string? ErrorMessage);

    internal static Dictionary<string, BulkItemResponse> ParseBulkResponsesJson(string json)
    {
        var map = new Dictionary<string, BulkItemResponse>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return map;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("responses", out var responses) || responses.ValueKind != JsonValueKind.Array)
            {
                return map;
            }

            foreach (var r in responses.EnumerateArray())
            {
                var sku = r.TryGetProperty("sku", out var skuEl) ? skuEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(sku)) continue;

                var statusCode = r.TryGetProperty("statusCode", out var scEl) && scEl.TryGetInt32(out var sc) ? sc : 500;
                var offerId = r.TryGetProperty("offerId", out var oidEl) ? oidEl.GetString()?.Trim() : null;
                string? errCode = null;
                string? errMsg = null;

                if (r.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
                {
                    var first = errs[0];
                    if (first.TryGetProperty("errorId", out var eidEl))
                    {
                        errCode = eidEl.ValueKind == JsonValueKind.Number ? eidEl.GetInt64().ToString(CultureInfo.InvariantCulture) : eidEl.GetString();
                    }
                    errMsg = (first.TryGetProperty("longMessage", out var lm) ? lm.GetString() : null)
                        ?? (first.TryGetProperty("message", out var sm) ? sm.GetString() : null);

                    if (string.IsNullOrWhiteSpace(offerId)
                        && first.TryGetProperty("parameters", out var parms)
                        && parms.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in parms.EnumerateArray())
                        {
                            var pName = p.TryGetProperty("name", out var pn) ? pn.GetString() : null;
                            if (string.Equals(pName, "offerId", StringComparison.OrdinalIgnoreCase))
                            {
                                offerId = p.TryGetProperty("value", out var pv) ? pv.GetString()?.Trim() : null;
                                break;
                            }
                        }
                    }
                }

                var ok = statusCode is >= 200 and < 300;
                map[sku] = new BulkItemResponse(sku, ok, statusCode, offerId, errCode, errMsg);
            }
        }
        catch
        {
            // Return whatever parsed cleanly
        }

        return map;
    }

    private static bool IsExistingOfferConflict(BulkItemResponse resp) =>
        string.Equals(resp.ErrorCode, "25002", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(resp.ErrorMessage)
        && resp.ErrorMessage.Contains("already exists", StringComparison.OrdinalIgnoreCase);

    private static EbayRelistOutcomeKind MapBulkStatusToOutcome(int statusCode) => statusCode switch
    {
        401 or 403 => EbayRelistOutcomeKind.TokenRevoked,
        429 => EbayRelistOutcomeKind.RateLimited,
        >= 500 => EbayRelistOutcomeKind.AmbiguousTimeout,
        _ => EbayRelistOutcomeKind.FailedKnown
    };

    private static Dictionary<string, object?> BuildInventoryItemPayload(EbayCreateListingCommand cmd, bool includeSkuAndLocale)
    {
        var aspects = new Dictionary<string, string[]>(cmd.Aspects, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(cmd.Brand) && !aspects.ContainsKey("Brand"))
        {
            aspects["Brand"] = [cmd.Brand];
        }

        var productObj = new Dictionary<string, object?>
        {
            ["title"] = cmd.Title,
            ["description"] = cmd.Description ?? cmd.Title,
            ["aspects"] = aspects,
            ["imageUrls"] = cmd.ImageUrls
        };
        if (!string.IsNullOrWhiteSpace(cmd.Subtitle)) productObj["subtitle"] = cmd.Subtitle;
        if (!string.IsNullOrWhiteSpace(cmd.Upc) && !cmd.Upc.Equals("Does not apply", StringComparison.OrdinalIgnoreCase))
            productObj["upc"] = new[] { cmd.Upc.Trim() };
        if (!string.IsNullOrWhiteSpace(cmd.Ean) && !cmd.Ean.Equals("Does not apply", StringComparison.OrdinalIgnoreCase))
            productObj["ean"] = new[] { cmd.Ean.Trim() };
        if (!string.IsNullOrWhiteSpace(cmd.Epid))
            productObj["epid"] = cmd.Epid.Trim();

        var brandVal = !string.IsNullOrWhiteSpace(cmd.Brand)
            ? cmd.Brand.Trim()
            : aspects.TryGetValue("Brand", out var brs) && brs.Length > 0 ? brs[0]?.Trim() : null;
        var mpnVal = aspects.TryGetValue("Manufacturer Part Number", out var mpns) && mpns.Length > 0
            ? mpns[0]?.Trim()
            : null;
        // eBay requires product.brand and product.mpn as a matched <BrandMPN> pair; sending only one triggers errorId 25002.
        if (!string.IsNullOrWhiteSpace(brandVal) && !string.IsNullOrWhiteSpace(mpnVal))
        {
            productObj["brand"] = brandVal;
            productObj["mpn"] = mpnVal;
        }

        var payload = new Dictionary<string, object?>
        {
            ["availability"] = new { shipToLocationAvailability = new { quantity = cmd.Quantity } },
            ["condition"] = EbayHttpHelpers.MapConditionIdToInventoryEnum(cmd.ConditionId),
            ["product"] = productObj
        };

        if (includeSkuAndLocale)
        {
            payload["sku"] = cmd.Sku;
            payload["locale"] = "en_US";
        }
        if (!string.IsNullOrWhiteSpace(cmd.ConditionDescription))
        {
            payload["conditionDescription"] = cmd.ConditionDescription;
        }
        if (cmd.WeightLbs.HasValue)
        {
            payload["packageWeightAndSize"] = new
            {
                weight = new { value = cmd.WeightLbs.Value, unit = "POUND" },
                dimensions = cmd.PackageLengthIn.HasValue && cmd.PackageWidthIn.HasValue && cmd.PackageDepthIn.HasValue
                    ? new { length = cmd.PackageLengthIn.Value, width = cmd.PackageWidthIn.Value, height = cmd.PackageDepthIn.Value, unit = "INCH" }
                    : null
            };
        }

        return payload;
    }

    private static Dictionary<string, object?> BuildOfferPayload(
        EbayCreateListingCommand cmd,
        string effectiveMarketplace,
        string merchantLocationKey)
    {
        var listingPolicies = new Dictionary<string, object?>
        {
            ["fulfillmentPolicyId"] = cmd.FulfillmentPolicyId,
            ["paymentPolicyId"] = cmd.PaymentPolicyId,
            ["returnPolicyId"] = cmd.ReturnPolicyId
        };
        if (cmd.BestOfferEnabled)
        {
            var bestOfferTerms = new Dictionary<string, object?>
            {
                ["bestOfferEnabled"] = true
            };
            if (cmd.BestOfferAutoAcceptPrice.HasValue && cmd.BestOfferAutoAcceptPrice.Value > 0)
            {
                bestOfferTerms["autoAcceptPrice"] = new { value = cmd.BestOfferAutoAcceptPrice.Value.ToString("F2", CultureInfo.InvariantCulture), currency = cmd.Currency };
            }
            if (cmd.MinimumBestOfferPrice.HasValue && cmd.MinimumBestOfferPrice.Value > 0)
            {
                bestOfferTerms["autoDeclinePrice"] = new { value = cmd.MinimumBestOfferPrice.Value.ToString("F2", CultureInfo.InvariantCulture), currency = cmd.Currency };
            }
            listingPolicies["bestOfferTerms"] = bestOfferTerms;
        }

        var offerPayload = new Dictionary<string, object?>
        {
            ["sku"] = cmd.Sku,
            ["marketplaceId"] = effectiveMarketplace,
            ["format"] = "FIXED_PRICE",
            ["availableQuantity"] = cmd.Quantity,
            ["categoryId"] = cmd.CategoryId,
            ["merchantLocationKey"] = merchantLocationKey,
            ["listingDescription"] = cmd.Description ?? cmd.Title,
            ["pricingSummary"] = new { price = new { value = cmd.Price.ToString("F2", CultureInfo.InvariantCulture), currency = cmd.Currency } },
            ["listingPolicies"] = listingPolicies
        };
        if (!string.IsNullOrWhiteSpace(cmd.SecondaryCategoryId))
        {
            offerPayload["secondaryCategoryId"] = cmd.SecondaryCategoryId.Trim();
        }
        if (cmd.StoreCategoryNames is { Count: > 0 })
        {
            offerPayload["storeCategoryNames"] = cmd.StoreCategoryNames;
        }
        return offerPayload;
    }

    private async Task<EbayActionResult?> PutProductCompatibilityAsync(string accessToken, EbayCreateListingCommand cmd, CancellationToken ct)
    {
        if (cmd.FitmentVehicles is not { Count: > 0 }) return null;

        var encodedSku = Uri.EscapeDataString(cmd.Sku);
        var compatPayload = new
        {
            compatibleProducts = cmd.FitmentVehicles.Select(f =>
            {
                var props = new List<object>
                {
                    new { name = "Year", value = f.Year },
                    new { name = "Make", value = f.Make },
                    new { name = "Model", value = f.Model }
                };
                if (!string.IsNullOrWhiteSpace(f.Trim)) props.Add(new { name = "Trim", value = f.Trim });
                if (!string.IsNullOrWhiteSpace(f.Engine)) props.Add(new { name = "Engine", value = f.Engine });
                return new { compatibilityProperties = props, notes = f.Notes };
            }).ToList()
        };

        var compatUrl = $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item/{encodedSku}/product_compatibility";
        HttpResponseMessage? fitResp = null;
        string fitBody = string.Empty;

        // In Production, retry once after brief delay to absorb propagation lag after PUT inventory_item/{sku}.
        // In Sandbox, skip the 1.2s retry sleep on 404 because Sandbox lacks full Motors EPID fitment routing.
        var maxFitAttempts = _options.IsProduction ? 2 : 1;
        for (int attempt = 1; attempt <= maxFitAttempts; attempt++)
        {
            fitResp?.Dispose();
            using var fitReq = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Put,
                compatUrl,
                accessToken,
                marketplaceId: null,
                compatPayload);
            fitResp = await _http.SendAsync(fitReq, ct);
            fitBody = await fitResp.Content.ReadAsStringAsync(ct);

            if (fitResp.IsSuccessStatusCode) break;
            if (_options.IsProduction && attempt == 1 && fitResp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200), ct);
                continue;
            }
            break;
        }

        using (fitResp)
        {
            if (fitResp is not null && !fitResp.IsSuccessStatusCode)
            {
                if (_options.IsProduction || fitResp.StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(fitResp.StatusCode, fitBody);
                    return new EbayActionResult(outcome, null, null, EbayHttpHelpers.ExtractRequestId(fitResp), code, $"Fitment rejected (HTTP {(int)fitResp.StatusCode}): {msg}");
                }
            }
        }

        return null;
    }

    private async Task<EbayActionResult> PublishWithSandboxFallbackAsync(
        string accessToken,
        string sku,
        string offerId,
        string effectiveMarketplace,
        CancellationToken ct)
    {
        var pubResult = await PublishOfferAsync(accessToken, offerId, effectiveMarketplace, ct);

        // eBay Sandbox has an incomplete/legacy Motors Master Vehicle List (MVL), so modern 2018-2025 vehicles
        // often fail publish with "All compatibilities are invalid, Item not listed."
        // In Sandbox only, delete the rejected Sandbox compatibility record and retry publish cleanly (fitment stays saved in SQL).
        // In Production, fail closed so invalid fitment is always surfaced and fixed.
        if (!_options.IsProduction
            && pubResult.Outcome != EbayRelistOutcomeKind.Succeeded
            && !string.IsNullOrWhiteSpace(pubResult.SanitizedErrorMessage)
            && pubResult.SanitizedErrorMessage.Contains("compatibilit", StringComparison.OrdinalIgnoreCase))
        {
            var encodedSku = Uri.EscapeDataString(sku);
            using var delCompatReq = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Delete,
                $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item/{encodedSku}/product_compatibility",
                accessToken,
                marketplaceId: null);
            using var _ = await _http.SendAsync(delCompatReq, ct);
            pubResult = await PublishOfferAsync(accessToken, offerId, effectiveMarketplace, ct);
        }

        return pubResult;
    }

    /// <summary>
    /// Full live revision for Sell Inventory API listings:
    /// 1) Updates product details (title, subtitle, description, imageUrls order/count, aspects, condition, weight/dims, qty)
    ///    via PUT /sell/inventory/v1/inventory_item/{sku} whenever full-edit fields are supplied.
    /// 2) Updates price &amp; availableQuantity via POST /sell/inventory/v1/bulk_update_price_quantity.
    /// 3) Updates offer listingDescription via PUT /sell/inventory/v1/offer/{offerId} when Description is provided.
    /// </summary>
    public async Task<EbayActionResult> ReviseListingAsync(string accessToken, EbayReviseListingCommand cmd, CancellationToken ct)
    {
        var hasFullEditFields = cmd.ImageUrls is not null
            || cmd.Description is not null
            || cmd.Subtitle is not null
            || cmd.ConditionId is not null
            || cmd.ConditionDescription is not null
            || cmd.Aspects is not null
            || cmd.WeightLbs.HasValue;

        if (!hasFullEditFields)
        {
            return await RevisePriceQuantityAsync(accessToken, cmd, ct);
        }

        try
        {
            var sku = cmd.Sku ?? cmd.EbayItemId;
            var encodedSku = Uri.EscapeDataString(sku);
            var effectiveMarketplace = NormalizeInventoryMarketplace(cmd.MarketplaceId);

            // 1. Fetch existing inventory_item/{sku} so we preserve any fields not explicitly edited
            System.Text.Json.Nodes.JsonObject invNode;
            using (var getInvReq = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Get,
                $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item/{encodedSku}",
                accessToken,
                marketplaceId: null))
            using (var getInvResp = await _http.SendAsync(getInvReq, ct))
            {
                if (getInvResp.IsSuccessStatusCode)
                {
                    var existingBody = await getInvResp.Content.ReadAsStringAsync(ct);
                    invNode = System.Text.Json.Nodes.JsonNode.Parse(existingBody)?.AsObject()
                        ?? new System.Text.Json.Nodes.JsonObject();
                }
                else
                {
                    invNode = new System.Text.Json.Nodes.JsonObject();
                }
            }

            invNode.Remove("sku");

            var avail = invNode["availability"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
            var ship = avail["shipToLocationAvailability"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
            ship["quantity"] = cmd.Quantity;
            avail["shipToLocationAvailability"] = ship;
            invNode["availability"] = avail;

            if (!string.IsNullOrWhiteSpace(cmd.ConditionId))
            {
                invNode["condition"] = EbayHttpHelpers.MapConditionIdToInventoryEnum(cmd.ConditionId);
            }
            if (cmd.ConditionDescription is not null)
            {
                if (string.IsNullOrWhiteSpace(cmd.ConditionDescription)) invNode.Remove("conditionDescription");
                else invNode["conditionDescription"] = cmd.ConditionDescription.Trim();
            }

            var prod = invNode["product"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
            if (!string.IsNullOrWhiteSpace(cmd.Title)) prod["title"] = cmd.Title.Trim();
            if (cmd.Subtitle is not null)
            {
                if (string.IsNullOrWhiteSpace(cmd.Subtitle)) prod.Remove("subtitle");
                else prod["subtitle"] = cmd.Subtitle.Trim();
            }
            if (cmd.Description is not null)
            {
                prod["description"] = string.IsNullOrWhiteSpace(cmd.Description) ? cmd.Title.Trim() : cmd.Description;
            }
            if (cmd.ImageUrls is not null)
            {
                var imgArr = new System.Text.Json.Nodes.JsonArray();
                foreach (var url in cmd.ImageUrls.Where(u => !string.IsNullOrWhiteSpace(u)))
                {
                    imgArr.Add(url.Trim());
                }
                prod["imageUrls"] = imgArr;
            }
            if (cmd.Aspects is { Count: > 0 })
            {
                var aspectsObj = prod["aspects"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
                foreach (var kv in cmd.Aspects)
                {
                    var arr = new System.Text.Json.Nodes.JsonArray();
                    foreach (var v in kv.Value)
                    {
                        if (!string.IsNullOrWhiteSpace(v)) arr.Add(v.Trim());
                    }
                    if (arr.Count > 0) aspectsObj[kv.Key] = arr;
                }
                prod["aspects"] = aspectsObj;
                var revBrand = cmd.Aspects.TryGetValue("Brand", out var brs) && brs.Length > 0 ? brs[0]?.Trim() : null;
                var revMpn = cmd.Aspects.TryGetValue("Manufacturer Part Number", out var mpns) && mpns.Length > 0 ? mpns[0]?.Trim() : null;
                // eBay requires product.brand and product.mpn as a matched <BrandMPN> pair; sending only one triggers errorId 25002.
                if (!string.IsNullOrWhiteSpace(revBrand) && !string.IsNullOrWhiteSpace(revMpn))
                {
                    prod["brand"] = revBrand;
                    prod["mpn"] = revMpn;
                }
                else
                {
                    prod.Remove("brand");
                    prod.Remove("mpn");
                }
            }
            else
            {
                // Also guard existing product JSON returned by GET inventory_item/{sku} against half-populated BrandMPN
                var hasBrand = !string.IsNullOrWhiteSpace(prod["brand"]?.GetValue<string>());
                var hasMpn = !string.IsNullOrWhiteSpace(prod["mpn"]?.GetValue<string>());
                if (hasBrand != hasMpn)
                {
                    prod.Remove("brand");
                    prod.Remove("mpn");
                }
            }
            invNode["product"] = prod;

            if (cmd.WeightLbs.HasValue)
            {
                var pkg = invNode["packageWeightAndSize"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
                pkg["weight"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["value"] = cmd.WeightLbs.Value,
                    ["unit"] = "POUND"
                };
                if (cmd.PackageLengthIn.HasValue && cmd.PackageWidthIn.HasValue && cmd.PackageDepthIn.HasValue)
                {
                    pkg["dimensions"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["length"] = cmd.PackageLengthIn.Value,
                        ["width"] = cmd.PackageWidthIn.Value,
                        ["height"] = cmd.PackageDepthIn.Value,
                        ["unit"] = "INCH"
                    };
                }
                invNode["packageWeightAndSize"] = pkg;
            }

            using (var putInvReq = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Put,
                $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item/{encodedSku}",
                accessToken,
                effectiveMarketplace,
                invNode))
            using (var putInvResp = await _http.SendAsync(putInvReq, ct))
            {
                if (!putInvResp.IsSuccessStatusCode)
                {
                    var errBody = await putInvResp.Content.ReadAsStringAsync(ct);
                    var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(putInvResp.StatusCode, errBody);
                    return new EbayActionResult(outcome, cmd.EbayItemId, cmd.OfferId, EbayHttpHelpers.ExtractRequestId(putInvResp), code, msg);
                }
            }

            // 2. Update price & quantity on the active offer
            var pqRes = await RevisePriceQuantityAsync(accessToken, cmd, ct);
            if (pqRes.Outcome != EbayRelistOutcomeKind.Succeeded)
            {
                return pqRes;
            }

            // 3. Always PUT /offer/{offerId} on full-edit so eBay immediately propagates updated product.imageUrls,
            //    title, aspects, and listingDescription onto the live published listing page.
            if (!string.IsNullOrWhiteSpace(pqRes.OfferId))
            {
                using var getOfferReq = EbayHttpHelpers.CreateAuthorizedRequest(
                    HttpMethod.Get,
                    $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(pqRes.OfferId)}",
                    accessToken,
                    effectiveMarketplace);
                using var getOfferResp = await _http.SendAsync(getOfferReq, ct);
                if (getOfferResp.IsSuccessStatusCode)
                {
                    var offerBody = await getOfferResp.Content.ReadAsStringAsync(ct);
                    var offerNode = System.Text.Json.Nodes.JsonNode.Parse(offerBody)?.AsObject();
                    if (offerNode is not null)
                    {
                        offerNode.Remove("offerId");
                        offerNode.Remove("sku");
                        offerNode.Remove("marketplaceId");
                        offerNode.Remove("format");
                        offerNode.Remove("status");
                        offerNode.Remove("listing");
                        if (!string.IsNullOrWhiteSpace(cmd.Description))
                        {
                            offerNode["listingDescription"] = cmd.Description;
                        }
                        offerNode["availableQuantity"] = cmd.Quantity;
                        var pricing = offerNode["pricingSummary"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
                        pricing["price"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["value"] = cmd.Price.ToString("F2", CultureInfo.InvariantCulture),
                            ["currency"] = string.IsNullOrWhiteSpace(cmd.Currency) ? "USD" : cmd.Currency
                        };
                        offerNode["pricingSummary"] = pricing;

                        EbayActionResult? putOfferError = null;
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            if (attempt > 0)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(800 * attempt), ct);
                            }

                            using var putOfferReq = EbayHttpHelpers.CreateAuthorizedRequest(
                                HttpMethod.Put,
                                $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(pqRes.OfferId)}",
                                accessToken,
                                effectiveMarketplace,
                                offerNode);
                            using var putOfferResp = await _http.SendAsync(putOfferReq, ct);
                            if (putOfferResp.IsSuccessStatusCode)
                            {
                                putOfferError = null;
                                break;
                            }

                            var errBody = await putOfferResp.Content.ReadAsStringAsync(ct);
                            var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(putOfferResp.StatusCode, errBody);
                            putOfferError = new EbayActionResult(outcome, cmd.EbayItemId, pqRes.OfferId, EbayHttpHelpers.ExtractRequestId(putOfferResp), code, msg);

                            var isTransientEbayFramework =
                                (msg?.Contains("Web Service framework internal error", StringComparison.OrdinalIgnoreCase) ?? false)
                                || (msg?.Contains("System error. Unable to process your request", StringComparison.OrdinalIgnoreCase) ?? false)
                                || (int)putOfferResp.StatusCode >= 500;
                            if (!isTransientEbayFramework)
                            {
                                break;
                            }
                        }

                        if (putOfferError is not null)
                        {
                            return putOfferError;
                        }
                    }
                }
            }

            return pqRes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, cmd.EbayItemId, cmd.OfferId, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    public async Task<EbayActionResult> RevisePriceQuantityAsync(string accessToken, EbayReviseListingCommand cmd, CancellationToken ct)
    {
        try
        {
            var sku = cmd.Sku ?? cmd.EbayItemId;
            var offer = string.IsNullOrWhiteSpace(cmd.OfferId)
                ? await TryGetPrimaryOfferAsync(accessToken, sku, ct, preferredListingId: cmd.EbayItemId)
                : new OfferSnapshot(cmd.OfferId, cmd.EbayItemId, cmd.MarketplaceId, string.Empty, "PUBLISHED", cmd.Price, cmd.Currency, cmd.Quantity);

            var payload = new
            {
                requests = new[]
                {
                    new
                    {
                        sku,
                        shipToLocationAvailability = new { quantity = cmd.Quantity },
                        offers = offer is null ? null : new[]
                        {
                            new
                            {
                                offerId = offer.OfferId,
                                availableQuantity = cmd.Quantity,
                                price = new { value = cmd.Price.ToString("F2", CultureInfo.InvariantCulture), currency = cmd.Currency }
                            }
                        }
                    }
                }
            };

            var effectiveMarketplace = NormalizeInventoryMarketplace(offer?.MarketplaceId ?? cmd.MarketplaceId);
            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Post,
                $"{_options.ApiBaseUrl}/sell/inventory/v1/bulk_update_price_quantity",
                accessToken,
                effectiveMarketplace,
                payload);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var reqId = EbayHttpHelpers.ExtractRequestId(resp);

            if (!resp.IsSuccessStatusCode)
            {
                var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(resp.StatusCode, body);
                return new EbayActionResult(outcome, cmd.EbayItemId, offer?.OfferId, reqId, code, msg);
            }

            return new EbayActionResult(EbayRelistOutcomeKind.Succeeded, cmd.EbayItemId, offer?.OfferId, reqId, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, cmd.EbayItemId, cmd.OfferId, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    public async Task<EbayActionResult> WithdrawOfferAsync(string accessToken, EbayDelistCommand cmd, CancellationToken ct)
    {
        try
        {
            var offerId = cmd.OfferId;
            string? marketplaceId = null;
            if (string.IsNullOrWhiteSpace(offerId) && !string.IsNullOrWhiteSpace(cmd.Sku))
            {
                var primaryOffer = await TryGetPrimaryOfferAsync(accessToken, cmd.Sku, ct, preferredListingId: cmd.EbayItemId);
                if (primaryOffer is not null && string.Equals(primaryOffer.Status, "UNPUBLISHED", StringComparison.OrdinalIgnoreCase))
                {
                    return new EbayActionResult(EbayRelistOutcomeKind.Succeeded, cmd.EbayItemId, primaryOffer.OfferId, null, "OFFER_ALREADY_UNPUBLISHED", null);
                }
                offerId = primaryOffer?.OfferId;
                marketplaceId = primaryOffer?.MarketplaceId;
            }

            if (string.IsNullOrWhiteSpace(offerId))
            {
                return new EbayActionResult(EbayRelistOutcomeKind.FailedKnown, cmd.EbayItemId, null, null, "OFFER_NOT_FOUND", "No Sell Inventory offerId found for this SKU.");
            }

            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Post,
                $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(offerId)}/withdraw",
                accessToken,
                NormalizeInventoryMarketplace(marketplaceId));
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var reqId = EbayHttpHelpers.ExtractRequestId(resp);

            if (!resp.IsSuccessStatusCode)
            {
                var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(resp.StatusCode, body);
                return new EbayActionResult(outcome, cmd.EbayItemId, offerId, reqId, code, msg);
            }

            return new EbayActionResult(EbayRelistOutcomeKind.Succeeded, cmd.EbayItemId, offerId, reqId, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, cmd.EbayItemId, cmd.OfferId, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    public async Task<EbayRelistResult> RelistViaInventoryOfferAsync(string accessToken, EbayRelistCommand cmd, CancellationToken ct)
    {
        try
        {
            var sku = cmd.Sku ?? cmd.EbayItemId;
            var offer = await TryGetPrimaryOfferAsync(accessToken, sku, ct);
            if (offer is null)
            {
                return new EbayRelistResult(EbayRelistOutcomeKind.FailedKnown, null, null, null, "OFFER_NOT_FOUND", $"No Inventory API offer found for SKU '{sku}'.");
            }

            var effectiveMarketplace = NormalizeInventoryMarketplace(offer.MarketplaceId ?? cmd.MarketplaceId);

            // If offer is already PUBLISHED on eBay, return its active listingId without duplicating
            if (string.Equals(offer.Status, "PUBLISHED", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(offer.ListingId))
            {
                return new EbayRelistResult(EbayRelistOutcomeKind.Succeeded, offer.ListingId, null, null, null, null);
            }

            // NOTE: Never call bulk_update_price_quantity on an UNPUBLISHED/ended offer — eBay rejects it with errorId 25002
            // ("You are not allowed to revise an ended item"). Instead, update the unpublished offer via PUT /offer/{offerId}
            // only if price or quantity changed, then republish via POST /offer/{offerId}/publish.
            var desiredQty = Math.Max(1, cmd.Quantity);
            var needsOfferUpdate = (cmd.Price > 0 && Math.Abs(offer.Price - cmd.Price) >= 0.01m)
                || offer.Quantity != desiredQty;

            if (needsOfferUpdate)
            {
                var updateErr = await UpdateUnpublishedOfferPriceQuantityAsync(accessToken, sku, offer.OfferId, effectiveMarketplace, cmd.Price, cmd.Currency, desiredQty, ct);
                if (updateErr is not null)
                {
                    return new EbayRelistResult(updateErr.Outcome, null, updateErr.ExternalRequestId, null, updateErr.ErrorCode, updateErr.SanitizedErrorMessage);
                }
            }

            var pub = await PublishOfferAsync(accessToken, offer.OfferId, effectiveMarketplace, ct);
            return new EbayRelistResult(pub.Outcome, pub.EbayItemId, pub.ExternalRequestId, null, pub.ErrorCode, pub.SanitizedErrorMessage);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayRelistResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, null, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    private async Task<EbayActionResult?> UpdateUnpublishedOfferPriceQuantityAsync(
        string accessToken,
        string sku,
        string offerId,
        string effectiveMarketplace,
        decimal price,
        string currency,
        int quantity,
        CancellationToken ct)
    {
        // 1. Ensure inventory item availability quantity covers the offer quantity
        var encodedSku = Uri.EscapeDataString(sku);
        using (var getInvReq = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item/{encodedSku}",
            accessToken,
            marketplaceId: null))
        using (var getInvResp = await _http.SendAsync(getInvReq, ct))
        {
            if (getInvResp.IsSuccessStatusCode)
            {
                var invBody = await getInvResp.Content.ReadAsStringAsync(ct);
                var invNode = System.Text.Json.Nodes.JsonNode.Parse(invBody)?.AsObject();
                if (invNode is not null)
                {
                    invNode.Remove("sku");
                    var avail = invNode["availability"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
                    var ship = avail["shipToLocationAvailability"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
                    ship["quantity"] = quantity;
                    avail["shipToLocationAvailability"] = ship;
                    invNode["availability"] = avail;

                    using var putInvReq = EbayHttpHelpers.CreateAuthorizedRequest(
                        HttpMethod.Put,
                        $"{_options.ApiBaseUrl}/sell/inventory/v1/inventory_item/{encodedSku}",
                        accessToken,
                        marketplaceId: null,
                        invNode);
                    using var putInvResp = await _http.SendAsync(putInvReq, ct);
                    if (!putInvResp.IsSuccessStatusCode)
                    {
                        var errBody = await putInvResp.Content.ReadAsStringAsync(ct);
                        var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(putInvResp.StatusCode, errBody);
                        return new EbayActionResult(outcome, null, offerId, EbayHttpHelpers.ExtractRequestId(putInvResp), code, msg);
                    }
                }
            }
        }

        // 2. Fetch full unpublished offer, patch availableQuantity & price, strip read-only fields, and PUT /offer/{offerId}
        using var getOfferReq = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(offerId)}",
            accessToken,
            effectiveMarketplace);
        using var getOfferResp = await _http.SendAsync(getOfferReq, ct);
        if (!getOfferResp.IsSuccessStatusCode)
        {
            var errBody = await getOfferResp.Content.ReadAsStringAsync(ct);
            var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(getOfferResp.StatusCode, errBody);
            return new EbayActionResult(outcome, null, offerId, EbayHttpHelpers.ExtractRequestId(getOfferResp), code, msg);
        }

        var offerBody = await getOfferResp.Content.ReadAsStringAsync(ct);
        var offerNode = System.Text.Json.Nodes.JsonNode.Parse(offerBody)?.AsObject();
        if (offerNode is null) return null;

        // Remove read-only properties rejected by updateOffer
        offerNode.Remove("offerId");
        offerNode.Remove("sku");
        offerNode.Remove("marketplaceId");
        offerNode.Remove("format");
        offerNode.Remove("status");
        offerNode.Remove("listing");

        offerNode["availableQuantity"] = quantity;
        if (price > 0)
        {
            var pricing = offerNode["pricingSummary"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
            pricing["price"] = new System.Text.Json.Nodes.JsonObject
            {
                ["value"] = price.ToString("F2", CultureInfo.InvariantCulture),
                ["currency"] = string.IsNullOrWhiteSpace(currency) ? "USD" : currency
            };
            offerNode["pricingSummary"] = pricing;
        }

        using var putOfferReq = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Put,
            $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(offerId)}",
            accessToken,
            effectiveMarketplace,
            offerNode);
        using var putOfferResp = await _http.SendAsync(putOfferReq, ct);
        if (!putOfferResp.IsSuccessStatusCode)
        {
            var errBody = await putOfferResp.Content.ReadAsStringAsync(ct);
            var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(putOfferResp.StatusCode, errBody);
            return new EbayActionResult(outcome, null, offerId, EbayHttpHelpers.ExtractRequestId(putOfferResp), code, msg);
        }

        return null;
    }

    private static string NormalizeInventoryMarketplace(string? marketplaceId) =>
        string.IsNullOrWhiteSpace(marketplaceId)
        || string.Equals(marketplaceId, "EBAY_MOTORS_US", StringComparison.OrdinalIgnoreCase)
            ? "EBAY_MOTORS"
            : marketplaceId.Trim();

    private async Task<EbayActionResult> PublishOfferAsync(string accessToken, string offerId, string marketplaceId, CancellationToken ct)
    {
        var effectiveMarketplace = NormalizeInventoryMarketplace(marketplaceId);
        using var pubReq = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Post,
            $"{_options.ApiBaseUrl}/sell/inventory/v1/offer/{Uri.EscapeDataString(offerId)}/publish",
            accessToken,
            effectiveMarketplace);
        using var pubResp = await _http.SendAsync(pubReq, ct);
        var pubBody = await pubResp.Content.ReadAsStringAsync(ct);
        var reqId = EbayHttpHelpers.ExtractRequestId(pubResp);

        if (!pubResp.IsSuccessStatusCode)
        {
            var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(pubResp.StatusCode, pubBody);
            return new EbayActionResult(outcome, null, offerId, reqId, code, msg);
        }

        string? listingId = null;
        if (!string.IsNullOrWhiteSpace(pubBody))
        {
            using var doc = JsonDocument.Parse(pubBody);
            if (doc.RootElement.TryGetProperty("listingId", out var lid)) listingId = lid.GetString();
        }

        return new EbayActionResult(EbayRelistOutcomeKind.Succeeded, listingId, offerId, reqId, null, null);
    }

    private sealed record OfferSnapshot(string OfferId, string? ListingId, string MarketplaceId, string CategoryId, string Status, decimal Price, string Currency, int Quantity, string? ListingDescription = null);

    private async Task<OfferSnapshot?> TryGetPrimaryOfferAsync(
        string accessToken,
        string sku,
        CancellationToken ct,
        string? preferredListingId = null)
    {
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/inventory/v1/offer?sku={Uri.EscapeDataString(sku)}",
            accessToken);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("offers", out var offers) || offers.ValueKind != JsonValueKind.Array || offers.GetArrayLength() == 0)
        {
            return null;
        }

        // Prefer: (1) exact matching listingId, (2) any PUBLISHED offer, (3) any offer with a listingId, (4) offers[0].
        JsonElement chosen = offers[0];
        var bestRank = -1;
        foreach (var candidate in offers.EnumerateArray())
        {
            var candListingId = candidate.TryGetProperty("listing", out var clObj) && clObj.TryGetProperty("listingId", out var clid)
                ? clid.GetString()
                : null;
            var candStatus = candidate.TryGetProperty("status", out var csEl) ? csEl.GetString() ?? string.Empty : string.Empty;
            var isPublished = string.Equals(candStatus, "PUBLISHED", StringComparison.OrdinalIgnoreCase);

            var rank = 0;
            if (!string.IsNullOrWhiteSpace(preferredListingId)
                && string.Equals(candListingId, preferredListingId, StringComparison.OrdinalIgnoreCase))
            {
                rank = isPublished ? 4 : 3;
            }
            else if (isPublished)
            {
                rank = 2;
            }
            else if (!string.IsNullOrWhiteSpace(candListingId))
            {
                rank = 1;
            }

            if (rank > bestRank)
            {
                bestRank = rank;
                chosen = candidate;
            }
        }

        var first = chosen;
        var offerId = first.TryGetProperty("offerId", out var oid) ? oid.GetString() ?? string.Empty : string.Empty;
        var listingId = first.TryGetProperty("listing", out var lObj) && lObj.TryGetProperty("listingId", out var lid) ? lid.GetString() : null;
        var mp = first.TryGetProperty("marketplaceId", out var mpEl) ? mpEl.GetString() ?? "EBAY_MOTORS_US" : "EBAY_MOTORS_US";
        var cat = first.TryGetProperty("categoryId", out var cEl) ? cEl.GetString() ?? string.Empty : string.Empty;
        var status = first.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? "UNPUBLISHED" : "UNPUBLISHED";
        var qty = first.TryGetProperty("availableQuantity", out var qEl) ? qEl.GetInt32() : 0;
        var listingDesc = first.TryGetProperty("listingDescription", out var ldEl) ? ldEl.GetString() : null;

        decimal price = 0m;
        string currency = "USD";
        if (first.TryGetProperty("pricingSummary", out var ps) && ps.TryGetProperty("price", out var pr))
        {
            if (pr.TryGetProperty("value", out var vEl) && decimal.TryParse(vEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                price = parsed;
            if (pr.TryGetProperty("currency", out var curEl) && curEl.GetString() is string cur)
                currency = cur;
        }

        return new OfferSnapshot(offerId, listingId, mp, cat, status, price, currency, qty, listingDesc);
    }
}
