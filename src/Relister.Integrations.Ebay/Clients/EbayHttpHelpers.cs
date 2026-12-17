using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Relister.Application.Abstractions;

namespace Relister.Integrations.Ebay.Clients;

internal static class EbayHttpHelpers
{
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static HttpRequestMessage CreateAuthorizedRequest(
        HttpMethod method,
        string url,
        string accessToken,
        string? marketplaceId = "EBAY_MOTORS_US",
        object? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US");
        if (!string.IsNullOrWhiteSpace(marketplaceId))
        {
            req.Headers.TryAddWithoutValidation("X-EBAY-C-MARKETPLACE-ID", marketplaceId);
        }

        if (jsonBody is not null)
        {
            var payload = JsonSerializer.Serialize(jsonBody, JsonOpts);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Content.Headers.ContentLanguage.Add("en-US");
        }

        return req;
    }

    public static string? ExtractRequestId(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-EBAY-C-REQUEST-ID", out var values)
            ? values.FirstOrDefault()
            : response.Headers.TryGetValues("rlogid", out var rlog)
                ? rlog.FirstOrDefault()
                : null;

    public static (EbayRelistOutcomeKind Outcome, string Code, string Message) ClassifyHttpFailure(
        HttpStatusCode statusCode,
        string responseBody)
    {
        var (ebayCode, ebayMsg) = TryParseEbayError(responseBody);

        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            return (EbayRelistOutcomeKind.RateLimited, ebayCode ?? "EBAY_429", ebayMsg ?? "eBay rate limit exceeded (HTTP 429).");
        }

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (EbayRelistOutcomeKind.TokenRevoked, ebayCode ?? $"EBAY_{(int)statusCode}", ebayMsg ?? "eBay authorization rejected; reconnect may be required.");
        }

        if ((int)statusCode >= 500)
        {
            return (EbayRelistOutcomeKind.AmbiguousTimeout, ebayCode ?? $"EBAY_{(int)statusCode}", ebayMsg ?? $"eBay returned HTTP {(int)statusCode}; reconciliation required.");
        }

        return (EbayRelistOutcomeKind.FailedKnown, ebayCode ?? $"EBAY_{(int)statusCode}", ebayMsg ?? $"eBay rejected request (HTTP {(int)statusCode}).");
    }

    public static (string? Code, string? Message) TryParseEbayError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                return ParseFirstError(errors[0]);
            }

            if (root.TryGetProperty("responses", out var responses) && responses.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in responses.EnumerateArray())
                {
                    if (item.TryGetProperty("errors", out var respErrors)
                        && respErrors.ValueKind == JsonValueKind.Array
                        && respErrors.GetArrayLength() > 0)
                    {
                        return ParseFirstError(respErrors[0]);
                    }
                }
            }
        }
        catch
        {
            // Non-JSON payload
        }

        return (null, Sanitize(body));
    }

    private static (string? Code, string? Message) ParseFirstError(JsonElement first)
    {
        var id = first.TryGetProperty("errorId", out var eid) ? eid.ToString()
            : first.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var gcode) ? gcode.GetString()
            : null;
        var msg = first.TryGetProperty("longMessage", out var lm) ? lm.GetString()
            : first.TryGetProperty("message", out var m) ? m.GetString()
            : null;
        if (first.TryGetProperty("parameters", out var parms) && parms.ValueKind == JsonValueKind.Array && parms.GetArrayLength() > 0)
        {
            var pList = new List<string>();
            foreach (var p in parms.EnumerateArray())
            {
                var pn = p.TryGetProperty("name", out var pnEl) ? pnEl.GetString() : null;
                var pv = p.TryGetProperty("value", out var pvEl) ? pvEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(pn) || !string.IsNullOrWhiteSpace(pv))
                    pList.Add($"{pn}={pv}");
            }
            if (pList.Count > 0)
            {
                msg = $"{msg} [{string.Join(", ", pList)}]";
            }
        }
        return (id, Sanitize(msg));
    }

    public static string MapConditionIdToInventoryEnum(string conditionId) => conditionId switch
    {
        "1000" => "NEW",
        "1500" => "NEW_OTHER",
        "2000" => "CERTIFIED_REFURBISHED",
        "2500" => "SELLER_REFURBISHED",
        "3000" => "USED_EXCELLENT",
        "7000" => "FOR_PARTS_OR_NOT_WORKING",
        _ => "NEW"
    };

    public static string MapInventoryEnumToConditionId(string? conditionEnum) => (conditionEnum ?? string.Empty).ToUpperInvariant() switch
    {
        "NEW" => "1000",
        "NEW_OTHER" or "LIKE_NEW" or "NEW_WITH_DEFECTS" => "1500",
        "CERTIFIED_REFURBISHED" or "EXCELLENT_REFURBISHED" or "VERY_GOOD_REFURBISHED" or "GOOD_REFURBISHED" => "2000",
        "SELLER_REFURBISHED" => "2500",
        "USED_EXCELLENT" or "USED_VERY_GOOD" or "USED_GOOD" or "USED_ACCEPTABLE" => "3000",
        "FOR_PARTS_OR_NOT_WORKING" => "7000",
        _ => "3000"
    };

    private static string? Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 400 ? clean[..400] + "..." : clean;
    }
}
