# eBay Developer Portal Blueprint — Auto Parts Listing Manager (v0.5)

Complete technical reference verified against eBay Developers Program & Seller Hub Reports documentation for managing a **100k+ US Auto Parts (`EBAY_MOTORS_US`)** catalog via CSV and API.

---

## 1. Three eBay Listing API Routes (Never Mix Per Listing)

Every synced or created listing must store **`CreatedVia`** (`ManagementSource`) and always be edited/relisted through its compatible route:

| Route | Protocol & Format | Default Rate Limit *(Configured in `Ebay:Limits`)* | Works On | Best Role in This App |
| :--- | :--- | :--- | :--- | :--- |
| **Sell Inventory API** | REST JSON (`PUT inventory_item/{sku}` → `POST offer` → `publish_offer`, bulk max 25/call) | **2,000,000 calls/day** | Inventory-API-created listings only | High-throughput new SKU master / multi-marketplace catalogs |
| **GraphQL Listing API** | GraphQL JSON at `https://graphqlapi.ebay.com/graphql` (Sandbox: `https://graphqlapi.sandbox.ebay.com/graphql`); mutations target `listingIdentifier` (`createListing`, `updateListing`, `relistListing`, `endListing`) | **5,000 calls/actions per day** *(default, before Application Growth Check; exact SDL subfields to verify in Sandbox)* | **Trading API** & **GraphQL** listings (errors on Inventory API items) | Clean targeted edits & relists on existing E-Link / Trading-created listings |
| **Sell Feed API (`LMS_*` & `FX_LISTING`)** | Async file upload (`createTask` → `uploadFile` → `getTask` → `download_result_file`). **LMS max `15 MB`/file**; **Seller Hub `FX_LISTING` max `14.9 MB` / `150,000 lines`/file**. | **Feed API: 100,000 calls/day** (default); Trading/LMS baseline **5,000 calls/actions per day** (before Application Growth Check). **`FX_LISTING` is Production-only (no Sandbox).** | `LMS_*` uses XML (`<BulkDataExchangeRequests>`); **`FX_LISTING` uses CSV** | Enterprise 100k bulk creates, bulk revisions, and active inventory reports |

**System-wide eBay constraints (all configurable via `Ebay:Limits` in `appsettings.json`):**
- **250 revisions/day per active listing** across all APIs.
- **Application Growth Check** (`developer.ebay.com/support/app-check`) is free and required to raise default daily limits and unlock restricted APIs.
- **OAuth Token Length:** Official eBay OAuth docs state Base64-encoded tokens can be up to **2 KB**; our DB column `EbayAccounts.EncryptedRefreshToken` uses `NVARCHAR(MAX)` to leave ample headroom for AES-256-GCM ciphertext & future eBay token growth.
- **US Parts & Accessories Free Returns Rule:** US Fixed-Price P&A listings in **`New` (`1000`)** or **`New other` (`1500`)** condition priced **> \$10 USD** (excluding shipping) must offer **free domestic returns (minimum 30 days)**; eBay subsidizes 50% of eBay Labels remorse return shipping. **`Used` (`3000`)**, **`For parts` (`7000`)**, Complete Engines (`33615`), Transmissions (`33727`), and certain Wheels & Tires (`179680`, `66471`, `66473`, `66475`) are **exempt**. Enforced in `EbayPartsReturnsPolicyRule`.

---

## 2. Complete Official eBay Auto-Parts CSV Schema (`FX_LISTING` / Seller Hub Reports)

Official Seller Hub Reports CSV files start with an optional **`#INFO`** metadata row (e.g., `#INFO,Version=0.0.2,Template=fx_category_template_EBAY_US`), followed by the header row. Files must be **UTF-8 Comma Delimited (`.csv`)**—never `.xlsx`.

### A. Action, Identity & Catalog Matching
| Official Column | Rule / Valid Values | Notes |
| :--- | :--- | :--- |
| `*Action(SiteID=US\|Country=US\|Currency=USD\|Version=1193)` | `Add`, `Revise`, `Relist`, `End`, `Draft` | Blank on child `Compatibility` / `Variation` rows. |
| `ItemID` | Numeric eBay Item ID | Required for `Revise`, `Relist`, `End`; blank on `Add`. |
| `CustomLabel` | Alphanumeric SKU, **max 50 chars** | Invisible to buyers; maps to `Listings.SKU`. |
| `Product:UPC` *(or `P:UPC`)* | 12-digit UPC or `Does not apply` | Preserve leading zeros; do not leave blank in strict categories. |
| `Product:EAN` *(or `P:EAN`)* | 13-digit EAN or `Does not apply` | Optional for US parts; common for European OEM brands. |
| `Product:EPID` *(or `P:EPID`)* | Numeric eBay Product ID | Links listing directly to eBay catalog & fitment where available. |

### B. Categories, Title, Condition & Description
| Official Column | Rule / Valid Values | Notes |
| :--- | :--- | :--- |
| `*Category` | Leaf Category ID from **US Motors Tree `100`** | e.g., `33564` Brake Pads, `33576` Alternators, `33567` Brake Rotors. |
| `Category2` | Optional secondary leaf Category ID | Incurs extra insertion fee. |
| `StoreCategory` / `StoreCategory2` | Numeric Store Category ID or exact name | Places item inside seller's eBay Store navigation. |
| `*Title` | **Max 80 characters** | Required. |
| `Subtitle` | **Max 55 characters** (optional) | Incurs extra eBay listing upgrade fee. |
| `*ConditionID` | Verified per leaf category via **Metadata API `getItemConditionPolicies`**. Fallback set: `1000` New · `1500` New other (Open Box) · `2000` Certified Refurbished · `2500` Seller Refurbished · `3000` Used · `7000` For Parts/Not Working | Cached in `dbo.CategoryConditionPolicyCacheEntries` (24h TTL). |
| `ConditionDescription` | Plain text | Required/strongly recommended when `ConditionID != 1000`. |
| `Description` | HTML or plain text | No active JavaScript; clean mobile-safe HTML. |

### C. Pricing, Best Offer, Quantity & Timing
| Official Column | Rule / Valid Values | Notes |
| :--- | :--- | :--- |
| `*Format` / `*Duration` | `FixedPrice` / `GTC` | Good 'Til Cancelled standard for fixed-price auto parts. |
| `*StartPrice` | Decimal (`54.99`, no `$`) | Must be `> 0`. |
| `*Quantity` | Positive integer on `Add`/`Relist` | `0` blocks create/relist (fail-closed). |
| `BestOfferEnabled` | `1` (enabled) or `0` (disabled) | Optional buyer negotiation toggle. |
| `BestOfferAutoAcceptPrice` | Decimal `< StartPrice` | Optional auto-accept threshold. |
| `MinimumBestOfferPrice` | Decimal `< BestOfferAutoAcceptPrice` | Optional auto-decline threshold. |
| `ImmediatePayRequired` | `1` or `0` | Standard `1` for FixedPrice parts. |
| `LotSize` | Integer `>= 2` (optional) | Only when selling multi-item lots. |
| `ScheduleTime` | `YYYY-MM-DD HH:MM:SS` (optional) | Scheduled start time in eBay server time. |

### D. Media, Location, Business Policies & Package Specs (Heavy Auto Parts)
| Official Column | Rule / Valid Values | Notes |
| :--- | :--- | :--- |
| `PicURL` | Pipe-separated (`\|`) **HTTPS** URLs, **1 to 24 images** | Encode spaces as `%20`. Ingested via Media API with SSRF guard. |
| `*Location` / `PostalCode` / `Country` | e.g., `Detroit, MI` / `48201` / `US` | Required for shipping rate calculation & local search. |
| `DispatchTimeMax` | `0`, `1`, `2`, `3`, `4`, `5`, `10`, `15`, `20` (business days) | `0` = Same-Day Handling. Used when not overridden by Shipping Policy. |
| `ShippingProfileName` / `ReturnProfileName` / `PaymentProfileName` | Exact Business Policy names *(or `ShippingProfileID` / `ReturnProfileID` / `PaymentProfileID`)* | Must match active policies in **Account API**. |
| `WeightMajor` / `WeightMinor` / `WeightUnit` | Pounds / Ounces / `lbs` | Required for Calculated Shipping & freight parts (rotors, alternators, bumpers). |
| `PackageLength` / `PackageWidth` / `PackageDepth` / `MeasurementUnit` | Inches / `in` | Dimensional weight calculation for UPS/FedEx/USPS. |
| `PackageType` / `ShippingIrregular` | e.g., `PackageThickEnvelope`, `LargePackage` / `0` or `1` | Marks bulky/oversized auto parts. |

### E. US Auto-Parts Item Specifics (`C:` Prefix)
Exact required/recommended aspects per leaf category come from **Taxonomy API** (`GET /commerce/taxonomy/v1/category_tree/100/get_item_aspects_for_category?category_id={id}`):

| Column Header | Rule / Example |
| :--- | :--- |
| `C:Brand` | **Required** (`Brembo`, `Denso`, `ACDelco`, or `Unbranded`—never blank) |
| `C:Manufacturer Part Number` | Manufacturer MPN (`P28095N`, or `Does not apply`) |
| `C:OE/OEM Part Number` | Factory OEM number(s) (`45022-TVA-A00`) |
| `C:Interchange Part Number` | Cross-reference numbers (`19185435, 21992598`) |
| `C:Superseded Part Number` | Prior/replaced OEM number(s) |
| `C:Other Part Number` | Additional catalog reference |
| `C:Type` | e.g., `Brake Pad Set`, `Alternator`, `Brake Disc Rotor` |
| `C:Placement on Vehicle` | `Front`, `Rear`, `Left`, `Right`, `Upper`, `Lower` |
| `C:Fitment Type` | `Direct Replacement`, `Performance/Custom`, `Universal` |
| `C:Universal Fitment` | Strictly `Yes` or `No` (`No` when vehicle compatibility rows exist) |
| `C:Performance Part` / `C:Vintage Part` | `Yes` or `No` |
| `C:Manufacturer Warranty` | e.g., `1 Year`, `2 Years`, `Lifetime` |
| `C:Items Included` | e.g., `Mounting Hardware, Shims` |
| `C:Material` / `C:Finish` | e.g., `Ceramic`, `Geomet Coated` |
| `C:Country/Region of Manufacture` | e.g., `United States`, `Japan`, `Mexico` |
| `C:California Prop 65 Warning` | `Warning: Cancer and Reproductive Harm - www.P65Warnings.ca.gov` (required on many brake/electrical/metal parts) |

### F. Vehicle Fitment & Variations (Child Rows)
| Column Header | Parent Row | Child Row |
| :--- | :--- | :--- |
| `Relationship` | *(blank)* | `Compatibility` (vehicle fitment) or `Variation` (multi-SKU variation — blocked in MVP) |
| `RelationshipDetails` | *(blank)* | US Motors: `Year=2018\|Make=Honda\|Model=Accord\|Trim=EX Sedan 4-Door\|Engine=1.5L 1497CC l4 GAS Turbocharged` or `ePID=73956996` (UK/DE/AU: `KType=138422`) |
| `CompatibilityNotes` | *(blank)* | Optional fitment note (`Front Axle Only; Excludes Hybrid`) |

---

## 3. Supporting eBay APIs & OAuth Scopes

| Capability | Official Endpoint | Required OAuth Scope / Grant | Default Limit *(Configured in `Ebay:Limits`)* |
| :--- | :--- | :--- | :--- |
| **Image Upload (Media API)** | `POST https://apim.ebay.com/commerce/media/v1_beta/image/create_image_from_url` *(Sandbox: `apim.sandbox.ebay.com`)* | `sell.inventory` (User token) | **`image` resource: 200,000/day** (max 10%/hr; **`50 POST / 5s`** burst throttled in `MediaPostRateThrottle`). *(Note: `1,000,000/day` applies to `document`, not `image`; `video` is `5,000/day`.)* |
| **Business Policies (Account API)** | `GET /sell/account/v1/fulfillment_policy`, `payment_policy`, `return_policy` | `sell.account.readonly` / `sell.account` (User token) | Standard Sell Account limits (also parses `returnsAccepted`, `returnPeriod`, `returnShippingCostPayer` for P&A free-return validation) |
| **Category Aspects & Fitment Values (Taxonomy API)** | `GET /commerce/taxonomy/v1/category_tree/100/get_item_aspects_for_category` & `GET /commerce/taxonomy/v1/category_tree/100/get_compatibility_property_values` (`EBAY_MOTORS_US` Tree `100`) | `https://api.ebay.com/oauth/api_scope` (App token) | **5,000 calls/day** — **MUST be cached in SQL** (`dbo.FitmentCompatibilityCacheEntries`, **7-day TTL**; never call live per CSV row) |
| **Category Fitment Support & Condition Policies (Metadata API)** | `GET /sell/metadata/v1/marketplace/{marketplace_id}/get_automotive_parts_compatibility_policies` (confirms which categories support fitment) & `get_item_condition_policies` (valid condition IDs per category); also `POST /sell/metadata/v1/compatibilities/get_compatibility_property_values` | `https://api.ebay.com/oauth/api_scope` (App token) | **5,000 calls/day** — cached in `dbo.CategoryConditionPolicyCacheEntries` (**24h TTL**) |
| **Inventory Fitment (Inventory API)** | `PUT /sell/inventory/v1/inventory_item/{sku}/product_compatibility` | `sell.inventory` (User token) | Part of **2,000,000/day** Inventory quota |
| **Quota Monitoring (Developer Analytics API)** | `GET /developer/analytics/v1_beta/rate_limit/` (`getRateLimits`, App token) & `/user_rate_limit/` (`getUserRateLimits`, User token) | `https://api.ebay.com/oauth/api_scope` | App/User quota introspection |
| **Account Deletion Webhook** | `GET/POST /api/v1/webhooks/ebay` (`SHA256(challengeCode + verificationToken + endpoint)`) | Mandatory before Production keys | Fast `200 OK`, async deletion |

### Fitment & Condition Metadata Cache Policy (`EbayMetadataCacheService`)
- **Why:** Commerce Taxonomy API and Sell Metadata API default to **5,000 calls/day** (before Application Growth Check). Calling them live per CSV row on a 100k catalog would exhaust the quota in minutes.
- **Storage:** Global SQL cache tables (`db/006_ebay_metadata_cache.sql`):
  - `dbo.FitmentCompatibilityCacheEntries` keyed by `(CategoryTreeId='100', CategoryId, PropertyName, FilterHash)` — **TTL: 7 days (`168h`)**, configurable via `Ebay:Limits:FitmentCacheTtlHours`.
  - `dbo.CategoryConditionPolicyCacheEntries` keyed by `(MarketplaceId, CategoryId)` — **TTL: 24 hours**, configurable via `Ebay:Limits:ConditionPolicyCacheTtlHours`.
- **Refresh Policy:** Cache-aside read on lookup; expired rows (`ExpiresAt <= UtcNow`) trigger a single live refresh and upsert. Offline/unconnected fallback for condition IDs is strictly `1000, 1500, 2000, 2500, 3000, 7000`.

---

## 4. Official eBay Action-by-Action API Matrix (Every Action Tracked)

Every seller action is tracked atomically in **`dbo.ListingOperations`** (`OperationAction`: `Relist=1`, `Create=2`, `Revise=3`, `Delist=4`, `BulkUpload=5`) + **`dbo.OperationEvents`** (state timeline) + **`dbo.AuditLogs`** (who/when/what):

| Seller Action | Sell Inventory API (New SKU Catalog) | GraphQL Listing API (Trading / E-Link Listings) | Sell Feed API (`FX_LISTING` CSV / `LMS_*` XML) | Tracked DB Artifacts |
| :--- | :--- | :--- | :--- | :--- |
| **Add / List (Single)** | 1) `PUT /sell/inventory/v1/inventory_item/{sku}`<br>2) `PUT /sell/inventory/v1/inventory_item/{sku}/product_compatibility` *(if fitment)*<br>3) `POST /sell/inventory/v1/offer`<br>4) `POST /sell/inventory/v1/offer/{offerId}/publish` | `mutation createListing` (requires `sell.inventory` + approved GraphQL scope) | Trading fallback: `AddFixedPriceItem` (XML) | `Listing` + `ListingSnapshot` + `ListingOperation(Create)` + `OperationEvent` + `AuditLog` |
| **Bulk Upload (CSV)** | `POST /sell/inventory/v1/bulk_create_or_replace_inventory_item` (25/call) + `bulk_create_offer` + `bulk_publish_offer` | Chunked mutations (respect 5,000/day per op cap) | `POST /sell/feed/v1/task` (`feedType: FX_LISTING` for CSV or `LMS_ADD_FIXED_PRICE_ITEM` for XML) → `uploadFile` → poll `getTask` → `getResultFile` | `Listing` + `ListingSnapshot` + `ListingOperation(BulkUpload)` + `OperationEvent` + `AuditLog` + `ExternalTaskId` |
| **Edit / Update (Revise)** | Price/Qty fast-path: `POST /sell/inventory/v1/bulk_update_price_quantity` (25/call)<br>Full edit: `PUT inventory_item/{sku}` + `PUT offer/{offerId}` | `mutation updateListing` (250 revisions/day per active listing) | `FX_LISTING` (`Action=Revise` + `ItemID`) or `LMS_REVISE_FIXED_PRICE_ITEM` / `LMS_REVISE_INVENTORY_STATUS` | `Listing` (RowVersion++) + new `ListingSnapshot` + `ListingOperation(Revise)` + `OperationEvent` + `AuditLog` |
| **Relist (Ended → Active)** | `PUT inventory_item/{sku}` (set qty > 0) → `POST offer/{offerId}/publish` *(or recreate offer if withdrawn)* | `mutation relistListing` (preserves fitment & item specifics; returns new `ItemID`) | `FX_LISTING` (`Action=Relist` + `ItemID`) or `LMS_RELIST_FIXED_PRICE_ITEM` | Pre-check active state → `ListingOperation(Relist)` (10-state machine) → Verify on eBay → `ListingLineage(OriginalItemId → NewItemId)` |
| **Delist (End Active)** | `POST /sell/inventory/v1/offer/{offerId}/withdraw` *(ends listing without deleting SKU)* | `mutation endListing` (requires official `EndReason`: `NotAvailable`, `Incorrect`, `LostOrBroken`, `OtherListingError`) | `FX_LISTING` (`Action=End` + `ItemID` + `EndCode`) or `LMS_END_FIXED_PRICE_ITEM` | `Listing.Status = Ended` + `EndedAt` + `ListingOperation(Delist)` + `OperationEvent` + `AuditLog` |
| **Sync / Read Catalog** | `GET /sell/inventory/v1/inventory_item` + `GET /sell/inventory/v1/offer` | `query sellerListings` (active & ended) | `LMS_ACTIVE_INVENTORY_REPORT` (100k+ bulk snapshot) | Upsert `Listings` + `CreatedVia` route tag + `ListingSnapshots` |

### Mandatory Production Guardrails (From eBay Developer Docs)
1. **Never mix routes on the same listing:** A listing created via `TradingApi`/`ThirdPartyTool` (E-Link) will return an error if edited via Sell Inventory API. Always branch on `Listing.ManagementSource` (`CreatedVia`).
2. **Enforce Idempotency & Never Blindly Retry Timeouts:** Network timeouts must transition to `RequiresReconciliation` and call `GetCurrentListingState` before any retry so you never create duplicate listings on eBay (which violates eBay Duplicate Listing Policy and risks account suspension).
3. **Respect 250 Revisions/Day Per Item & Daily App Quotas:** Check `GET /developer/analytics/v1_beta/rate_limit/` (`getRateLimits`) proactively and throttle/backoff on HTTP `429` with `Retry-After` + jitter. All limits live in `Ebay:Limits` configuration — never hardcoded.
4. **Fitment & Category Validation (Cached in SQL):** Pull leaf categories, `C:` aspects, and Year/Make/Model/Trim/Engine values from **Taxonomy API (Tree `100`)** (`getCompatibilityPropertyValues`), and confirm category fitment support & valid conditions via **Metadata API** (`getAutomotivePartsCompatibilityPolicies` & `getItemConditionPolicies`). Always serve from SQL cache (never live per row).
5. **Images via Media API (`apim.ebay.com`):** Always pre-validate HTTPS URLs (no private IPs, no spaces) or upload via **Media API** (`200,000/day` for `image` resource; `50 POST / 5 sec` sliding-window throttle enforced in `MediaPostRateThrottle`) to obtain permanent eBay Picture Services (`i.ebayimg.com`) URLs.
6. **US P&A Mandatory Free Returns:** For US Fixed-Price Parts & Accessories listings in `New` (`1000`) or `New other` (`1500`) condition priced `> $10`, validate a 30+ day free-returns Business Policy (`Used` `3000` is exempt).
7. **Mandatory Marketplace Account Deletion Webhook:** Keep `GET/POST /api/v1/webhooks/ebay` live and verified before requesting Production keys.

