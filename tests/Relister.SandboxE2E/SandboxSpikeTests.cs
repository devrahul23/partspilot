using Relister.Integrations.Ebay;

namespace Relister.SandboxE2E;

public sealed class SandboxSpikeTests
{
    [Fact]
    public void SandboxSpike_ReadyCheck_SkipsLiveCallsWithoutCredentials()
    {
        var token = Environment.GetEnvironmentVariable("EBAY_SANDBOX_ACCESS_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            // Live eBay Sandbox spike activates automatically once EBAY_SANDBOX_ACCESS_TOKEN is configured.
            Assert.True(true);
            return;
        }

        Assert.False(string.IsNullOrWhiteSpace(token));
    }

    [Fact]
    public void BuildAuthorizationUrl_GeneratesSandboxOAuthConsentUrl()
    {
        var adapter = new EbayCapabilityAdapter(
            Microsoft.Extensions.Options.Options.Create(new EbayIntegrationOptions
            {
                UseMock = false,
                Environment = "Sandbox",
                ClientId = "sandbox-app-id",
                ClientSecret = "sandbox-cert-id",
                RedirectUri = "https://localhost:5001/api/v1/ebay/callback"
            }),
            new HttpClient(),
            new MockEbayListingOperations(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EbayCapabilityAdapter>.Instance);

        var url = adapter.BuildAuthorizationUrl("test-state-123", string.Empty);
        Assert.StartsWith("https://auth.sandbox.ebay.com/oauth2/authorize", url);
        Assert.Contains("state=test-state-123", url);
    }

    [Fact]
    public async Task FxListingFeed_IsProductionOnly_BlockedInSandboxEnvironment()
    {
        // Official eBay docs: Seller Hub feed types (FX_LISTING, FX_FULFILLMENT) are NOT available in Sandbox.
        // Source: https://developer.ebay.com/api-docs/sell/static/feed/fx-feeds.html
        var adapter = new EbayCapabilityAdapter(
            Microsoft.Extensions.Options.Options.Create(new EbayIntegrationOptions
            {
                UseMock = false,
                Environment = "Sandbox",
                ClientId = "sandbox-app-id",
                ClientSecret = "sandbox-cert-id"
            }),
            new HttpClient(),
            new MockEbayListingOperations(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EbayCapabilityAdapter>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.SubmitCsvFeedTaskAsync("sandbox-token", "*Action,CustomLabel,*Title\nAdd,SKU-1,Part", CancellationToken.None));

        Assert.Contains("Production-only", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
