using System.Globalization;
using System.Text.Json;
using Relister.Application.Abstractions;
using Relister.Domain.Enums;

namespace Relister.Integrations.Ebay.Clients;

/// <summary>
/// Live eBay GraphQL Listing API client (https://graphqlapi.ebay.com/graphql; Sandbox: https://graphqlapi.sandbox.ebay.com/graphql)
/// for Trading API &amp; legacy E-Link listings. Never mix Inventory API calls on listings originally created via Trading API / E-Link.
/// Note: Exact GraphQL input SDL subfields beyond listingIdentifier must be verified against live schema introspection on Sandbox onboarding.
/// </summary>
internal sealed class EbayGraphQlListingClient
{
    private readonly HttpClient _http;
    private readonly EbayIntegrationOptions _options;

    public EbayGraphQlListingClient(HttpClient http, EbayIntegrationOptions options)
    {
        _http = http;
        _options = options;
    }

    private string GraphQlUrl => $"{_options.GraphQlBaseUrl}/graphql";

    public async Task<IReadOnlyList<EbaySyncedListing>> SyncSellerListingsAsync(string accessToken, CancellationToken ct)
    {
        var query = """
            query SellerListings($limit: Int!) {
              sellerListings(limit: $limit) {
                listings {
                  listingId
                  sku
                  marketplaceId
                  categoryId
                  title
                  status
                  format
                  quantity
                  hasFitment
                  price { value currency }
                }
              }
            }
            """;

        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Post,
            GraphQlUrl,
            accessToken,
            "EBAY_MOTORS_US",
            new { query, variables = new { limit = 100 } });

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode || resp.StatusCode == System.Net.HttpStatusCode.NoContent) return Array.Empty<EbaySyncedListing>();

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<EbaySyncedListing>();

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("sellerListings", out var sl)
            || !sl.TryGetProperty("listings", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<EbaySyncedListing>();
        }

        var items = new List<EbaySyncedListing>();
        foreach (var el in list.EnumerateArray())
        {
            var id = el.TryGetProperty("listingId", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) continue;

            var statusText = el.TryGetProperty("status", out var stEl) ? stEl.GetString() ?? "ACTIVE" : "ACTIVE";
            var status = statusText.Equals("ACTIVE", StringComparison.OrdinalIgnoreCase) ? ListingStatus.Active : ListingStatus.Ended;
            var formatText = el.TryGetProperty("format", out var fmtEl) ? fmtEl.GetString() ?? "FIXED_PRICE" : "FIXED_PRICE";
            var format = formatText.Contains("AUCTION", StringComparison.OrdinalIgnoreCase) ? ListingFormat.Auction : ListingFormat.FixedPrice;

            decimal price = 0m;
            string currency = "USD";
            if (el.TryGetProperty("price", out var pr))
            {
                if (pr.TryGetProperty("value", out var vEl) && decimal.TryParse(vEl.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                    price = parsed;
                if (pr.TryGetProperty("currency", out var cEl) && cEl.GetString() is string cur)
                    currency = cur;
            }

            items.Add(new EbaySyncedListing(
                EbayItemId: id,
                Sku: el.TryGetProperty("sku", out var skuEl) ? skuEl.GetString() : null,
                MarketplaceId: el.TryGetProperty("marketplaceId", out var mpEl) ? mpEl.GetString() ?? "EBAY_MOTORS_US" : "EBAY_MOTORS_US",
                CategoryId: el.TryGetProperty("categoryId", out var catEl) ? catEl.GetString() ?? string.Empty : string.Empty,
                Title: el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? id : id,
                Price: price,
                Currency: currency,
                Quantity: el.TryGetProperty("quantity", out var qEl) ? qEl.GetInt32() : 0,
                Status: status,
                Format: format,
                ManagementSource: EbayManagementSource.GraphQlListingApi,
                HasVariations: false,
                HasFitment: el.TryGetProperty("hasFitment", out var fEl) && fEl.GetBoolean(),
                EndedAt: status == ListingStatus.Ended ? DateTimeOffset.UtcNow : null,
                SanitizedSnapshotJson: el.GetRawText()));
        }

        return items;
    }

    public async Task<EbayObservedState> GetListingStateAsync(string accessToken, string ebayItemId, CancellationToken ct)
    {
        try
        {
            var query = """
                query GetListing($listingId: String!) {
                  listing(listingId: $listingId) {
                    listingId
                    status
                    quantity
                    price { value currency }
                  }
                }
                """;

            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Post,
                GraphQlUrl,
                accessToken,
                "EBAY_MOTORS_US",
                new { query, variables = new { listingId = ebayItemId } });

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new EbayObservedState(false, ListingStatus.Unknown, null, 0, null, IsAmbiguous: (int)resp.StatusCode >= 500, RawSummary: $"HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("listing", out var listing)
                || listing.ValueKind != JsonValueKind.Object)
            {
                return new EbayObservedState(false, ListingStatus.Unknown, null, 0, null);
            }

            var statusText = listing.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? string.Empty : string.Empty;
            var active = statusText.Equals("ACTIVE", StringComparison.OrdinalIgnoreCase);
            var qty = listing.TryGetProperty("quantity", out var qEl) ? qEl.GetInt32() : 0;
            decimal? price = null;
            if (listing.TryGetProperty("price", out var pr) && pr.TryGetProperty("value", out var vEl)
                && decimal.TryParse(vEl.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            {
                price = parsed;
            }

            return new EbayObservedState(
                Found: true,
                Status: active ? ListingStatus.Active : ListingStatus.Ended,
                ActiveItemId: active ? ebayItemId : null,
                Quantity: qty,
                Price: price);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayObservedState(false, ListingStatus.Unknown, null, 0, null, IsAmbiguous: true, RawSummary: ex.Message);
        }
    }

    public async Task<EbayRelistResult> RelistAsync(string accessToken, EbayRelistCommand cmd, CancellationToken ct)
    {
        try
        {
            var mutation = """
                mutation RelistListing($input: RelistListingInput!) {
                  relistListing(input: $input) {
                    listingId
                    status
                  }
                }
                """;

            var variables = new
            {
                input = new
                {
                    listingIdentifier = new { listingId = cmd.EbayItemId },
                    marketplace = cmd.MarketplaceId,
                    quantity = cmd.Quantity,
                    price = new { value = cmd.Price.ToString("F2", CultureInfo.InvariantCulture), currency = cmd.Currency }
                }
            };

            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Post,
                GraphQlUrl,
                accessToken,
                cmd.MarketplaceId,
                new { query = mutation, variables });

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var reqId = EbayHttpHelpers.ExtractRequestId(resp);

            if (!resp.IsSuccessStatusCode)
            {
                var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(resp.StatusCode, body);
                return new EbayRelistResult(outcome, null, reqId, null, code, msg);
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
            {
                var (code, msg) = EbayHttpHelpers.TryParseEbayError(body);
                return new EbayRelistResult(EbayRelistOutcomeKind.FailedKnown, null, reqId, null, code ?? "GRAPHQL_ERROR", msg ?? "eBay GraphQL relist returned errors.");
            }

            var newId = doc.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("relistListing", out var rel)
                && rel.TryGetProperty("listingId", out var lid)
                ? lid.GetString()
                : null;

            return new EbayRelistResult(EbayRelistOutcomeKind.Succeeded, newId ?? cmd.EbayItemId, reqId, null, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayRelistResult(EbayRelistOutcomeKind.AmbiguousTimeout, null, null, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    public async Task<EbayActionResult> UpdateListingAsync(string accessToken, EbayReviseListingCommand cmd, CancellationToken ct)
    {
        try
        {
            var mutation = """
                mutation UpdateListing($input: UpdateListingInput!) {
                  updateListing(input: $input) {
                    listingId
                  }
                }
                """;

            var variables = new
            {
                input = new
                {
                    listingIdentifier = new { listingId = cmd.EbayItemId },
                    marketplace = cmd.MarketplaceId,
                    title = cmd.Title,
                    quantity = cmd.Quantity,
                    price = new { value = cmd.Price.ToString("F2", CultureInfo.InvariantCulture), currency = cmd.Currency }
                }
            };

            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Post,
                GraphQlUrl,
                accessToken,
                cmd.MarketplaceId,
                new { query = mutation, variables });

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var reqId = EbayHttpHelpers.ExtractRequestId(resp);

            if (!resp.IsSuccessStatusCode)
            {
                var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(resp.StatusCode, body);
                return new EbayActionResult(outcome, cmd.EbayItemId, null, reqId, code, msg);
            }

            var (gCode, gMsg) = EbayHttpHelpers.TryParseEbayError(body);
            if (!string.IsNullOrWhiteSpace(gCode))
            {
                return new EbayActionResult(EbayRelistOutcomeKind.FailedKnown, cmd.EbayItemId, null, reqId, gCode, gMsg);
            }

            return new EbayActionResult(EbayRelistOutcomeKind.Succeeded, cmd.EbayItemId, null, reqId, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, cmd.EbayItemId, null, null, "HTTP_TIMEOUT", ex.Message);
        }
    }

    public async Task<EbayActionResult> EndListingAsync(string accessToken, EbayDelistCommand cmd, CancellationToken ct)
    {
        try
        {
            var mutation = """
                mutation EndListing($input: EndListingInput!) {
                  endListing(input: $input) {
                    listingId
                    status
                  }
                }
                """;

            var variables = new
            {
                input = new
                {
                    listingIdentifier = new { listingId = cmd.EbayItemId },
                    reason = string.IsNullOrWhiteSpace(cmd.Reason) ? "NotAvailable" : cmd.Reason
                }
            };

            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Post,
                GraphQlUrl,
                accessToken,
                "EBAY_MOTORS_US",
                new { query = mutation, variables });

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var reqId = EbayHttpHelpers.ExtractRequestId(resp);

            if (!resp.IsSuccessStatusCode)
            {
                var (outcome, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(resp.StatusCode, body);
                return new EbayActionResult(outcome, cmd.EbayItemId, null, reqId, code, msg);
            }

            var (gCode, gMsg) = EbayHttpHelpers.TryParseEbayError(body);
            if (!string.IsNullOrWhiteSpace(gCode))
            {
                return new EbayActionResult(EbayRelistOutcomeKind.FailedKnown, cmd.EbayItemId, null, reqId, gCode, gMsg);
            }

            return new EbayActionResult(EbayRelistOutcomeKind.Succeeded, cmd.EbayItemId, null, reqId, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new EbayActionResult(EbayRelistOutcomeKind.AmbiguousTimeout, cmd.EbayItemId, null, null, "HTTP_TIMEOUT", ex.Message);
        }
    }
}
