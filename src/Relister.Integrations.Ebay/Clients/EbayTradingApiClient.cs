using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Domain.Enums;

namespace Relister.Integrations.Ebay.Clients;

/// <summary>
/// Live eBay Trading API XML client (https://api(.sandbox).ebay.com/ws/api.dll) using OAuth IAF token.
/// Enables syncing, revising, delisting, and relisting legacy Seller Hub, File Exchange, and Hollander eLink
/// listings that were NOT created via Sell Inventory API.
/// Default SiteID = 100 (eBay Motors US), Compatibility Level = 1193.
/// </summary>
public sealed class EbayTradingApiClient
{
    private static readonly XNamespace Ns = "urn:ebay:apis:eBLBaseComponents";
    private const string CompatibilityLevel = "1193";
    private const string MotorsUsSiteId = "100";

    private readonly HttpClient _http;
    private readonly EbayIntegrationOptions _options;

    public EbayTradingApiClient(HttpClient http, EbayIntegrationOptions options)
    {
        _http = http;
        _options = options;
    }

    private string TradingEndpointUrl => $"{_options.ApiBaseUrl}/ws/api.dll";

    public async Task<IReadOnlyList<EbaySyncedListing>> GetMyeBaySellingAsync(string accessToken, CancellationToken ct)
    {
        var all = new List<EbaySyncedListing>();
        const int maxPages = 15;

        for (int page = 1; page <= maxPages; page++)
        {
            var xmlBody = new XDocument(
                new XElement(Ns + "GetMyeBaySellingRequest",
                    new XElement(Ns + "ActiveList",
                        new XElement(Ns + "Include", "true"),
                        new XElement(Ns + "Pagination",
                            new XElement(Ns + "EntriesPerPage", "100"),
                            new XElement(Ns + "PageNumber", page))),
                    new XElement(Ns + "UnsoldList",
                        new XElement(Ns + "Include", "true"),
                        new XElement(Ns + "DurationInDays", "60"),
                        new XElement(Ns + "Pagination",
                            new XElement(Ns + "EntriesPerPage", "100"),
                            new XElement(Ns + "PageNumber", page))),
                    new XElement(Ns + "DetailLevel", "ReturnAll"))).ToString(SaveOptions.DisableFormatting);

            var (ok, respXml, _, _, _, _) = await SendTradingCallAsync(accessToken, "GetMyeBaySelling", xmlBody, ct);
            if (!ok || string.IsNullOrWhiteSpace(respXml)) break;

            var pageItems = ParseMyeBaySellingXml(respXml);
            if (pageItems.Count == 0) break;
            all.AddRange(pageItems);

            // Check PaginationResult/TotalNumberOfPages so we never fetch an unnecessary empty page
            var totalPages = ExtractMaxTotalPages(respXml);
            if (totalPages > 0 && page >= totalPages) break;
            if (totalPages == 0 && pageItems.Count < 100) break;
        }

        return all;
    }

    private static int ExtractMaxTotalPages(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null) return 0;
            var ns = root.Name.Namespace;
            int max = 0;
            foreach (var listName in new[] { "ActiveList", "UnsoldList" })
            {
                var tpStr = root.Element(ns + listName)?
                    .Element(ns + "PaginationResult")?
                    .Element(ns + "TotalNumberOfPages")?.Value;
                if (int.TryParse(tpStr, out var tp) && tp > max) max = tp;
            }
            return max;
        }
        catch
        {
            return 0;
        }
    }

    public async Task<EbayObservedState> GetItemStateAsync(string accessToken, string ebayItemId, CancellationToken ct)
    {
        try
        {
            var xmlBody = new XDocument(
                new XElement(Ns + "GetItemRequest",
                    new XElement(Ns + "ItemID", ebayItemId),
                    new XElement(Ns + "DetailLevel", "ReturnAll"),
                    new XElement(Ns + "IncludeItemCompatibilityList", "true"))).ToString(SaveOptions.DisableFormatting);

            var (ok, respXml, _, code, msg, _) = await SendTradingCallAsync(accessToken, "GetItem", xmlBody, ct);
            if (!ok || string.IsNullOrWhiteSpace(respXml))
            {
                return new EbayObservedState(false, ListingStatus.Unknown, null, 0, null, IsAmbiguous: false, RawSummary: $"{code}: {msg}");
            }

            var doc = XDocument.Parse(respXml);
            var item = doc.Root?.Element(Ns + "Item");
            if (item is null)
            {
                return new EbayObservedState(false, ListingStatus.Unknown, null, 0, null);
            }

            var statusText = item.Element(Ns + "SellingStatus")?.Element(Ns + "ListingStatus")?.Value ?? string.Empty;
            var isActive = string.Equals(statusText, "Active", StringComparison.OrdinalIgnoreCase);
            var qtyTotal = int.TryParse(item.Element(Ns + "Quantity")?.Value, out var q) ? q : 0;
            var qtySold = int.TryParse(item.Element(Ns + "SellingStatus")?.Element(Ns + "QuantitySold")?.Value, out var qs) ? qs : 0;
            var remaining = Math.Max(0, qtyTotal - qtySold);
            decimal? price = decimal.TryParse(
                item.Element(Ns + "SellingStatus")?.Element(Ns + "CurrentPrice")?.Value,
                NumberStyles.Any,
                CultureInfo.InvariantCulture,
                out var pr) ? pr : null;

            return new EbayObservedState(
                Found: true,
                Status: isActive ? ListingStatus.Active : ListingStatus.Ended,
                ActiveItemId: isActive ? ebayItemId : null,
                Quantity: remaining,
                Price: price,
                IsAmbiguous: false,
                RawSummary: $"TradingApi GetItem status={statusText}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayObservedState(false, ListingStatus.Unknown, null, 0, null, IsAmbiguous: true, RawSummary: ex.Message);
        }
    }

    public async Task<EbayActionResult> ReviseFixedPriceItemAsync(string accessToken, EbayReviseListingCommand cmd, CancellationToken ct)
    {
        try
        {
            var itemEl = new XElement(Ns + "Item",
                new XElement(Ns + "ItemID", cmd.EbayItemId));

            if (!string.IsNullOrWhiteSpace(cmd.Title)) itemEl.Add(new XElement(Ns + "Title", cmd.Title.Trim()));
            if (cmd.Subtitle is not null) itemEl.Add(new XElement(Ns + "SubTitle", cmd.Subtitle.Trim()));
            if (!string.IsNullOrWhiteSpace(cmd.Sku)) itemEl.Add(new XElement(Ns + "SKU", cmd.Sku.Trim()));
            if (cmd.Price > 0) itemEl.Add(new XElement(Ns + "StartPrice", cmd.Price.ToString("F2", CultureInfo.InvariantCulture)));
            if (cmd.Quantity >= 0) itemEl.Add(new XElement(Ns + "Quantity", cmd.Quantity));
            if (!string.IsNullOrWhiteSpace(cmd.Description)) itemEl.Add(new XElement(Ns + "Description", cmd.Description));
            if (!string.IsNullOrWhiteSpace(cmd.ConditionId)) itemEl.Add(new XElement(Ns + "ConditionID", cmd.ConditionId));
            if (cmd.ConditionDescription is not null) itemEl.Add(new XElement(Ns + "ConditionDescription", cmd.ConditionDescription.Trim()));

            if (cmd.ImageUrls is { Count: > 0 })
            {
                var picDetails = new XElement(Ns + "PictureDetails");
                foreach (var url in cmd.ImageUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Take(24))
                {
                    picDetails.Add(new XElement(Ns + "PictureURL", url.Trim()));
                }
                itemEl.Add(picDetails);
            }

            if (cmd.Aspects is { Count: > 0 })
            {
                var specs = new XElement(Ns + "ItemSpecifics");
                foreach (var kv in cmd.Aspects)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value.Length == 0) continue;
                    var nvl = new XElement(Ns + "NameValueList", new XElement(Ns + "Name", kv.Key.Trim()));
                    foreach (var v in kv.Value.Where(x => !string.IsNullOrWhiteSpace(x)))
                    {
                        nvl.Add(new XElement(Ns + "Value", v.Trim()));
                    }
                    specs.Add(nvl);
                }
                itemEl.Add(specs);
            }

            var xmlBody = new XDocument(new XElement(Ns + "ReviseFixedPriceItemRequest", itemEl))
                .ToString(SaveOptions.DisableFormatting);

            var (ok, respXml, reqId, code, msg, isRateLimited) = await SendTradingCallAsync(accessToken, "ReviseFixedPriceItem", xmlBody, ct);
            if (!ok)
            {
                return new EbayActionResult(isRateLimited ? EbayRelistOutcomeKind.RateLimited : EbayRelistOutcomeKind.FailedKnown, cmd.EbayItemId, null, reqId, code ?? "TRADING_REVISE_FAILED", msg);
            }

            var parsed = ParseTradingActionXml(respXml);
            return parsed.Succeeded
                ? new EbayActionResult(EbayRelistOutcomeKind.Succeeded, parsed.ItemId ?? cmd.EbayItemId, null, reqId, null, null)
                : new EbayActionResult(EbayRelistOutcomeKind.FailedKnown, cmd.EbayItemId, null, reqId, parsed.ErrorCode ?? "TRADING_ERROR", parsed.ErrorMessage);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, cmd.EbayItemId, null, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    public async Task<EbayActionResult> EndFixedPriceItemAsync(string accessToken, EbayDelistCommand cmd, CancellationToken ct)
    {
        try
        {
            var reason = NormalizeEndingReason(cmd.Reason);
            var xmlBody = new XDocument(
                new XElement(Ns + "EndFixedPriceItemRequest",
                    new XElement(Ns + "ItemID", cmd.EbayItemId),
                    new XElement(Ns + "EndingReason", reason))).ToString(SaveOptions.DisableFormatting);

            var (ok, respXml, reqId, code, msg, isRateLimited) = await SendTradingCallAsync(accessToken, "EndFixedPriceItem", xmlBody, ct);
            if (!ok)
            {
                return new EbayActionResult(isRateLimited ? EbayRelistOutcomeKind.RateLimited : EbayRelistOutcomeKind.FailedKnown, cmd.EbayItemId, null, reqId, code ?? "TRADING_END_FAILED", msg);
            }

            var parsed = ParseTradingActionXml(respXml);
            return parsed.Succeeded
                ? new EbayActionResult(EbayRelistOutcomeKind.Succeeded, cmd.EbayItemId, null, reqId, null, null)
                : new EbayActionResult(EbayRelistOutcomeKind.FailedKnown, cmd.EbayItemId, null, reqId, parsed.ErrorCode ?? "TRADING_ERROR", parsed.ErrorMessage);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, cmd.EbayItemId, null, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    public async Task<EbayRelistResult> RelistFixedPriceItemAsync(string accessToken, EbayRelistCommand cmd, CancellationToken ct)
    {
        try
        {
            var itemEl = new XElement(Ns + "Item",
                new XElement(Ns + "ItemID", cmd.EbayItemId));
            if (cmd.Price > 0) itemEl.Add(new XElement(Ns + "StartPrice", cmd.Price.ToString("F2", CultureInfo.InvariantCulture)));
            if (cmd.Quantity > 0) itemEl.Add(new XElement(Ns + "Quantity", cmd.Quantity));

            var xmlBody = new XDocument(new XElement(Ns + "RelistFixedPriceItemRequest", itemEl))
                .ToString(SaveOptions.DisableFormatting);

            var (ok, respXml, reqId, code, msg, isRateLimited) = await SendTradingCallAsync(accessToken, "RelistFixedPriceItem", xmlBody, ct);
            if (!ok)
            {
                return new EbayRelistResult(isRateLimited ? EbayRelistOutcomeKind.RateLimited : EbayRelistOutcomeKind.FailedKnown, null, reqId, null, code ?? "TRADING_RELIST_FAILED", msg);
            }

            var parsed = ParseTradingActionXml(respXml);
            return parsed.Succeeded
                ? new EbayRelistResult(EbayRelistOutcomeKind.Succeeded, parsed.ItemId ?? cmd.EbayItemId, reqId, null, null, null)
                : new EbayRelistResult(EbayRelistOutcomeKind.FailedKnown, null, reqId, null, parsed.ErrorCode ?? "TRADING_ERROR", parsed.ErrorMessage);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayRelistResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, null, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private async Task<(bool Ok, string Body, string? RequestId, string? ErrorCode, string? ErrorMessage, bool IsRateLimited)> SendTradingCallAsync(
        string accessToken,
        string callName,
        string xmlBody,
        CancellationToken ct)
    {
        var payload = xmlBody.TrimStart().StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
            ? xmlBody
            : $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n{xmlBody}";

        using var req = new HttpRequestMessage(HttpMethod.Post, TradingEndpointUrl);
        req.Headers.TryAddWithoutValidation("X-EBAY-API-CALL-NAME", callName);
        req.Headers.TryAddWithoutValidation("X-EBAY-API-SITEID", MotorsUsSiteId);
        req.Headers.TryAddWithoutValidation("X-EBAY-API-COMPATIBILITY-LEVEL", CompatibilityLevel);
        req.Headers.TryAddWithoutValidation("X-EBAY-API-IAF-TOKEN", accessToken);
        req.Content = new StringContent(payload, Utf8NoBom, "text/xml");

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        var reqId = EbayHttpHelpers.ExtractRequestId(resp);

        if (!resp.IsSuccessStatusCode)
        {
            var is429 = resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests;
            return (false, body, reqId, $"TRADING_{(int)resp.StatusCode}", $"eBay Trading API returned HTTP {(int)resp.StatusCode}.", is429);
        }

        return (true, body, reqId, null, null, false);
    }

    /// <summary>
    /// Parses eBay Trading API GetMyeBaySellingResponse XML (both ActiveList and UnsoldList)
    /// into normalized EbaySyncedListing records with hydrated ListingDetailsDto snapshot JSON.
    /// </summary>
    public static IReadOnlyList<EbaySyncedListing> ParseMyeBaySellingXml(string xml)
    {
        var results = new List<EbaySyncedListing>();
        if (string.IsNullOrWhiteSpace(xml)) return results;

        var doc = XDocument.Parse(xml);
        var root = doc.Root;
        if (root is null) return results;

        var ns = root.Name.Namespace;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void ExtractList(string listName, ListingStatus status)
        {
            var items = root.Element(ns + listName)?.Element(ns + "ItemArray")?.Elements(ns + "Item");
            if (items is null) return;

            foreach (var item in items)
            {
                var itemId = item.Element(ns + "ItemID")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(itemId) || !seen.Add(itemId)) continue;

                var sku = item.Element(ns + "SKU")?.Value?.Trim();
                var title = item.Element(ns + "Title")?.Value?.Trim() ?? itemId;
                var catId = item.Element(ns + "PrimaryCategory")?.Element(ns + "CategoryID")?.Value?.Trim() ?? string.Empty;
                var condId = item.Element(ns + "ConditionID")?.Value?.Trim() ?? "3000";
                var condDesc = item.Element(ns + "ConditionDescription")?.Value?.Trim();

                var priceEl = item.Element(ns + "SellingStatus")?.Element(ns + "CurrentPrice")
                    ?? item.Element(ns + "BuyItNowPrice")
                    ?? item.Element(ns + "StartPrice");
                var price = decimal.TryParse(priceEl?.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var pr) ? pr : 0m;
                var currency = priceEl?.Attribute("currencyID")?.Value ?? "USD";

                var qtyAvail = int.TryParse(item.Element(ns + "QuantityAvailable")?.Value, out var qa)
                    ? qa
                    : (int.TryParse(item.Element(ns + "Quantity")?.Value, out var q) ? q : 1);

                var images = new List<string>();
                var picDetails = item.Element(ns + "PictureDetails");
                if (picDetails is not null)
                {
                    foreach (var p in picDetails.Elements(ns + "PictureURL"))
                    {
                        var u = p.Value?.Trim();
                        if (!string.IsNullOrWhiteSpace(u) && !images.Contains(u)) images.Add(u);
                    }
                    var gallery = picDetails.Element(ns + "GalleryURL")?.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(gallery) && images.Count == 0) images.Add(gallery);
                }

                var hasVariations = item.Element(ns + "Variations") is not null;
                var listingType = item.Element(ns + "ListingType")?.Value ?? "FixedPriceItem";
                var format = hasVariations
                    ? ListingFormat.MultiVariation
                    : listingType.Contains("FixedPrice", StringComparison.OrdinalIgnoreCase)
                        ? ListingFormat.FixedPrice
                        : ListingFormat.Auction;

                DateTimeOffset? endedAt = null;
                if (status == ListingStatus.Ended)
                {
                    var endStr = item.Element(ns + "ListingDetails")?.Element(ns + "EndTime")?.Value;
                    endedAt = DateTimeOffset.TryParse(endStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                        ? dt
                        : DateTimeOffset.UtcNow;
                }

                var details = new ListingDetailsDto(
                    Subtitle: item.Element(ns + "SubTitle")?.Value?.Trim(),
                    ConditionId: condId,
                    ConditionDescription: condDesc,
                    Description: item.Element(ns + "Description")?.Value?.Trim(),
                    Brand: null,
                    ManufacturerPartNumber: null,
                    OemPartNumber: null,
                    InterchangePartNumber: null,
                    PlacementOnVehicle: null,
                    UniversalFitment: false,
                    Warranty: null,
                    Prop65Warning: null,
                    ImageUrls: images,
                    WeightLbs: null,
                    PackageLengthIn: null,
                    PackageWidthIn: null,
                    PackageDepthIn: null,
                    DispatchTimeMax: int.TryParse(item.Element(ns + "DispatchTimeMax")?.Value, out var dm) ? dm : 1,
                    ShippingProfileName: null,
                    ReturnProfileName: null,
                    PaymentProfileName: null,
                    FitmentVehicles: null);

                results.Add(new EbaySyncedListing(
                    EbayItemId: itemId,
                    Sku: sku,
                    MarketplaceId: "EBAY_MOTORS_US",
                    CategoryId: catId,
                    Title: title,
                    Price: price,
                    Currency: currency,
                    Quantity: status == ListingStatus.Active ? qtyAvail : Math.Max(1, qtyAvail),
                    Status: status,
                    Format: format,
                    ManagementSource: EbayManagementSource.TradingApi,
                    HasVariations: hasVariations,
                    HasFitment: false,
                    EndedAt: endedAt,
                    SanitizedSnapshotJson: JsonSerializer.Serialize(details)));
            }
        }

        ExtractList("ActiveList", ListingStatus.Active);
        ExtractList("UnsoldList", ListingStatus.Ended);
        return results;
    }

    public static (bool Succeeded, string? ItemId, string? ErrorCode, string? ErrorMessage) ParseTradingActionXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return (false, null, "EMPTY_RESPONSE", "Empty response from eBay Trading API.");
        }

        var doc = XDocument.Parse(xml);
        var root = doc.Root;
        if (root is null) return (false, null, "INVALID_XML", "Malformed XML from eBay Trading API.");

        var ns = root.Name.Namespace;
        var ack = root.Element(ns + "Ack")?.Value ?? string.Empty;
        var itemId = root.Element(ns + "ItemID")?.Value?.Trim();

        if (string.Equals(ack, "Success", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ack, "Warning", StringComparison.OrdinalIgnoreCase))
        {
            return (true, itemId, null, null);
        }

        var firstErr = root.Elements(ns + "Errors")
            .FirstOrDefault(e => string.Equals(e.Element(ns + "SeverityCode")?.Value, "Error", StringComparison.OrdinalIgnoreCase))
            ?? root.Elements(ns + "Errors").FirstOrDefault();

        var errCode = firstErr?.Element(ns + "ErrorCode")?.Value?.Trim();
        var errMsg = firstErr?.Element(ns + "LongMessage")?.Value?.Trim()
            ?? firstErr?.Element(ns + "ShortMessage")?.Value?.Trim()
            ?? $"eBay Trading API returned Ack={ack}.";

        return (false, itemId, errCode, errMsg);
    }

    private static string NormalizeEndingReason(string? reason) => (reason ?? string.Empty).Trim() switch
    {
        "LostOrBroken" => "LostOrBroken",
        "Incorrect" => "Incorrect",
        "OtherListingError" => "OtherListingError",
        "SellToHighBidder" => "SellToHighBidder",
        _ => "NotAvailable"
    };
}
