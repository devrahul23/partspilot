using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Relister.Application.Abstractions;

namespace Relister.Integrations.Ebay.Clients;

/// <summary>
/// Live eBay Sell Feed API client for official FX_LISTING CSV bulk uploads
/// (createTask -> uploadFile -> getTask -> download_result_file).
/// </summary>
internal sealed class EbaySellFeedClient
{
    private readonly HttpClient _http;
    private readonly EbayIntegrationOptions _options;

    public EbaySellFeedClient(HttpClient http, EbayIntegrationOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<EbayFeedTaskStatus> SubmitFxListingCsvAsync(string accessToken, string csvContent, CancellationToken ct)
    {
        EnsureProductionEnvironmentForFxFeeds();

        var csvBytes = Encoding.UTF8.GetBytes(csvContent);
        if (csvBytes.LongLength > _options.Limits.SellerHubMaxFileSizeBytes)
        {
            throw new InvalidOperationException(
                $"FX_LISTING CSV exceeds configured Seller Hub file size limit ({_options.Limits.SellerHubMaxFileSizeBytes:N0} bytes / 14.9 MB).");
        }

        var lineCount = csvContent.Split('\n').Length;
        if (lineCount > _options.Limits.SellerHubMaxLines)
        {
            throw new InvalidOperationException(
                $"FX_LISTING CSV exceeds configured Seller Hub line limit ({_options.Limits.SellerHubMaxLines:N0} lines).");
        }

        // 1. POST /sell/feed/v1/task with feedType=FX_LISTING, schemaVersion=1.0
        using var createReq = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Post,
            $"{_options.ApiBaseUrl}/sell/feed/v1/task",
            accessToken,
            "EBAY_MOTORS_US",
            new { feedType = "FX_LISTING", schemaVersion = "1.0" });

        using var createResp = await _http.SendAsync(createReq, ct);
        var createBody = await createResp.Content.ReadAsStringAsync(ct);
        if (!createResp.IsSuccessStatusCode)
        {
            var (_, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(createResp.StatusCode, createBody);
            throw new InvalidOperationException($"eBay Sell Feed createTask failed ({code}): {msg}");
        }

        var location = createResp.Headers.Location?.ToString();
        var taskId = !string.IsNullOrWhiteSpace(location)
            ? location.TrimEnd('/').Split('/').Last()
            : ExtractTaskIdFromBody(createBody);

        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new InvalidOperationException("eBay Sell Feed createTask did not return a taskId.");
        }

        // 2. POST /sell/feed/v1/task/{taskId}/upload_file (multipart/form-data CSV)
        using var uploadReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"{_options.ApiBaseUrl}/sell/feed/v1/task/{Uri.EscapeDataString(taskId)}/upload_file");
        uploadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        uploadReq.Headers.TryAddWithoutValidation("X-EBAY-C-MARKETPLACE-ID", "EBAY_MOTORS_US");

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(csvBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(fileContent, "file", "fx-listing-upload.csv");
        form.Add(new StringContent("fx-listing-upload.csv"), "fileName");
        form.Add(new StringContent("file"), "type");
        uploadReq.Content = form;

        using var uploadResp = await _http.SendAsync(uploadReq, ct);
        if (!uploadResp.IsSuccessStatusCode)
        {
            var upBody = await uploadResp.Content.ReadAsStringAsync(ct);
            var (_, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(uploadResp.StatusCode, upBody);
            throw new InvalidOperationException($"eBay Sell Feed uploadFile failed ({code}): {msg}");
        }

        return new EbayFeedTaskStatus(taskId, "FX_LISTING", "QUEUED", "CSV file uploaded to eBay Sell Feed API.");
    }

    public async Task<EbayFeedTaskStatus> GetTaskStatusAndResultAsync(string accessToken, string taskId, CancellationToken ct)
    {
        EnsureProductionEnvironmentForFxFeeds();

        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/feed/v1/task/{Uri.EscapeDataString(taskId)}",
            accessToken);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var (_, code, msg) = EbayHttpHelpers.ClassifyHttpFailure(resp.StatusCode, body);
            throw new InvalidOperationException($"eBay Sell Feed getTask failed ({code}): {msg}");
        }

        using var doc = JsonDocument.Parse(body);
        var status = doc.RootElement.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? "UNKNOWN" : "UNKNOWN";
        var summary = doc.RootElement.TryGetProperty("uploadSummary", out var us) ? us.GetRawText() : null;

        string? resultCsv = null;
        if (status.StartsWith("COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            resultCsv = await TryDownloadResultCsvAsync(accessToken, taskId, ct);
        }

        return new EbayFeedTaskStatus(taskId, "FX_LISTING", status, summary, resultCsv);
    }

    private async Task<string?> TryDownloadResultCsvAsync(string accessToken, string taskId, CancellationToken ct)
    {
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/feed/v1/task/{Uri.EscapeDataString(taskId)}/download_result_file",
            accessToken);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length >= 2 && bytes[0] == 0x50 && bytes[1] == 0x4B) // ZIP magic bytes "PK"
        {
            using var ms = new MemoryStream(bytes);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
            var entry = archive.Entries.FirstOrDefault();
            if (entry is null) return null;
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            return await reader.ReadToEndAsync(ct);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private void EnsureProductionEnvironmentForFxFeeds()
    {
        // Official eBay docs: Seller Hub feed types (FX_LISTING, FX_FULFILLMENT) are not available in Sandbox.
        // Source: https://developer.ebay.com/api-docs/sell/static/feed/fx-feeds.html
        if (!_options.IsProduction)
        {
            throw new InvalidOperationException(
                "eBay Seller Hub feed type FX_LISTING is Production-only and is not available in the eBay Sandbox environment.");
        }
    }

    private static string? ExtractTaskIdFromBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("taskId", out var tid) ? tid.GetString() : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Live eBay Identity API (real ebayUserId) and Sell Account API (Fulfillment, Payment, Return Business Policies).
/// </summary>
internal sealed class EbayIdentityAndAccountClient
{
    private readonly HttpClient _http;
    private readonly EbayIntegrationOptions _options;

    public EbayIdentityAndAccountClient(HttpClient http, EbayIntegrationOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<string?> TryFetchUserIdAsync(string accessToken, CancellationToken ct)
    {
        var identityBase = string.Equals(_options.Environment, "Production", StringComparison.OrdinalIgnoreCase)
            ? "https://apiz.ebay.com"
            : "https://apiz.sandbox.ebay.com";

        try
        {
            using var req = EbayHttpHelpers.CreateAuthorizedRequest(
                HttpMethod.Get,
                $"{identityBase}/commerce/identity/v1/user/",
                accessToken,
                marketplaceId: null);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("username", out var uname) && !string.IsNullOrWhiteSpace(uname.GetString()))
                return uname.GetString();
            if (doc.RootElement.TryGetProperty("userId", out var uid) && !string.IsNullOrWhiteSpace(uid.GetString()))
                return uid.GetString();
            return null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<EbayBusinessPoliciesResult> GetBusinessPoliciesAsync(string accessToken, string marketplaceId, CancellationToken ct)
    {
        // US Parts & Accessories Business Policies live on EBAY_US in Sell Account API.
        var effectiveMp = string.Equals(marketplaceId, "EBAY_MOTORS_US", StringComparison.OrdinalIgnoreCase)
            ? "EBAY_US"
            : marketplaceId;

        var fulfillment = await FetchPoliciesAsync(accessToken, effectiveMp, "fulfillment_policy", "fulfillmentPolicies", "fulfillmentPolicyId", ct);
        var payment = await FetchPoliciesAsync(accessToken, effectiveMp, "payment_policy", "paymentPolicies", "paymentPolicyId", ct);
        var returns = await FetchPoliciesAsync(accessToken, effectiveMp, "return_policy", "returnPolicies", "returnPolicyId", ct);
        return new EbayBusinessPoliciesResult(fulfillment, payment, returns);
    }

    /// <summary>
    /// One-click seller bootstrap for fresh Sandbox (or new) sellers:
    /// 1) Creates/verifies warehouse inventory location (POST /sell/inventory/v1/location/benzeen-warehouse)
    /// 2) Opts into SELLING_POLICY_MANAGEMENT (POST /sell/account/v1/program/opt_in)
    /// 3) Ensures default US Fulfillment, Payment, and Return policies exist on EBAY_US.
    /// </summary>
    public async Task<EbaySellerBootstrapResult> EnsureSellerSetupAsync(string accessToken, CancellationToken ct)
    {
        const string locationKey = "benzeen-warehouse";
        var notes = new List<string>();

        // 1. Ensure Merchant Inventory Location exists
        var locationReady = await EnsureWarehouseLocationAsync(accessToken, locationKey, notes, ct);

        // 2. Opt into Business Policies (ignore already-opted-in)
        var optedIn = await EnsureBusinessPolicyOptInAsync(accessToken, notes, ct);

        // 3. Read existing EBAY_US policies and create any missing ones
        var existing = await GetBusinessPoliciesAsync(accessToken, "EBAY_US", ct);
        var fulfillmentId = existing.FulfillmentPolicies.FirstOrDefault()?.PolicyId
            ?? await TryCreateDefaultFulfillmentPolicyAsync(accessToken, notes, ct);
        var paymentId = existing.PaymentPolicies.FirstOrDefault()?.PolicyId
            ?? await TryCreateDefaultPaymentPolicyAsync(accessToken, notes, ct);
        var returnId = existing.ReturnPolicies.FirstOrDefault()?.PolicyId
            ?? await TryCreateDefaultReturnPolicyAsync(accessToken, notes, ct);

        var summary = notes.Count > 0
            ? string.Join(" ", notes)
            : "Warehouse location and US Business Policies are ready for live publishing.";

        return new EbaySellerBootstrapResult(
            MerchantLocationKey: locationKey,
            LocationReady: locationReady,
            PoliciesOptedIn: optedIn,
            FulfillmentPolicyId: fulfillmentId,
            PaymentPolicyId: paymentId,
            ReturnPolicyId: returnId,
            Message: summary);
    }

    private async Task<bool> EnsureWarehouseLocationAsync(string accessToken, string locationKey, List<string> notes, CancellationToken ct)
    {
        using var getReq = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/inventory/v1/location/{Uri.EscapeDataString(locationKey)}",
            accessToken,
            "EBAY_US");
        using var getResp = await _http.SendAsync(getReq, ct);
        if (getResp.IsSuccessStatusCode)
        {
            return true;
        }

        // Official endpoint: POST /sell/inventory/v1/location/{merchantLocationKey}
        var payload = new
        {
            name = "Benzeen Auto Parts Warehouse",
            locationInstructions = "Default US auto parts shipping warehouse",
            locationTypes = new[] { "WAREHOUSE" },
            merchantLocationStatus = "ENABLED",
            location = new
            {
                address = new
                {
                    addressLine1 = "3630 Recycle Rd",
                    city = "Rancho Cordova",
                    stateOrProvince = "CA",
                    postalCode = "95742",
                    country = "US"
                }
            }
        };

        using var postReq = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Post,
            $"{_options.ApiBaseUrl}/sell/inventory/v1/location/{Uri.EscapeDataString(locationKey)}",
            accessToken,
            "EBAY_US",
            payload);
        using var postResp = await _http.SendAsync(postReq, ct);
        if (postResp.IsSuccessStatusCode)
        {
            notes.Add($"Created warehouse location '{locationKey}'.");
            return true;
        }

        var body = await postResp.Content.ReadAsStringAsync(ct);
        var (_, msg) = EbayHttpHelpers.TryParseEbayError(body);
        notes.Add($"Warehouse location note: {msg ?? $"HTTP {(int)postResp.StatusCode}"}.");
        return false;
    }

    private async Task<bool> EnsureBusinessPolicyOptInAsync(string accessToken, List<string> notes, CancellationToken ct)
    {
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Post,
            $"{_options.ApiBaseUrl}/sell/account/v1/program/opt_in",
            accessToken,
            "EBAY_US",
            new { programType = "SELLING_POLICY_MANAGEMENT" });
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode || (int)resp.StatusCode == 409)
        {
            return true;
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (body.Contains("already", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var (_, msg) = EbayHttpHelpers.TryParseEbayError(body);
        notes.Add($"Policy opt-in note: {msg ?? $"HTTP {(int)resp.StatusCode}"}.");
        return false;
    }

    private async Task<string?> TryCreateDefaultFulfillmentPolicyAsync(string accessToken, List<string> notes, CancellationToken ct)
    {
        var payload = new
        {
            name = "Standard US Ground",
            marketplaceId = "EBAY_US",
            categoryTypes = new[] { new { name = "ALL_EXCLUDING_MOTORS_VEHICLES", @default = true } },
            handlingTime = new { unit = "DAY", value = 1 },
            shippingOptions = new[]
            {
                new
                {
                    optionType = "DOMESTIC",
                    costType = "FLAT_RATE",
                    shippingServices = new[]
                    {
                        new
                        {
                            sortOrder = 1,
                            shippingCarrierCode = "USPS",
                            shippingServiceCode = "USPSPriority",
                            shippingCost = new { value = "12.99", currency = "USD" },
                            additionalShippingCost = new { value = "4.00", currency = "USD" },
                            freeShipping = false,
                            buyerResponsibleForShipping = true
                        }
                    }
                }
            }
        };

        return await PostPolicyAsync(accessToken, "fulfillment_policy", "fulfillmentPolicyId", payload, "Fulfillment", notes, ct);
    }

    private async Task<string?> TryCreateDefaultPaymentPolicyAsync(string accessToken, List<string> notes, CancellationToken ct)
    {
        var payload = new
        {
            name = "Immediate Pay",
            marketplaceId = "EBAY_US",
            categoryTypes = new[] { new { name = "ALL_EXCLUDING_MOTORS_VEHICLES", @default = true } },
            immediatePay = true
        };

        return await PostPolicyAsync(accessToken, "payment_policy", "paymentPolicyId", payload, "Payment", notes, ct);
    }

    private async Task<string?> TryCreateDefaultReturnPolicyAsync(string accessToken, List<string> notes, CancellationToken ct)
    {
        var payload = new
        {
            name = "30 Day Free Returns",
            marketplaceId = "EBAY_US",
            categoryTypes = new[] { new { name = "ALL_EXCLUDING_MOTORS_VEHICLES", @default = true } },
            returnsAccepted = true,
            returnPeriod = new { value = 30, unit = "DAY" },
            refundMethod = "MONEY_BACK",
            returnShippingCostPayer = "SELLER"
        };

        return await PostPolicyAsync(accessToken, "return_policy", "returnPolicyId", payload, "Return", notes, ct);
    }

    private async Task<string?> PostPolicyAsync(
        string accessToken,
        string endpointName,
        string idProp,
        object payload,
        string label,
        List<string> notes,
        CancellationToken ct)
    {
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Post,
            $"{_options.ApiBaseUrl}/sell/account/v1/{endpointName}",
            accessToken,
            "EBAY_US",
            payload);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var (_, msg) = EbayHttpHelpers.TryParseEbayError(body);
            notes.Add($"{label} policy create note: {msg ?? $"HTTP {(int)resp.StatusCode}"}.");
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var id = doc.RootElement.TryGetProperty(idProp, out var el) ? el.GetString() : null;
            if (!string.IsNullOrWhiteSpace(id)) notes.Add($"Created {label} policy ({id}).");
            return id;
        }
        catch
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<EbayPolicyItem>> FetchPoliciesAsync(
        string accessToken,
        string marketplaceId,
        string endpointName,
        string arrayProp,
        string idProp,
        CancellationToken ct)
    {
        using var req = EbayHttpHelpers.CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{_options.ApiBaseUrl}/sell/account/v1/{endpointName}?marketplace_id={Uri.EscapeDataString(marketplaceId)}",
            accessToken,
            marketplaceId);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return Array.Empty<EbayPolicyItem>();

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty(arrayProp, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<EbayPolicyItem>();
        }

        var list = new List<EbayPolicyItem>();
        foreach (var el in arr.EnumerateArray())
        {
            var id = el.TryGetProperty(idProp, out var idEl) ? idEl.GetString() : null;
            var name = el.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            var desc = el.TryGetProperty("description", out var dEl) ? dEl.GetString() : null;

            bool? returnsAccepted = el.TryGetProperty("returnsAccepted", out var raEl) && raEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? raEl.GetBoolean()
                : null;
            int? returnPeriodDays = null;
            if (el.TryGetProperty("returnPeriod", out var rpEl) && rpEl.TryGetProperty("value", out var rpVal) && rpVal.TryGetInt32(out var days))
            {
                returnPeriodDays = days;
            }
            string? returnShippingPayer = el.TryGetProperty("returnShippingCostPayer", out var payerEl)
                ? payerEl.GetString()
                : null;

            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
            {
                list.Add(new EbayPolicyItem(id, name, desc, returnsAccepted, returnPeriodDays, returnShippingPayer));
            }
        }
        return list;
    }
}
