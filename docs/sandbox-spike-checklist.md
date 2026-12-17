# eBay Sandbox Spike Checklist (Phase 1)

Since target auto-parts sellers use third-party listing management tools, verify these items in the eBay Developer Sandbox **before** enabling `Ebay:UseMock = false` in production:

1. **Create eBay Developer Account & Sandbox App**
   - Register at `developer.ebay.com` and create a **Sandbox** keyset (`ClientId`, `ClientSecret`, `RuName`).
   - Create at least one Sandbox test seller account and 3 test auto-parts listings:
     - Listing A: Fixed-price single-SKU with vehicle fitment (`ItemCompatibilityList`), ended.
     - Listing B: Fixed-price listing created via Trading API / third-party-style XML (`AddFixedPriceItem` -> `EndFixedPriceItem`).
     - Listing C: Multi-variation listing (confirm our `UNSUPPORTED_LISTING_FORMAT` rule blocks it).

2. **Verify OAuth Authorization Code Flow**
   - Configure `Ebay:ClientId`, `Ebay:ClientSecret`, `Ebay:RedirectUri` via `dotnet user-secrets` (never commit secrets).
   - Confirm scopes needed for reading ended listings and executing relist.

3. **Build & Verify Capability Matrix**
   - Test **Sell Inventory API** (`offer -> update -> publish`) vs **Trading API** (`RelistFixedPriceItem`) vs **GraphQL Listing API** (`https://graphqlapi.sandbox.ebay.com/graphql`) vs **Sell Feed API (`LMS_*` XML)** on ended listings created outside Inventory API.
   - **IMPORTANT — `FX_LISTING` IS PRODUCTION-ONLY:** Official eBay Sell Feed docs state that Seller Hub feed types (`FX_LISTING`, `FX_FULFILLMENT`) are **not available in Sandbox** (`https://developer.ebay.com/api-docs/sell/static/feed/fx-feeds.html`). Our `EbaySellFeedClient` blocks `FX_LISTING` when `Ebay:Environment != Production`. Test `FX_LISTING` only in Production using `Action=Draft` for safe dry-runs.
   - Verify **fitment preservation**: inspect the relisted item in Sandbox and confirm `ItemCompatibilityList` survived intact.
   - Verify **GraphQL Listing API SDL** via live Sandbox schema introspection (`https://graphqlapi.sandbox.ebay.com/graphql`) to confirm exact mutation input subfields beyond `listingIdentifier`.
   - Record whether relist reuses the `ItemId` or assigns a new `ItemId` (`ListingLineage`).

4. **Marketplace Account Deletion Endpoint**
   - Configure `Ebay:AccountDeletionVerificationToken` and `Ebay:AccountDeletionEndpointUrl` via `dotnet user-secrets` / Key Vault.
   - Test `GET /api/v1/webhooks/ebay?challenge_code=...` returns the exact SHA-256 `challengeResponse` before applying for production API keys.

5. **Dev Credentials & Local Secrets**
   - Never hardcode passwords in `Program.cs` or `appsettings.json`. Set local dev seed credentials via `dotnet user-secrets --project src/Relister.Api`:
     - `dotnet user-secrets set "DevSeed:Email" "benzeen@autoparts.local"`
     - `dotnet user-secrets set "DevSeed:Password" "<strong-local-password>"`
