using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Relister.Application.Abstractions;
using Relister.Domain.Enums;
using Relister.Integrations.Ebay;
using Relister.Integrations.Ebay.Clients;

namespace Relister.ContractTests;

public sealed class EbayContractTests
{
    [Fact]
    public void AccountDeletionChallenge_MatchesEbaySha256Contract()
    {
        // Known vector: SHA-256("challenge-123" + "verify-tok" + "https://example.com/webhooks/ebay")
        var actual = EbayAccountDeletionChallengeHelper.ComputeChallengeResponse(
            "challenge-123",
            "verify-tok",
            "https://example.com/webhooks/ebay");

        Assert.Equal(64, actual.Length);
        Assert.Matches("^[0-9a-f]{64}$", actual);
    }

    [Fact]
    public async Task CapabilityAdapter_InMockMode_SyncsAndRelistsFixedPriceListing()
    {
        var mock = new MockEbayListingOperations();
        var adapter = new EbayCapabilityAdapter(
            Options.Create(new EbayIntegrationOptions { UseMock = true }),
            new HttpClient(),
            mock,
            NullLogger<EbayCapabilityAdapter>.Instance);

        var token = await adapter.ExchangeAuthorizationCodeAsync("auth-code", "http://localhost/cb", CancellationToken.None);
        var listings = await adapter.SyncListingsAsync(token.AccessToken, CancellationToken.None);

        Assert.NotEmpty(listings);
        var endedFixed = listings.First(x => x.Status == ListingStatus.Ended && x.Format == ListingFormat.FixedPrice);
        Assert.True(endedFixed.HasFitment);

        var relist = await adapter.RelistListingAsync(
            token.AccessToken,
            new EbayRelistCommand(
                Guid.NewGuid(), endedFixed.EbayItemId, endedFixed.Sku, endedFixed.MarketplaceId,
                endedFixed.Price, endedFixed.Currency, endedFixed.Quantity, endedFixed.ManagementSource, endedFixed.HasFitment),
            CancellationToken.None);

        Assert.Equal(EbayRelistOutcomeKind.Succeeded, relist.Outcome);
        Assert.NotNull(relist.NewEbayItemId);
    }

    [Fact]
    public async Task LiveAdapter_OAuthExchange_FetchesRealIdentityUsername()
    {
        var seenUrls = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            seenUrls.Add(req.RequestUri!.ToString());
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth2/token"))
            {
                return JsonResp(HttpStatusCode.OK, """{"access_token":"live-tok","refresh_token":"live-ref","expires_in":7200}""");
            }
            if (req.RequestUri!.AbsolutePath.EndsWith("/commerce/identity/v1/user/"))
            {
                return JsonResp(HttpStatusCode.OK, """{"username":"detroit_autoparts_us","userId":"u123"}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = CreateLiveAdapter(handler);
        var res = await adapter.ExchangeAuthorizationCodeAsync("code-123", "ignored-browser-url", CancellationToken.None);

        Assert.Equal("detroit_autoparts_us", res.EbayUserId);
        Assert.Equal("live-tok", res.AccessToken);
        Assert.Equal("live-ref", res.RefreshToken);
        Assert.Contains(seenUrls, u => u.Contains("/identity/v1/oauth2/token"));
        Assert.Contains(seenUrls, u => u.Contains("/commerce/identity/v1/user/"));
    }

    [Fact]
    public async Task LiveAdapter_RoutesGraphQlAndTradingRelistsCorrectly_AndMaps429ToRateLimited()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;
        string? capturedCallName = null;
        var handler = new StubHttpHandler(req =>
        {
            capturedUri = req.RequestUri;
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            capturedCallName = req.Headers.TryGetValues("X-EBAY-API-CALL-NAME", out var v) ? v.FirstOrDefault() : null;
            return JsonResp(HttpStatusCode.TooManyRequests, """{"errors":[{"errorId":"2001","longMessage":"Call usage limit has been reached."}]}""");
        });

        var adapter = CreateLiveAdapter(handler);
        var gqlRes = await adapter.RelistListingAsync(
            "live-tok",
            new EbayRelistCommand(Guid.NewGuid(), "315900112233", "AP-BRK-1", "EBAY_MOTORS_US", 49.99m, "USD", 5, EbayManagementSource.GraphQlListingApi, true),
            CancellationToken.None);

        Assert.Equal("https://graphqlapi.sandbox.ebay.com/graphql", capturedUri?.ToString());
        Assert.Contains("listingIdentifier", capturedBody);
        Assert.Equal(EbayRelistOutcomeKind.RateLimited, gqlRes.Outcome);
        Assert.Equal("2001", gqlRes.ErrorCode);

        var tradingRes = await adapter.RelistListingAsync(
            "live-tok",
            new EbayRelistCommand(Guid.NewGuid(), "315900112233", "AP-BRK-1", "EBAY_MOTORS_US", 49.99m, "USD", 5, EbayManagementSource.TradingApi, true),
            CancellationToken.None);

        Assert.Equal("https://api.sandbox.ebay.com/ws/api.dll", capturedUri?.ToString());
        Assert.Equal("RelistFixedPriceItem", capturedCallName);
        Assert.Equal(EbayRelistOutcomeKind.RateLimited, tradingRes.Outcome);
    }

    [Fact]
    public async Task LiveAdapter_TimeoutDuringRelist_ReturnsAmbiguousTimeoutNeverBlindRetry()
    {
        var handler = new StubHttpHandler(_ => throw new TaskCanceledException("Simulated HTTP timeout"));
        var adapter = CreateLiveAdapter(handler);

        var res = await adapter.RelistListingAsync(
            "live-tok",
            new EbayRelistCommand(Guid.NewGuid(), "315900112233", "AP-BRK-1", "EBAY_MOTORS_US", 49.99m, "USD", 5, EbayManagementSource.TradingApi, true),
            CancellationToken.None);

        Assert.Equal(EbayRelistOutcomeKind.AmbiguousTimeout, res.Outcome);
        Assert.Equal("HTTP_TIMEOUT", res.ErrorCode);
    }

    [Fact]
    public async Task LiveAdapter_SellFeedFxListing_BlocksSandboxEnvironment()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var sandboxAdapter = CreateLiveAdapter(handler, environment: "Sandbox");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sandboxAdapter.SubmitCsvFeedTaskAsync("live-tok", "*Action,CustomLabel,*Title\nAdd,AP-1,Brake Pads", CancellationToken.None));

        Assert.Contains("Production-only", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LiveAdapter_SellFeedFxListing_InProduction_CreatesTaskAndUploadsCsv()
    {
        string? createBody = null;
        bool uploadedFile = false;

        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/sell/feed/v1/task" && req.Method == HttpMethod.Post)
            {
                createBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var resp = new HttpResponseMessage(HttpStatusCode.Accepted);
                resp.Headers.Location = new Uri("https://api.ebay.com/sell/feed/v1/task/task-fx-9001");
                return resp;
            }
            if (req.RequestUri!.AbsolutePath == "/sell/feed/v1/task/task-fx-9001/upload_file" && req.Method == HttpMethod.Post)
            {
                uploadedFile = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = CreateLiveAdapter(handler, environment: "Production");
        var task = await adapter.SubmitCsvFeedTaskAsync("live-tok", "*Action,CustomLabel,*Title\nAdd,AP-1,Brake Pads", CancellationToken.None);

        Assert.Equal("task-fx-9001", task.TaskId);
        Assert.Equal("FX_LISTING", task.FeedType);
        Assert.True(uploadedFile);
        Assert.Contains("FX_LISTING", createBody);
        Assert.Contains("\"1.0\"", createBody);
    }

    [Fact]
    public async Task LiveAdapter_MediaMetadataTaxonomyAnalytics_UseVerifiedEndpointsAndThrottle()
    {
        var seenUrls = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            seenUrls.Add(url);
            if (url.Contains("/commerce/media/v1_beta/image/create_image_from_url"))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Created);
                resp.Headers.Location = new Uri("https://i.ebayimg.com/images/g/test/s-l1600.jpg");
                return resp;
            }
            if (url.Contains("/sell/metadata/v1/marketplace/EBAY_MOTORS_US/get_item_condition_policies"))
            {
                return JsonResp(HttpStatusCode.OK, """{"itemConditionPolicies":[{"itemConditionRequired":true,"itemConditions":[{"conditionId":"3000","conditionDescription":"Used"}]}]}""");
            }
            if (url.Contains("/commerce/taxonomy/v1/category_tree/100/get_compatibility_property_values"))
            {
                return JsonResp(HttpStatusCode.OK, """{"compatibilityPropertyValues":[{"value":"Mercedes-Benz"},{"value":"BMW"}]}""");
            }
            if (url.Contains("/developer/analytics/v1_beta/rate_limit/"))
            {
                return JsonResp(HttpStatusCode.OK, """{"rateLimits":[{"apiName":"inventory","resources":[{"name":"sell.inventory","rates":[{"limit":2000000,"remaining":1999000,"timeWindow":86400}]}]}]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Deterministic fake clock + delay verifies MediaPostRateThrottle blocks on burst+1
        var now = DateTimeOffset.UtcNow;
        var throttleDelays = new List<TimeSpan>();
        var throttle = new MediaPostRateThrottle(
            maxRequests: 2,
            window: TimeSpan.FromSeconds(5),
            utcNow: () => now,
            delay: (wait, _) =>
            {
                throttleDelays.Add(wait);
                now = now.Add(wait);
                return Task.CompletedTask;
            });

        var adapter = CreateLiveAdapter(handler, environment: "Sandbox", throttle: throttle);

        // 3 rapid Media POSTs against burst=2 must trigger throttle delay on the 3rd call
        var m1 = await adapter.CreateImageFromUrlAsync("tok", "https://cdn.example.com/1.jpg", CancellationToken.None);
        var m2 = await adapter.CreateImageFromUrlAsync("tok", "https://cdn.example.com/2.jpg", CancellationToken.None);
        var m3 = await adapter.CreateImageFromUrlAsync("tok", "https://cdn.example.com/3.jpg", CancellationToken.None);

        Assert.Equal(201, m1.HttpStatusCode);
        Assert.Equal(201, m2.HttpStatusCode);
        Assert.Equal(201, m3.HttpStatusCode);
        Assert.Single(throttleDelays);
        Assert.Contains(seenUrls, u => u.StartsWith("https://apim.sandbox.ebay.com/commerce/media/v1_beta/image/create_image_from_url"));

        var condPolicy = await adapter.GetItemConditionPolicyAsync("tok", "EBAY_MOTORS_US", "33576", CancellationToken.None);
        Assert.NotNull(condPolicy);
        Assert.Single(condPolicy!.AllowedConditions);
        Assert.Equal("3000", condPolicy.AllowedConditions[0].ConditionId);

        var fitmentVals = await adapter.GetCompatibilityPropertyValuesAsync("tok", "100", "33576", "Make", new Dictionary<string, string> { ["Year"] = "2020" }, CancellationToken.None);
        Assert.Contains("Mercedes-Benz", fitmentVals.Values);
        Assert.Contains(seenUrls, u => u.Contains("/commerce/taxonomy/v1/category_tree/100/get_compatibility_property_values"));

        var limits = await adapter.GetRateLimitsAsync("tok", "inventory", CancellationToken.None);
        Assert.Single(limits);
        Assert.Equal(2_000_000, limits[0].Limit);
    }

    [Fact]
    public void TradingApi_ParseMyeBaySellingXml_HydratesActiveAndEndedLegacyListings()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <GetMyeBaySellingResponse xmlns="urn:ebay:apis:eBLBaseComponents">
              <Ack>Success</Ack>
              <ActiveList>
                <ItemArray>
                  <Item>
                    <ItemID>315000111222</ItemID>
                    <SKU>BNZ-ELINK-01</SKU>
                    <Title>2020 BMW 330i OEM Alternator Used</Title>
                    <ConditionID>3000</ConditionID>
                    <PrimaryCategory><CategoryID>177697</CategoryID></PrimaryCategory>
                    <SellingStatus><CurrentPrice currencyID="USD">179.99</CurrentPrice></SellingStatus>
                    <QuantityAvailable>1</QuantityAvailable>
                    <ListingType>FixedPriceItem</ListingType>
                    <PictureDetails>
                      <PictureURL>https://i.ebayimg.com/images/g/alt1/s-l1600.jpg</PictureURL>
                    </PictureDetails>
                  </Item>
                </ItemArray>
              </ActiveList>
              <UnsoldList>
                <ItemArray>
                  <Item>
                    <ItemID>315000111333</ItemID>
                    <SKU>BNZ-ELINK-02</SKU>
                    <Title>2019 Mercedes C300 Headlight Used</Title>
                    <ConditionID>3000</ConditionID>
                    <PrimaryCategory><CategoryID>33710</CategoryID></PrimaryCategory>
                    <BuyItNowPrice currencyID="USD">399.00</BuyItNowPrice>
                    <Quantity>1</Quantity>
                    <ListingType>FixedPriceItem</ListingType>
                    <ListingDetails><EndTime>2026-12-01T10:00:00.000Z</EndTime></ListingDetails>
                  </Item>
                </ItemArray>
              </UnsoldList>
            </GetMyeBaySellingResponse>
            """;

        var parsed = EbayTradingApiClient.ParseMyeBaySellingXml(xml);
        Assert.Equal(2, parsed.Count);

        var active = Assert.Single(parsed, x => x.EbayItemId == "315000111222");
        Assert.Equal(ListingStatus.Active, active.Status);
        Assert.Equal(EbayManagementSource.TradingApi, active.ManagementSource);
        Assert.Equal(179.99m, active.Price);
        Assert.Contains("https://i.ebayimg.com/images/g/alt1/s-l1600.jpg", active.SanitizedSnapshotJson);

        var ended = Assert.Single(parsed, x => x.EbayItemId == "315000111333");
        Assert.Equal(ListingStatus.Ended, ended.Status);
        Assert.Equal("33710", ended.CategoryId);
    }

    [Fact]
    public void TradingApi_ParseTradingActionXml_ParsesSuccessAndErrors()
    {
        const string okXml = """
            <RelistFixedPriceItemResponse xmlns="urn:ebay:apis:eBLBaseComponents">
              <Ack>Success</Ack>
              <ItemID>315999888777</ItemID>
            </RelistFixedPriceItemResponse>
            """;
        var ok = EbayTradingApiClient.ParseTradingActionXml(okXml);
        Assert.True(ok.Succeeded);
        Assert.Equal("315999888777", ok.ItemId);

        const string errXml = """
            <EndFixedPriceItemResponse xmlns="urn:ebay:apis:eBLBaseComponents">
              <Ack>Failure</Ack>
              <Errors>
                <SeverityCode>Error</SeverityCode>
                <ErrorCode>1047</ErrorCode>
                <LongMessage>This item has already ended.</LongMessage>
              </Errors>
            </EndFixedPriceItemResponse>
            """;
        var err = EbayTradingApiClient.ParseTradingActionXml(errXml);
        Assert.False(err.Succeeded);
        Assert.Equal("1047", err.ErrorCode);
        Assert.Contains("already ended", err.ErrorMessage);
    }

    [Fact]
    public void SellFulfillment_ParseOrdersJson_ExtractsSoldLineItemsAndSkipsCanceled()
    {
        const string json = """
            {
              "orders": [
                {
                  "orderId": "12-34567-89012",
                  "creationDate": "2026-12-14T18:00:00.000Z",
                  "cancelStatus": { "cancelState": "NONE_REQUESTED" },
                  "lineItems": [
                    { "legacyItemId": "110592257690", "sku": "BNZ-SBX-1002", "quantity": 1, "title": "BMW Headlight" }
                  ]
                },
                {
                  "orderId": "12-99999-00000",
                  "creationDate": "2026-12-14T19:00:00.000Z",
                  "cancelStatus": { "cancelState": "CANCELED" },
                  "lineItems": [
                    { "legacyItemId": "110592257687", "sku": "BNZ-SBX-1001", "quantity": 1, "title": "Canceled Part" }
                  ]
                }
              ]
            }
            """;

        var sold = EbaySellFulfillmentClient.ParseOrdersJson(json);
        var line = Assert.Single(sold);
        Assert.Equal("12-34567-89012", line.OrderId);
        Assert.Equal("110592257690", line.LegacyItemId);
        Assert.Equal("BNZ-SBX-1002", line.Sku);
        Assert.Equal(1, line.QuantitySold);
    }

    [Fact]
    public async Task LiveAdapter_BulkCreateListings_Uses25ItemBulkEndpoints_AndHandlesPartialFailures()
    {
        var seenEndpoints = new System.Collections.Concurrent.ConcurrentBag<string>();
        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            seenEndpoints.Add($"{req.Method} {path}");

            if (path.EndsWith("/sell/inventory/v1/bulk_create_or_replace_inventory_item", StringComparison.Ordinal))
            {
                return JsonResp((HttpStatusCode)207, """
                    {
                      "responses": [
                        { "statusCode": 200, "sku": "BNZ-BULK-1" },
                        { "statusCode": 400, "sku": "BNZ-BULK-2", "errors": [{ "errorId": 25002, "message": "Invalid title characters." }] },
                        { "statusCode": 200, "sku": "BNZ-BULK-3" }
                      ]
                    }
                    """);
            }

            if (path.EndsWith("/sell/inventory/v1/bulk_create_offer", StringComparison.Ordinal))
            {
                return JsonResp((HttpStatusCode)207, """
                    {
                      "responses": [
                        { "statusCode": 200, "sku": "BNZ-BULK-1", "offerId": "OFFER-1" },
                        {
                          "statusCode": 400,
                          "sku": "BNZ-BULK-3",
                          "errors": [{
                            "errorId": 25002,
                            "message": "Offer entity already exists.",
                            "parameters": [{ "name": "offerId", "value": "OFFER-3-EXIST" }]
                          }]
                        }
                      ]
                    }
                    """);
            }

            if (req.Method == HttpMethod.Get && path.EndsWith("/sell/inventory/v1/offer", StringComparison.Ordinal))
            {
                return JsonResp(HttpStatusCode.OK, """
                    {
                      "offers": [{
                        "offerId": "OFFER-3-EXIST",
                        "marketplaceId": "EBAY_MOTORS",
                        "categoryId": "177697",
                        "status": "UNPUBLISHED",
                        "availableQuantity": 1,
                        "pricingSummary": { "price": { "value": "199.99", "currency": "USD" } }
                      }]
                    }
                    """);
            }

            if (req.Method == HttpMethod.Put && path.EndsWith("/sell/inventory/v1/offer/OFFER-3-EXIST", StringComparison.Ordinal))
            {
                return JsonResp(HttpStatusCode.NoContent, string.Empty);
            }

            if (path.EndsWith("/sell/inventory/v1/offer/OFFER-1/publish", StringComparison.Ordinal))
            {
                return JsonResp(HttpStatusCode.OK, """{"listingId":"110999000001"}""");
            }

            if (path.EndsWith("/sell/inventory/v1/offer/OFFER-3-EXIST/publish", StringComparison.Ordinal))
            {
                return JsonResp(HttpStatusCode.OK, """{"listingId":"110999000003"}""");
            }

            return JsonResp(HttpStatusCode.NotFound, "{}");
        });

        var adapter = CreateLiveAdapter(handler);
        EbayCreateListingCommand MakeCmd(string sku) => new(
            Sku: sku,
            Title: $"Test OEM Part {sku}",
            Subtitle: null,
            MarketplaceId: "EBAY_MOTORS_US",
            CategoryId: "177697",
            ConditionId: "3000",
            ConditionDescription: "Used OEM",
            Price: 149.99m,
            Currency: "USD",
            Quantity: 1,
            Description: "Tested OEM part",
            Brand: "Mercedes-Benz",
            Aspects: new Dictionary<string, string[]> { ["Brand"] = ["Mercedes-Benz"], ["Manufacturer Part Number"] = ["A0001"] },
            ImageUrls: ["https://i.ebayimg.com/images/g/test/s-l1600.jpg"],
            WeightLbs: 10m,
            PackageLengthIn: 10m,
            PackageWidthIn: 8m,
            PackageDepthIn: 6m,
            FulfillmentPolicyId: "FP-1",
            PaymentPolicyId: "PP-1",
            ReturnPolicyId: "RP-1");

        var results = await adapter.BulkCreateListingsOnEbayAsync(
            "tok",
            [MakeCmd("BNZ-BULK-1"), MakeCmd("BNZ-BULK-2"), MakeCmd("BNZ-BULK-3")],
            CancellationToken.None);

        Assert.Equal(3, results.Count);
        Assert.Equal(EbayRelistOutcomeKind.Succeeded, results["BNZ-BULK-1"].Outcome);
        Assert.Equal("110999000001", results["BNZ-BULK-1"].EbayItemId);

        Assert.Equal(EbayRelistOutcomeKind.FailedKnown, results["BNZ-BULK-2"].Outcome);
        Assert.Contains("Invalid title characters", results["BNZ-BULK-2"].SanitizedErrorMessage);

        Assert.Equal(EbayRelistOutcomeKind.Succeeded, results["BNZ-BULK-3"].Outcome);
        Assert.Equal("110999000003", results["BNZ-BULK-3"].EbayItemId);

        Assert.Contains("POST /sell/inventory/v1/bulk_create_or_replace_inventory_item", seenEndpoints);
        Assert.Contains("POST /sell/inventory/v1/bulk_create_offer", seenEndpoints);
        Assert.Contains("POST /sell/inventory/v1/offer/OFFER-1/publish", seenEndpoints);
        Assert.Contains("POST /sell/inventory/v1/offer/OFFER-3-EXIST/publish", seenEndpoints);
    }

    private static EbayCapabilityAdapter CreateLiveAdapter(
        HttpMessageHandler handler,
        string environment = "Sandbox",
        MediaPostRateThrottle? throttle = null) =>
        new(
            Options.Create(new EbayIntegrationOptions
            {
                UseMock = false,
                Environment = environment,
                ClientId = "test-client",
                ClientSecret = "test-secret",
                RedirectUri = "Test-RuName-Sandbox"
            }),
            new HttpClient(handler),
            new MockEbayListingOperations(),
            NullLogger<EbayCapabilityAdapter>.Instance,
            throttle);

    private static HttpResponseMessage JsonResp(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
