using System.Text.Json;
using Relister.Application.Abstractions;
using Relister.Contracts.Dtos;
using Relister.Domain.Enums;

namespace Relister.Integrations.Ebay;

public enum MockBehaviorMode
{
    Normal = 0,
    TimeoutOnRelist = 1,
    RateLimited429 = 2,
    TokenRevoked = 3,
    AlreadyActiveOnEbay = 4,
    VerifyNotActive = 5
}

/// <summary>
/// Deterministic mock & failure-injection eBay adapter used until Sandbox keys are configured
/// and in automated failure-injection / E2E tests.
/// </summary>
public sealed class MockEbayListingOperations : IEbayListingOperations
{
    private readonly Dictionary<string, EbayObservedState> _remoteState = new(StringComparer.Ordinal);
    public MockBehaviorMode BehaviorMode { get; set; } = MockBehaviorMode.Normal;
    public int RelistCallsCount { get; private set; }

    public string BuildAuthorizationUrl(string state, string redirectUri)
    {
        var separator = redirectUri.Contains('?') ? "&" : "?";
        return $"{redirectUri}{separator}code=mock-auth-code&state={Uri.EscapeDataString(state)}";
    }

    public string? BuildListingUrl(string ebayItemId)
    {
        if (string.IsNullOrWhiteSpace(ebayItemId)) return null;
        var trimmed = ebayItemId.Trim();
        return trimmed.All(char.IsDigit) ? $"https://www.sandbox.ebay.com/itm/{trimmed}" : null;
    }

    public Task<EbayOAuthTokenResult> ExchangeAuthorizationCodeAsync(string code, string redirectUri, CancellationToken ct) =>
        Task.FromResult(new EbayOAuthTokenResult(
            EbayUserId: "benzeen-autoparts-us",
            AccessToken: $"mock-access-{code}",
            RefreshToken: $"mock-refresh-{Guid.NewGuid():N}",
            AccessTokenExpiresAt: DateTimeOffset.UtcNow.AddHours(2),
            Scopes: "https://api.ebay.com/oauth/api_scope/sell.inventory https://api.ebay.com/oauth/api_scope/sell.account.readonly"));

    public Task<EbayOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct)
    {
        if (BehaviorMode == MockBehaviorMode.TokenRevoked)
        {
            throw new InvalidOperationException("Mock eBay token revoked.");
        }

        return Task.FromResult(new EbayOAuthTokenResult(
            EbayUserId: "benzeen-autoparts-us",
            AccessToken: "mock-access-refreshed",
            RefreshToken: refreshToken,
            AccessTokenExpiresAt: DateTimeOffset.UtcNow.AddHours(2),
            Scopes: "https://api.ebay.com/oauth/api_scope/sell.inventory"));
    }

    public Task RevokeTokenAsync(string refreshToken, CancellationToken ct) => Task.CompletedTask;

    public Task<EbayBusinessPoliciesResult> GetBusinessPoliciesAsync(string accessToken, string marketplaceId, CancellationToken ct) =>
        Task.FromResult(new EbayBusinessPoliciesResult(
            FulfillmentPolicies: [new EbayPolicyItem("mock-ship-1", "Standard US Ground", "1 business day handling")],
            PaymentPolicies: [new EbayPolicyItem("mock-pay-1", "Immediate Pay", "eBay Managed Payments")],
            ReturnPolicies:
            [
                new EbayPolicyItem("mock-ret-1", "30 Day Free Returns (P&A Compliant)", "Seller pays return shipping, 30 days", true, 30, "SELLER"),
                new EbayPolicyItem("mock-ret-2", "30 Day Buyer Pays Returns (Used Parts)", "Buyer pays return shipping, 30 days", true, 30, "BUYER")
            ]));

    public Task<EbaySellerBootstrapResult> EnsureSellerSetupAsync(string accessToken, CancellationToken ct) =>
        Task.FromResult(new EbaySellerBootstrapResult(
            MerchantLocationKey: "benzeen-warehouse",
            LocationReady: true,
            PoliciesOptedIn: true,
            FulfillmentPolicyId: "mock-ship-1",
            PaymentPolicyId: "mock-pay-1",
            ReturnPolicyId: "mock-ret-1",
            Message: "Mock seller warehouse location and US business policies are ready."));

    public async Task<IReadOnlyDictionary<string, EbayActionResult>> BulkCreateListingsOnEbayAsync(
        string accessToken,
        IReadOnlyList<EbayCreateListingCommand> commands,
        CancellationToken ct)
    {
        var results = new Dictionary<string, EbayActionResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in commands)
        {
            results[cmd.Sku] = await CreateListingOnEbayAsync(accessToken, cmd, ct);
        }
        return results;
    }

    public Task<EbayActionResult> CreateListingOnEbayAsync(string accessToken, EbayCreateListingCommand command, CancellationToken ct)
    {
        var itemId = $"MOCK-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        _remoteState[itemId] = new EbayObservedState(true, ListingStatus.Active, itemId, command.Quantity, command.Price);
        return Task.FromResult(new EbayActionResult(EbayRelistOutcomeKind.Succeeded, itemId, $"offer-{command.Sku}", $"req-{Guid.NewGuid():N}", null, null));
    }

    public Task<EbayActionResult> ReviseListingOnEbayAsync(string accessToken, EbayReviseListingCommand command, CancellationToken ct)
    {
        _remoteState[command.EbayItemId] = new EbayObservedState(true, ListingStatus.Active, command.EbayItemId, command.Quantity, command.Price);
        return Task.FromResult(new EbayActionResult(EbayRelistOutcomeKind.Succeeded, command.EbayItemId, command.OfferId, $"req-{Guid.NewGuid():N}", null, null));
    }

    public Task<EbayActionResult> DelistListingOnEbayAsync(string accessToken, EbayDelistCommand command, CancellationToken ct)
    {
        _remoteState[command.EbayItemId] = new EbayObservedState(true, ListingStatus.Ended, null, 0, null);
        return Task.FromResult(new EbayActionResult(EbayRelistOutcomeKind.Succeeded, command.EbayItemId, command.OfferId, $"req-{Guid.NewGuid():N}", null, null));
    }

    public Task<EbayFeedTaskStatus> SubmitCsvFeedTaskAsync(string accessToken, string csvContent, CancellationToken ct) =>
        Task.FromResult(new EbayFeedTaskStatus($"mock-task-{Guid.NewGuid():N}", "FX_LISTING", "QUEUED", "Mock FX_LISTING CSV queued."));

    public Task<EbayFeedTaskStatus> GetCsvFeedTaskStatusAsync(string accessToken, string taskId, CancellationToken ct) =>
        Task.FromResult(new EbayFeedTaskStatus(taskId, "FX_LISTING", "COMPLETED", "Mock FX_LISTING completed.", "Action,CustomLabel,Status,ItemID\nAdd,MOCK-SKU,Success,315900999999"));

    public Task<EbayMediaUploadResult> CreateImageFromUrlAsync(string accessToken, string sourceImageUrl, CancellationToken ct) =>
        Task.FromResult(new EbayMediaUploadResult(sourceImageUrl, $"https://i.ebayimg.com/images/mock/{Guid.NewGuid():N}/s-l1600.jpg", 201));

    public Task<EbayCategoryConditionPolicy?> GetItemConditionPolicyAsync(string accessToken, string marketplaceId, string categoryId, CancellationToken ct) =>
        Task.FromResult<EbayCategoryConditionPolicy?>(new EbayCategoryConditionPolicy(
            marketplaceId,
            categoryId,
            ItemConditionRequired: true,
            AllowedConditions:
            [
                new EbayConditionOption("1000", "New"),
                new EbayConditionOption("1500", "New other (see details)"),
                new EbayConditionOption("2000", "Certified - Refurbished"),
                new EbayConditionOption("2500", "Seller refurbished"),
                new EbayConditionOption("3000", "Used"),
                new EbayConditionOption("7000", "For parts or not working")
            ]));

    public Task<EbayCompatibilityPolicy?> GetAutomotivePartsCompatibilityPolicyAsync(string accessToken, string marketplaceId, string categoryId, CancellationToken ct) =>
        Task.FromResult<EbayCompatibilityPolicy?>(new EbayCompatibilityPolicy(marketplaceId, categoryId, "SPECIFICATIONS"));

    public Task<EbayCompatibilityValuesResult> GetCompatibilityPropertyValuesAsync(
        string accessToken,
        string categoryTreeId,
        string categoryId,
        string compatibilityProperty,
        IReadOnlyDictionary<string, string>? filter,
        CancellationToken ct)
    {
        IReadOnlyList<string> mockValues = compatibilityProperty.ToLowerInvariant() switch
        {
            "year" => ["2024", "2023", "2022", "2021", "2020", "2019", "2018"],
            "make" => ["Mercedes-Benz", "BMW", "Honda", "Toyota", "Ford", "Chevrolet"],
            "model" => ["C300", "330i", "Accord", "Camry", "F-150"],
            _ => ["Base"]
        };
        return Task.FromResult(new EbayCompatibilityValuesResult(categoryTreeId, categoryId, compatibilityProperty, mockValues));
    }

    public Task<IReadOnlyList<EbayRateLimitEntry>> GetRateLimitsAsync(string accessToken, string? apiName, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<EbayRateLimitEntry>>(
        [
            new EbayRateLimitEntry("inventory", "sell.inventory", 2_000_000, 1_999_840, 86400, DateTimeOffset.UtcNow.AddHours(12)),
            new EbayRateLimitEntry("feed", "sell.feed", 100_000, 99_990, 86400, DateTimeOffset.UtcNow.AddHours(12)),
            new EbayRateLimitEntry("taxonomy", "commerce.taxonomy", 5_000, 4_992, 86400, DateTimeOffset.UtcNow.AddHours(12)),
            new EbayRateLimitEntry("media", "commerce.media.image", 200_000, 199_950, 86400, DateTimeOffset.UtcNow.AddHours(12))
        ]);

    public Task<IReadOnlyList<EbayCategorySuggestion>> GetCategorySuggestionsAsync(string accessToken, string query, string categoryTreeId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<EbayCategorySuggestion>>(
        [
            new EbayCategorySuggestion("177697", "Alternators & Generators", categoryTreeId, "eBay Motors > Parts & Accessories > Starters, Alternators, ECUs & Wiring > Alternators & Generators"),
            new EbayCategorySuggestion("33710", "Headlight Assemblies", categoryTreeId, "eBay Motors > Parts & Accessories > Lighting & Lamps > Headlight Assemblies"),
            new EbayCategorySuggestion("33567", "Brake Pads", categoryTreeId, "eBay Motors > Parts & Accessories > Brakes & Brake Parts > Brake Pads")
        ]);

    public Task<IReadOnlyList<EbayCategoryAspect>> GetItemAspectsForCategoryAsync(string accessToken, string categoryTreeId, string categoryId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<EbayCategoryAspect>>(
        [
            new EbayCategoryAspect("Brand", true, "RECOMMENDED", ["Mercedes-Benz", "BMW", "Honda", "Toyota", "Unbranded"]),
            new EbayCategoryAspect("Manufacturer Part Number", false, "RECOMMENDED", []),
            new EbayCategoryAspect("OE/OEM Part Number", false, "RECOMMENDED", []),
            new EbayCategoryAspect("Type", false, "RECOMMENDED", ["Alternator", "Headlight Assembly", "Brake Pad Set"]),
            new EbayCategoryAspect("Placement on Vehicle", false, "RECOMMENDED", ["Front", "Rear", "Left", "Right"])
        ]);

    public Task<IReadOnlyList<EbaySoldLineItem>> GetRecentSoldLineItemsAsync(string accessToken, DateTimeOffset sinceUtc, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<EbaySoldLineItem>>(Array.Empty<EbaySoldLineItem>());

    public Task<IReadOnlyList<EbayOrderDto>> GetRecentOrdersAsync(string accessToken, DateTimeOffset sinceUtc, int limit, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<EbayOrderDto> sample =
        [
            new EbayOrderDto(
                OrderId: "12-90451-88101",
                CreatedAt: now.AddHours(-3),
                LastModifiedAt: now.AddHours(-2),
                FulfillmentStatus: "NOT_STARTED",
                PaymentStatus: "PAID",
                CancelState: "NONE_REQUESTED",
                BuyerUsername: "cal_euro_tech",
                TotalAmount: 149.99m,
                Currency: "USD",
                ShipToName: "Marcus Vance",
                ShipToLocation: "Sacramento, CA, 95814",
                ShippingService: "UPSGround",
                ShipByDate: now.AddHours(21),
                LineItems:
                [
                    new EbayOrderLineItemDto(
                        "100001", "110592257690", "BNZ-SBX-1001",
                        "2019-2021 Mercedes-Benz C300 W205 OEM Alternator 150A Used",
                        1, 149.99m, "USD", "NOT_STARTED", now.AddHours(21),
                        "https://www.sandbox.ebay.com/itm/110592257690")
                ]),
            new EbayOrderDto(
                OrderId: "12-90451-88072",
                CreatedAt: now.AddDays(-2),
                LastModifiedAt: now.AddDays(-1),
                FulfillmentStatus: "FULFILLED",
                PaymentStatus: "PAID",
                CancelState: "NONE_REQUESTED",
                BuyerUsername: "bimmer_garage_tx",
                TotalAmount: 400.00m,
                Currency: "USD",
                ShipToName: "Elena Cruz",
                ShipToLocation: "Austin, TX, 78701",
                ShippingService: "FedExHomeDelivery",
                ShipByDate: now.AddDays(-1),
                LineItems:
                [
                    new EbayOrderLineItemDto(
                        "100002", "110592257691", "BNZ-SBX-1002",
                        "2020 BMW 330i G20 Left Driver LED Headlight Assembly OEM Used",
                        1, 400.00m, "USD", "FULFILLED", now.AddDays(-1),
                        "https://www.sandbox.ebay.com/itm/110592257691")
                ])
        ];
        return Task.FromResult(sample);
    }

    public Task<IReadOnlyList<EbaySyncedListing>> SyncListingsAsync(string accessToken, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<EbaySyncedListing> items =
        [
            new EbaySyncedListing(
                "315900112233", "BNZ-MB-4012", "EBAY_MOTORS_US", "33576",
                "2019-2021 Mercedes-Benz C300 W205 OEM Alternator 150A Used",
                148.95m, "USD", 1, ListingStatus.Ended, ListingFormat.FixedPrice,
                EbayManagementSource.ThirdPartyTool, false, true, now.AddHours(-14),
                JsonSerializer.Serialize(new { itemId = "315900112233", conditionId = "3000", brand = "Mercedes-Benz", mileage = "54,210 miles", partGrade = "A", source = "MockSync" })),
            new EbaySyncedListing(
                "315900112234", "BNZ-BMW-8890", "EBAY_MOTORS_US", "33710",
                "2020 BMW 330i G20 Left Driver LED Headlight Assembly OEM Used",
                425.00m, "USD", 1, ListingStatus.Ended, ListingFormat.FixedPrice,
                EbayManagementSource.TradingApi, false, true, now.AddHours(-30),
                JsonSerializer.Serialize(new { itemId = "315900112234", conditionId = "3000", brand = "BMW", mileage = "41,800 miles", partGrade = "A", source = "MockSync" })),
            new EbaySyncedListing(
                "315900112235", "BNZ-HON-VAR1", "EBAY_MOTORS_US", "33560",
                "2018-2020 Honda Accord Door Mirror Assembly [Multi-Color]",
                135.50m, "USD", 2, ListingStatus.Ended, ListingFormat.MultiVariation,
                EbayManagementSource.ThirdPartyTool, true, true, now.AddHours(-5),
                JsonSerializer.Serialize(new { itemId = "315900112235", conditionId = "3000", brand = "Honda", source = "MockSync" })),
            new EbaySyncedListing(
                "315900112236", "BNZ-TOY-101", "EBAY_MOTORS_US", "33560",
                "2019 Toyota Camry 2.5L ABS Anti-Lock Brake Pump Module OEM Used",
                189.99m, "USD", 1, ListingStatus.Active, ListingFormat.FixedPrice,
                EbayManagementSource.InventoryApi, false, true, null,
                JsonSerializer.Serialize(new { itemId = "315900112236", conditionId = "3000", brand = "Toyota", mileage = "62,150 miles", partGrade = "A", source = "MockSync" }))
        ];

        foreach (var item in items)
        {
            _remoteState.TryAdd(item.EbayItemId, new EbayObservedState(true, item.Status, item.EbayItemId, item.Quantity, item.Price));
        }

        return Task.FromResult(items);
    }

    public Task<EbayObservedState> GetCurrentListingStateAsync(string accessToken, string ebayItemId, EbayManagementSource source, CancellationToken ct)
    {
        if (BehaviorMode == MockBehaviorMode.AlreadyActiveOnEbay)
        {
            return Task.FromResult(new EbayObservedState(true, ListingStatus.Active, ebayItemId, 1, 10m));
        }

        if (_remoteState.TryGetValue(ebayItemId, out var state))
        {
            return Task.FromResult(state);
        }

        return Task.FromResult(new EbayObservedState(true, ListingStatus.Ended, ebayItemId, 1, 10m));
    }

    public Task<EbayRelistResult> RelistListingAsync(string accessToken, EbayRelistCommand command, CancellationToken ct)
    {
        RelistCallsCount++;

        switch (BehaviorMode)
        {
            case MockBehaviorMode.TimeoutOnRelist:
                return Task.FromResult(new EbayRelistResult(
                    EbayRelistOutcomeKind.AmbiguousTimeout,
                    null,
                    $"req-{command.OperationId:N}",
                    null,
                    "HTTP_TIMEOUT",
                    "Simulated timeout waiting for eBay relist response."));

            case MockBehaviorMode.RateLimited429:
                return Task.FromResult(new EbayRelistResult(
                    EbayRelistOutcomeKind.RateLimited,
                    null,
                    $"req-{command.OperationId:N}",
                    null,
                    "EBAY_429",
                    "eBay API rate limit reached (429)."));

            case MockBehaviorMode.VerifyNotActive:
                var partialId = $"{command.EbayItemId}-REL";
                _remoteState[command.EbayItemId] = new EbayObservedState(true, ListingStatus.Ended, null, command.Quantity, command.Price);
                return Task.FromResult(new EbayRelistResult(
                    EbayRelistOutcomeKind.Succeeded,
                    partialId,
                    $"req-{command.OperationId:N}",
                    null,
                    null,
                    null));

            default:
                var newItemId = $"{command.EbayItemId}R";
                _remoteState[command.EbayItemId] = new EbayObservedState(true, ListingStatus.Active, newItemId, command.Quantity, command.Price);
                _remoteState[newItemId] = new EbayObservedState(true, ListingStatus.Active, newItemId, command.Quantity, command.Price);
                return Task.FromResult(new EbayRelistResult(
                    EbayRelistOutcomeKind.Succeeded,
                    newItemId,
                    $"req-{command.OperationId:N}",
                    null,
                    null,
                    null));
        }
    }

    public async Task<IReadOnlyDictionary<string, EbayActionResult>> BulkDelistListingsOnEbayAsync(
        string accessToken,
        IReadOnlyList<EbayDelistCommand> commands,
        CancellationToken ct)
    {
        var results = new Dictionary<string, EbayActionResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in commands)
        {
            results[cmd.EbayItemId] = await DelistListingOnEbayAsync(accessToken, cmd, ct);
        }
        return results;
    }

    public async Task<IReadOnlyDictionary<string, EbayRelistResult>> BulkRelistListingsOnEbayAsync(
        string accessToken,
        IReadOnlyList<EbayRelistCommand> commands,
        CancellationToken ct)
    {
        var results = new Dictionary<string, EbayRelistResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in commands)
        {
            results[cmd.EbayItemId] = await RelistListingAsync(accessToken, cmd, ct);
        }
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
        if (BehaviorMode == MockBehaviorMode.VerifyNotActive)
        {
            return Task.FromResult(new EbayObservedState(true, ListingStatus.Ended, null, 0, null));
        }

        var idToCheck = newItemId ?? ebayItemId;
        if (_remoteState.TryGetValue(idToCheck, out var state))
        {
            return Task.FromResult(state);
        }

        return Task.FromResult(new EbayObservedState(true, ListingStatus.Active, idToCheck, 1, 10m));
    }
}
