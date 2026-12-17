using System.Globalization;
using System.Text.Json;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;

namespace Relister.Integrations.Ebay.Clients;

/// <summary>
/// Live eBay Sell Fulfillment API client (GET /sell/fulfillment/v1/order) for automatic sold-item detection
/// and the Orders &amp; Sold Parts dashboard.
/// </summary>
public sealed class EbaySellFulfillmentClient
{
    private readonly HttpClient _http;
    private readonly EbayIntegrationOptions _options;

    public EbaySellFulfillmentClient(HttpClient http, EbayIntegrationOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<IReadOnlyList<EbaySoldLineItem>> GetRecentSoldLineItemsAsync(
        string accessToken,
        DateTimeOffset sinceUtc,
        CancellationToken ct)
    {
        var body = await FetchOrdersJsonAsync(accessToken, sinceUtc, 100, ct);
        return body is null ? Array.Empty<EbaySoldLineItem>() : ParseOrdersJson(body);
    }

    public async Task<IReadOnlyList<EbayOrderDto>> GetRecentOrdersAsync(
        string accessToken,
        DateTimeOffset sinceUtc,
        int limit,
        CancellationToken ct)
    {
        var body = await FetchOrdersJsonAsync(accessToken, sinceUtc, Math.Clamp(limit, 1, 200), ct);
        return body is null ? Array.Empty<EbayOrderDto>() : ParseFullOrdersJson(body, _options.IsProduction);
    }

    private async Task<string?> FetchOrdersJsonAsync(
        string accessToken,
        DateTimeOffset sinceUtc,
        int limit,
        CancellationToken ct)
    {
        var filterIso = sinceUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var url = $"{_options.ApiBaseUrl}/sell/fulfillment/v1/order?filter=creationdate:%5B{Uri.EscapeDataString(filterIso)}..%5D&limit={limit}";

        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            url,
            accessToken,
            marketplaceId: null);

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode || resp.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return null;
        }

        return await resp.Content.ReadAsStringAsync(ct);
    }

    public static IReadOnlyList<EbayOrderDto> ParseFullOrdersJson(string json, bool isProduction)
    {
        var list = new List<EbayOrderDto>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        var itemUrlBase = isProduction ? "https://www.ebay.com/itm/" : "https://www.sandbox.ebay.com/itm/";

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("orders", out var orders) || orders.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var order in orders.EnumerateArray())
        {
            var orderId = order.TryGetProperty("orderId", out var oid) ? oid.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(orderId)) continue;

            var createdAt = order.TryGetProperty("creationDate", out var cd)
                && DateTimeOffset.TryParse(cd.GetString(), out var parsedDate)
                ? parsedDate
                : DateTimeOffset.UtcNow;

            DateTimeOffset? lastMod = order.TryGetProperty("lastModifiedDate", out var lm)
                && DateTimeOffset.TryParse(lm.GetString(), out var parsedMod)
                ? parsedMod
                : null;

            var fulfillmentStatus = order.TryGetProperty("orderFulfillmentStatus", out var fs)
                ? fs.GetString() ?? "NOT_STARTED"
                : "NOT_STARTED";

            var paymentStatus = order.TryGetProperty("orderPaymentStatus", out var ps)
                ? ps.GetString() ?? "PENDING"
                : "PENDING";

            var cancelState = order.TryGetProperty("cancelStatus", out var cs)
                && cs.TryGetProperty("cancelState", out var cst)
                ? cst.GetString() ?? "NONE_REQUESTED"
                : "NONE_REQUESTED";

            var buyerUsername = order.TryGetProperty("buyer", out var buyer)
                && buyer.TryGetProperty("username", out var uname)
                ? uname.GetString() ?? "eBay Buyer"
                : "eBay Buyer";

            var totalAmount = 0m;
            var currency = "USD";
            if (order.TryGetProperty("pricingSummary", out var pricing)
                && pricing.TryGetProperty("total", out var totalEl))
            {
                if (totalEl.TryGetProperty("value", out var valEl)
                    && decimal.TryParse(valEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedTotal))
                {
                    totalAmount = parsedTotal;
                }
                if (totalEl.TryGetProperty("currency", out var curEl) && !string.IsNullOrWhiteSpace(curEl.GetString()))
                {
                    currency = curEl.GetString()!;
                }
            }

            string? shipToName = null;
            string? shipToLocation = null;
            string? shippingService = null;
            if (order.TryGetProperty("fulfillmentStartInstructions", out var fsi)
                && fsi.ValueKind == JsonValueKind.Array
                && fsi.GetArrayLength() > 0)
            {
                var firstInstr = fsi[0];
                if (firstInstr.TryGetProperty("shippingStep", out var step))
                {
                    if (step.TryGetProperty("shippingServiceCode", out var svc))
                    {
                        shippingService = svc.GetString();
                    }
                    if (step.TryGetProperty("shipTo", out var shipTo))
                    {
                        shipToName = shipTo.TryGetProperty("fullName", out var fn) ? fn.GetString() : null;
                        if (shipTo.TryGetProperty("contactAddress", out var addr))
                        {
                            var parts = new List<string>();
                            if (addr.TryGetProperty("city", out var city) && !string.IsNullOrWhiteSpace(city.GetString()))
                                parts.Add(city.GetString()!.Trim());
                            if (addr.TryGetProperty("stateOrProvince", out var st) && !string.IsNullOrWhiteSpace(st.GetString()))
                                parts.Add(st.GetString()!.Trim());
                            if (addr.TryGetProperty("postalCode", out var zip) && !string.IsNullOrWhiteSpace(zip.GetString()))
                                parts.Add(zip.GetString()!.Trim());
                            if (parts.Count > 0) shipToLocation = string.Join(", ", parts);
                        }
                    }
                }
            }

            var lineItemDtos = new List<EbayOrderLineItemDto>();
            DateTimeOffset? earliestShipBy = null;
            if (order.TryGetProperty("lineItems", out var lineItems) && lineItems.ValueKind == JsonValueKind.Array)
            {
                foreach (var li in lineItems.EnumerateArray())
                {
                    var lineItemId = li.TryGetProperty("lineItemId", out var liId) ? liId.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                    var legacyItemId = li.TryGetProperty("legacyItemId", out var lid) ? lid.GetString()?.Trim() : null;
                    var sku = li.TryGetProperty("sku", out var skuEl) ? skuEl.GetString()?.Trim() : null;
                    var title = li.TryGetProperty("title", out var tEl) ? tEl.GetString()?.Trim() ?? "eBay Part" : "eBay Part";
                    var qty = li.TryGetProperty("quantity", out var qEl) && qEl.TryGetInt32(out var qv) ? Math.Max(1, qv) : 1;
                    var liStatus = li.TryGetProperty("lineItemFulfillmentStatus", out var lfs) ? lfs.GetString() ?? fulfillmentStatus : fulfillmentStatus;

                    var lineTotal = 0m;
                    var lineCur = currency;
                    if (li.TryGetProperty("lineItemCost", out var lic))
                    {
                        if (lic.TryGetProperty("value", out var lv)
                            && decimal.TryParse(lv.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedLine))
                        {
                            lineTotal = parsedLine;
                        }
                        if (lic.TryGetProperty("currency", out var lc) && !string.IsNullOrWhiteSpace(lc.GetString()))
                        {
                            lineCur = lc.GetString()!;
                        }
                    }

                    DateTimeOffset? shipBy = null;
                    if (li.TryGetProperty("lineItemFulfillmentInstructions", out var lifi)
                        && lifi.TryGetProperty("shipByDate", out var sbd)
                        && DateTimeOffset.TryParse(sbd.GetString(), out var parsedShipBy))
                    {
                        shipBy = parsedShipBy;
                        if (!earliestShipBy.HasValue || parsedShipBy < earliestShipBy.Value)
                        {
                            earliestShipBy = parsedShipBy;
                        }
                    }

                    var itemUrl = !string.IsNullOrWhiteSpace(legacyItemId) && legacyItemId.All(char.IsDigit)
                        ? itemUrlBase + legacyItemId
                        : null;

                    lineItemDtos.Add(new EbayOrderLineItemDto(
                        lineItemId,
                        legacyItemId,
                        sku,
                        title,
                        qty,
                        lineTotal,
                        lineCur,
                        liStatus,
                        shipBy,
                        itemUrl));
                }
            }

            list.Add(new EbayOrderDto(
                orderId,
                createdAt,
                lastMod,
                fulfillmentStatus,
                paymentStatus,
                cancelState,
                buyerUsername,
                totalAmount,
                currency,
                shipToName,
                shipToLocation,
                shippingService,
                earliestShipBy,
                lineItemDtos));
        }

        return list.OrderByDescending(o => o.CreatedAt).ToList();
    }

    public static IReadOnlyList<EbaySoldLineItem> ParseOrdersJson(string json)
    {
        var sold = new List<EbaySoldLineItem>();
        if (string.IsNullOrWhiteSpace(json)) return sold;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("orders", out var orders) || orders.ValueKind != JsonValueKind.Array)
        {
            return sold;
        }

        foreach (var order in orders.EnumerateArray())
        {
            var cancelState = order.TryGetProperty("cancelStatus", out var cs)
                && cs.TryGetProperty("cancelState", out var cst)
                ? cst.GetString()
                : null;
            if (string.Equals(cancelState, "CANCELED", StringComparison.OrdinalIgnoreCase)) continue;

            var orderId = order.TryGetProperty("orderId", out var oid) ? oid.GetString() ?? string.Empty : string.Empty;
            var createdAt = order.TryGetProperty("creationDate", out var cd)
                && DateTimeOffset.TryParse(cd.GetString(), out var parsedDate)
                ? parsedDate
                : DateTimeOffset.UtcNow;

            if (!order.TryGetProperty("lineItems", out var lineItems) || lineItems.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var li in lineItems.EnumerateArray())
            {
                var legacyItemId = li.TryGetProperty("legacyItemId", out var lid) ? lid.GetString()?.Trim() : null;
                var sku = li.TryGetProperty("sku", out var skuEl) ? skuEl.GetString()?.Trim() : null;
                var qty = li.TryGetProperty("quantity", out var qEl) && qEl.TryGetInt32(out var qv) ? qv : 1;
                var title = li.TryGetProperty("title", out var tEl) ? tEl.GetString()?.Trim() : null;

                if (string.IsNullOrWhiteSpace(legacyItemId) && string.IsNullOrWhiteSpace(sku)) continue;

                sold.Add(new EbaySoldLineItem(
                    OrderId: orderId,
                    LegacyItemId: legacyItemId,
                    Sku: sku,
                    QuantitySold: Math.Max(1, qty),
                    SoldAt: createdAt,
                    Title: title));
            }
        }

        return sold;
    }
}
