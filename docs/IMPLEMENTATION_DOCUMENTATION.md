# eBay Listing Manager — Complete Implementation & Architecture Documentation

> **Product:** eBay Listing Manager for US Auto Parts (`EBAY_MOTORS_US`)  
> **Purpose:** Replace E-Link (which shut down) for managing ~100,000+ auto-parts listings — single & bulk listing creation, editing, relisting, delisting, vehicle fitment, and fail-closed inventory sync — starting as an internal pilot and architected from day one as a multi-tenant SaaS.  
> **Stack:** `.NET 10` Modular Monolith (EF Core only) · SQL Server + Row-Level Security (RLS) · Angular 22 (Standalone + Signals) · Vitest & xUnit

---

## 1. Architecture Overview & Why Every Tech Decision Was Made

```mermaid
flowchart LR
    UI["Angular 22 SPA (web/)"] -->|JWT + httpOnly Refresh Cookie| API["Relister.Api (.NET 10)"]
    API --> APP["Relister.Application (Workflows + FluentValidation)"]
    APP --> DOM["Relister.Domain (Pure Safety Rules & State Machine)"]
    APP --> INFRA["Relister.Infrastructure (EF Core + AES-256-GCM Vault)"]
    INFRA --> SQL[("SQL Server + RLS + Outbox")]
    WORKER["Relister.Worker (Outbox & Periodic Sync)"] --> APP
    APP --> EBAY["Relister.Integrations.Ebay (Route-Aware Adapter / Mock)"]
    EBAY --> EBAY_API["eBay APIs (Inventory / GraphQL / Sell Feed)"]
```

| Architectural Choice | What We Built | Why We Chose It |
| :--- | :--- | :--- |
| **Modular Monolith (`Relister.slnx`)** | 7 focused `.NET 10` projects (`Domain`, `Contracts`, `Application`, `Infrastructure`, `Integrations.Ebay`, `Api`, `Worker`) + 4 test projects. | Gives clean domain separation and future microservice extractability without distributed-systems overhead during MVP/pilot. |
| **EF Core Only (No Dapper / No Custom SPs)** | All queries, transactions, optimistic concurrency, and atomic `ExecuteUpdateAsync` state claims live in `EfRelisterRepository` + `RelisterDbContext`. | Keeps 100% of data access strongly typed, refactor-safe, maintainable by a small team, and testable against both SQL Server and SQLite. |
| **Defense-in-Depth Multi-Tenancy** | EF Core global query filters (`TenantId`) **plus** SQL Server Row-Level Security (`db/002_rls_policies.sql`) fed by `SqlSessionContextInterceptor` (`sp_set_session_context`). | Even if a developer forgets a `WHERE TenantId = ...` clause, SQL Server blocks cross-tenant reads and writes at the database engine level. |
| **Transactional Outbox + Worker** | `ListingOperations`, `OperationEvents`, `OutboxMessages`, and `AuditLogs` commit in **one SQL transaction**. `OutboxDispatcherWorker` picks up pending messages and executes eBay calls asynchronously. | Guarantees zero lost jobs on crash and eliminates dual-write bugs between SQL Server and the background queue. |
| **Approval-First + Anti-Duplicate Design** | Every relist requires a cryptographic `PreviewHash` + `Idempotency-Key` + active-only SQL unique index + pre-execution state check on eBay. | Duplicate listings violate eBay policy and can suspend an entire 100k-listing store. Every safety boundary defaults to **fail-closed**. |
| **Zero-`localStorage` Auth** | Short-lived JWT Access Token lives strictly in Angular memory (`signal`); Refresh Token lives in an `httpOnly`, `SameSite=Strict` cookie with rotation & reuse detection. | Eliminates XSS token theft via `localStorage` (enforced by automated unit test in `app.spec.ts`). |
| **Route-Aware eBay Integration (`CreatedVia`)** | Every listing tracks `ManagementSource` (`InventoryApi`, `TradingApi`, `ThirdPartyTool`, `GraphQlListingApi`, `SellFeedLms`). | eBay forbids editing Trading/E-Link-created listings with Sell Inventory API (and vice versa). Storing `CreatedVia` prevents silent API rejection. |

---

## 2. Backend Implementation (Layer by Layer)

### 2.1 `src/Relister.Domain` — Pure Business Logic (Zero External Dependencies)
*Why:* Core safety rules and state transitions must never depend on HTTP, SQL, or eBay SDKs so they are deterministic and 100% unit-testable.

- **`Entities/DomainEntities.cs`**: 17 domain entities (`Tenant`, `User`, `RefreshToken`, `EbayAccount`, `Listing`, `ListingSnapshot`, `InventoryCsvImport`, `InventoryCsvRow`, `SkuMapping`, `ListingOperation`, `OperationEvent`, `ListingLineage`, `OutboxMessage`, `WebhookEvent`, `TenantLimit`, `SystemFlag`, `AuditLog`).
- **`Enums/RelisterEnums.cs`**:
  - `ListingStatus`: `Unknown`, `Active`, `Ended`, `Relisted`.
  - `ListingFormat`: `FixedPrice`, `MultiVariation`, `Auction`, `Classified`.
  - `EbayManagementSource`: `InventoryApi`, `TradingApi`, `ThirdPartyTool`, `GraphQlListingApi`, `SellFeedLms`.
  - `OperationAction`: `Relist (1)`, `Create (2)`, `Revise (3)`, `Delist (4)`, `BulkUpload (5)` — **tracks every listing lifecycle action**.
  - `OperationState`: 10 authoritative states (`PendingApproval`, `Approved`, `Queued`, `Running`, `Verifying`, `Succeeded`, `Failed`, `Skipped`, `RequiresReconciliation`, `Cancelled`).
- **`Services/OperationStateMachine.cs`**: Enforces every valid state transition (including `Running -> Queued` for HTTP `429` rate-limit backoff and `Running/Verifying -> RequiresReconciliation` for ambiguous timeouts). Rejects illegal transitions immediately.
- **`Services/RelistEligibilityEvaluator.cs`**: Evaluates ended listings against fail-closed safety rules: blocks active/global/tenant pauses, daily cap exhaustion, multi-variation/auction formats, missing/unmapped SKUs under `FailClosedCsv`, stale CSVs (> `CsvMaxAgeHours`), zero stock, and concurrent in-flight operations.
- **`Services/PreviewHashCalculator.cs`**: Computes a deterministic 64-char SHA-256 hash over `(TenantId, AccountId, ListingId, ItemId, Action, Price, Currency, ProposedQty, RowVersion, Policy, CsvImportId)`. *Why:* If price, stock, or listing state changes between Preview and Approve, the hash mismatches and approval is blocked (`409`).
- **`Services/CsvSafetyValidator.cs`**: Prevents CSV formula injection (`=`, `+`, `-`, `@`, `\t`, `\r`) when importing or exporting spreadsheets.

### 2.2 `src/Relister.Contracts` — API Request/Response Contracts
*Why:* Separates public HTTP JSON schemas from internal EF Core entities so database refactors never accidentally break the Angular client.

- **`Dtos/ApiDtos.cs`**: Strongly typed records for `ListingDto`, `ListingDetailsDto` (full auto-parts metadata, image URLs, package dimensions, shipping policies, and vehicle fitment), `CreateListingRequest`, `UpdateListingRequest`, `DelistListingRequest`, `FitmentEntryDto`, `RelistPreviewResponse`, `RelistApprovalRequest`, `OperationDto`, `OperationEventDto`, `DashboardSummaryDto`, `InventoryCsvImportDto`, `SkuMappingDto`, `EbayAccountDto`, `LoginRequest/Response`, and `PagedResult<T>`.

### 2.3 `src/Relister.Application` — Use Cases, Validation & Ports
*Why:* Coordinates domain logic, repositories, token encryption, and eBay adapters behind clean interfaces (`Ports.cs`) so mock vs. live eBay adapters swap via config.

- **`Abstractions/Ports.cs`**: Interfaces `IRelisterRepository`, `IEbayListingOperations`, `ITokenVault`, `IOperationQueue`, `ITenantContext`, `IClock`.
- **`Services/RelistWorkflowService.cs`**:
  - `GetListingsAsync`: Loads listings, batch-hydrates `ImageUrls` and `Details` from latest `ListingSnapshots` (single query — no N+1), and attaches live eligibility blockers/warnings.
  - `CreateListingFromUiAsync`: Creates `Listing` + `ListingSnapshot` + tracked `ListingOperation` (`Create` or `BulkUpload` for CSV) + `OperationEvent` + `AuditLog`.
  - `UpdateListingFromUiAsync`: Merges partial or full edits with existing snapshot fields (so inline price/qty edits never erase photos or fitment), increments `RowVersion`, appends a new `ListingSnapshot`, and records a tracked `Revise` operation.
  - `DelistListingFromUiAsync`: Ends an active listing (`Status = Ended`, `EndedAt = now`) with an official eBay `EndReason` and records a tracked `Delist` operation.
  - `BuildPreviewAsync` & `ApproveRelistAsync`: Enforces idempotency, `PreviewHash` integrity, active-lock uniqueness, and transactional outbox creation.
  - `ExecuteOperationAsync`: Atomic claim (`Queued -> Running`) → token decrypt/refresh → **pre-check on eBay** (prevents duplicate relist if already active) → execute relist → HTTP `429` exponential backoff with jitter (`NextRetryAt`) → timeout → `RequiresReconciliation` → verify active on eBay → persist `ListingLineage (OriginalItemId -> NewItemId)`.
  - `ReconcileOperationAsync`, `CancelOperationAsync`, `ExportAccountCsvAsync`, `DispatchPendingOutboxAsync`.
- **`Services/ListingSyncAndCsvServices.cs`**:
  - `ListingSyncService`: Syncs eBay listings and tags `CreatedVia`.
  - `InventoryCsvService`: Parses & validates fail-closed stock CSVs, auto-creates SKU mappings, switches tenant inventory policy to `FailClosedCsv`.
- **`Validators/RequestValidators.cs`**: FluentValidation rules enforcing official eBay limits before any DB write:
  - Title `<= 80` chars, Subtitle `<= 55` chars, SKU `<= 50` chars (no formula prefix), per-category `ConditionID` via cached Metadata API `getItemConditionPolicies` with verified fallback (`1000`, `1500`, `2000`, `2500`, `3000`, `7000`), Price `> 0`, US Parts & Accessories free-returns rule (`New`/`New other` `> $10` requires 30+ day free returns; `Used` `3000` & heavy assemblies exempt), `1–24` public **HTTPS** Image URLs (blocks `http://`, `localhost`, `127.0.0.1`, `169.254.*`, `10.*`, `192.168.*`, and unencoded spaces — SSRF guard).
- **`Services/EbayMetadataCacheService.cs`**: SQL-backed cache-aside service for Taxonomy `getCompatibilityPropertyValues` (`EBAY_MOTORS_US` tree `100`, 7-day TTL) and Metadata `getItemConditionPolicies` (24h TTL) to stay well within eBay's 5,000 calls/day Taxonomy/Metadata quota.

### 2.4 `src/Relister.Infrastructure` — Persistence, Security & Queueing
*Why:* Isolates SQL Server, encryption, JWT signing, and background job plumbing from business logic.

- **`Persistence/RelisterDbContext.cs`**: EF Core model configuration, global tenant query filters, `RowVersion` concurrency tokens, `EncryptedRefreshToken` as `NVARCHAR(MAX)`, and SQL Server active-only filtered unique index `WHERE State IN (1, 2, 3, 4, 5, 9)`.
- **`Persistence/SqlSessionContextInterceptor.cs`**: Automatically executes `EXEC sp_set_session_context N'TenantId', @tid` on every SQL connection open so SQL Server RLS policies enforce tenant isolation automatically.
- **`Persistence/EfRelisterRepository.cs`**: Complete EF Core repository implementing atomic `TryClaimOperationForExecutionAsync` (`ExecuteUpdateAsync`), `TryCancelOperationAsync`, `GetLatestSnapshotsForListingsAsync`, `CreateListingAsync`, `UpdateListingAsync`, `DelistListingAsync`, `GetDueRetryOperationIdsAsync`, `SetTenantPauseAsync`, `ProcessWebhookAccountDeletionAsync`, and GDPR `AnonymizeAndDeleteAccountAsync`.
- **`Security/AesGcmTokenVault.cs`**: Encrypts eBay refresh tokens using authenticated **AES-256-GCM** with versioned keys (`KeyVersion`) for zero-downtime key rotation.
- **`Security/JwtTokenService.cs`**: Signs HS256 JWT access tokens + generates cryptographically random refresh tokens stored as SHA-256 hashes.
- **`Queue/OperationQueueAndContext.cs`**: `HttpTenantContext`, `HangfireOperationQueue` (SQL Server mode), and `DirectScopeOperationQueue` (dev/SQLite mode).

### 2.5 `src/Relister.Integrations.Ebay` — Route-Aware Live eBay Adapter & Mock Boundary
*Why:* Keeps all eBay OAuth, RuName, rate-limit, and API quirks behind `IEbayListingOperations` so flipping `Ebay:UseMock = false` activates live Sandbox/Production APIs immediately.

- **`MockEbayListingOperations.cs`**: Deterministic simulator supporting OAuth connect, active & ended auto-parts sync (with fitment & multiple `CreatedVia` routes), create/revise/delist/relist, business policies, and Sell Feed `FX_LISTING` CSV task simulation.
- **`EbayCapabilityAdapter.cs`**: Route-aware production adapter branching strictly on `CreatedVia` (`InventoryApi` vs `GraphQlListingApi`/`TradingApi`/`ThirdPartyTool`), plus `EbayAccountDeletionChallengeHelper` (`SHA256(challengeCode + verificationToken + endpoint)`).
- **`Clients/EbaySellInventoryClient.cs`**: Live Sell Inventory API client (`PUT inventory_item/{sku}`, US Motors `create_or_replace_product_compatibility`, `offer` / `publish` / `withdraw`, `bulk_update_price_quantity`).
- **`Clients/EbayGraphQlListingClient.cs`**: Live GraphQL Listing API client (`https://graphqlapi.ebay.com/graphql`, Sandbox: `https://graphqlapi.sandbox.ebay.com/graphql`) targeting `listingIdentifier` for `updateListing`, `relistListing`, `endListing`, `sellerListings`, and `listing`.
- **`Clients/EbaySellFeedAndAccountClients.cs`**: Live Sell Feed API (`FX_LISTING` `createTask` → `upload_file` → `getTask` → `download_result_file` with ZIP extraction, **Production-only guard** blocking Sandbox calls + 14.9 MB / 150,000-line validation), Commerce Identity API (real `ebayUserId`), and Sell Account API (Fulfillment, Payment, Return Business Policies including `returnsAccepted` / `returnPeriod` / `returnShippingCostPayer`).
- **`Clients/EbayMediaAndMetadataClients.cs`**: Live Media API (`https://apim.ebay.com/commerce/media/v1_beta/image/create_image_from_url`) gated by `MediaPostRateThrottle` (`50 POST / 5 sec`), Metadata API (`get_item_condition_policies`, `get_automotive_parts_compatibility_policies`), Taxonomy API (`category_tree/100/get_compatibility_property_values`), and Developer Analytics API (`developer/analytics/v1_beta/rate_limit/`).
- **`Clients/EbayHttpHelpers.cs`**: Shared Bearer auth, `X-EBAY-C-MARKETPLACE-ID`, `X-EBAY-C-REQUEST-ID` tracking, `429` rate-limit classification, and timeout → `AmbiguousTimeout` safety classification.

### 2.6 `src/Relister.Api` — HTTP API, Security Headers & Rate Limiting
- **`Program.cs`**: Wires DI, EF Core (`SqlServer` or `Sqlite`), Hangfire, JWT auth, `JsonStringEnumConverter` (enums serialized as readable strings like `"Active"`, `"Revise"` instead of numbers), FluentValidation, CORS (allowing credentials for refresh cookies), fixed-window rate limiters (`"auth"` 10 req/min, global 120 req/min), singleton `MediaPostRateThrottle`, and Development-only owner seeding read exclusively from `DevSeed:Email` / `DevSeed:Password` in `dotnet user-secrets` or environment variables (no hardcoded passwords).
- **`Middleware/SecurityAndTenantMiddleware.cs`**: Global exception-to-RFC7807 `ProblemDetails` handler, correlation IDs, security headers (`X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`).
- **Controllers**:
  - `AuthController`: `POST /api/v1/auth/login`, `refresh`, `logout`, `GET me` (account lockout on repeated failed logins + refresh token reuse revocation).
  - `EbayController`: `GET /api/v1/ebay/connect`, `callback`, `account`, `DELETE account`.
  - `ListingsController`: `GET /api/v1/listings`, `GET active`, `GET ended`, `GET {id}`, `POST /api/v1/listings`, `PUT {id}`, `POST {id}/delist`, `POST sync`, `POST {id}/relist-preview`, `POST {id}/relist-approval`.
  - `OperationsInventoryAndWebhookControllers`:
    - `OperationsController`: `GET /api/v1/operations`, `GET {id}`, `POST {id}/reconcile`, `POST {id}/cancel`.
    - `InventoryController`: `POST /api/v1/inventory/imports`, `GET imports/latest`, `GET mappings`, `PUT mappings/{id}`.
    - `DashboardController`: `GET /api/v1/dashboard/summary`.
    - `AdminController`: `POST /api/v1/admin/pause-tenant`, `POST global-pause` (emergency kill switches).
    - `AccountController`: `GET /api/v1/account/export` (CSV data export), `DELETE /api/v1/account` (password-verified anonymization).
    - `WebhooksController`: `GET/POST /api/v1/webhooks/ebay` (eBay Marketplace Account Deletion challenge + async webhook processing).

### 2.7 `src/Relister.Worker` — Background Services
- **`OutboxDispatcherWorker.cs`**: Polls `dbo.OutboxMessages` and due `NextRetryAt` rate-limited operations, dispatches them to `IOperationQueue`.
- **`PeriodicSyncAndWebhookWorker.cs`**: Runs periodic catalog sync for active eBay accounts and processes verified account-deletion webhooks asynchronously.

---

## 3. Database Scripts (`db/`)

| Script | Purpose & Why |
| :--- | :--- |
| `db/001_initial_schema.sql` | Creates all 17 tables, foreign keys, indexes, and the SQL Server active-only filtered unique index `UX_ListingOperations_ActiveLock` (`WHERE State IN (1, 2, 3, 4, 5, 9)`) preventing concurrent duplicate operations while allowing future relist/edit cycles. |
| `db/002_rls_policies.sql` | Creates `sec.fn_TenantAccessPredicate` and Row-Level Security policies across every tenant-scoped table so SQL Server enforces isolation even on raw queries. |
| `db/003_v05_token_length_patch.sql` | Alters `dbo.EbayAccounts.EncryptedRefreshToken` to `NVARCHAR(MAX)` (eBay OAuth Base64 tokens are up to **2 KB** per official docs; `NVARCHAR(MAX)` ensures AES-256-GCM ciphertext overhead and future growth never truncate). |
| `db/004_per_action_safety_caps.sql` | Idempotent patch adding `DailyCreateCap`, `DailyReviseCap`, `DailyRelistCap`, and `DailyDelistCap` to `dbo.TenantLimits` for per-action daily guardrails. |
| `db/005_bulk_import_batches.sql` | Idempotent script creating `dbo.BulkImportBatches` and `dbo.BulkImportRows` (with Row-Level Security policies) so uploaded Bulk CSV batches, edits, removed rows, push outcomes, and failure timestamps are stored permanently in SQL Server. |
| `db/006_ebay_metadata_cache.sql` | Idempotent script creating `dbo.FitmentCompatibilityCacheEntries` (7-day TTL) and `dbo.CategoryConditionPolicyCacheEntries` (24h TTL) to cache Taxonomy & Metadata lookups and protect the 5,000 calls/day quota. |

---

## 4. Frontend Implementation (`web/` — Angular 22)

### 4.1 Core Services & Design System
- **Theme Engine (`styles.scss` + `theme.service.ts`)**: Crisp Stripe/Vercel Light Mode by default (`#f5f7fa` layered canvas + `#ffffff` elevated cards) with a 1-click **Linear Dark Mode** toggle (`data-theme="dark"`). Only persists the non-sensitive theme key on explicit user toggle so initial unauthenticated load keeps `localStorage.length === 0`.
- **Auth Security (`auth.service.ts`, `auth.interceptor.ts`, `auth.guard.ts`)**: Stores JWT strictly in an Angular `signal`, auto-refreshes via `httpOnly` cookie on `401`, and redirects unauthenticated users to `/login`.
- **App Shell (`app.html`, `app.ts`, `app.routes.ts`)**: Seller-native eBay sidebar (**Dashboard**, **Active Listings**, **Ended Listings**, **Add Product**, **Bulk CSV Import**, **Inventory Stock**, **Operations & Jobs**, **eBay Account**, **Settings**), `+ Add Product` CTA button, `Ctrl+K` Command Palette, and global Toast notifications.

### 4.2 Feature Screens (and Why Each Exists)
1. **Dashboard (`overview.component.ts`)**: KPI strip, 3-step Seller Pilot Readiness Checklist (Connect eBay → Sync Catalog → Upload Fail-Closed Stock CSV), Recent Operations feed, and daily quota / 250-revisions-per-item ceilings.
2. **Active Listings (`listings.component.ts`)**:
   - Displays product **photo thumbnails**, SKU, `CreatedVia` route badge, price, stock pills, and fitment badges.
   - **Inline Quick-Edit (`Price / Qty`)**: update price & stock right inside the row without opening a drawer.
   - **Full Tabbed Edit Drawer (`640px` wide)**: 5 tabs (`General & Photos`, `Item Specifics (C:)`, `Price & Shipping`, `Fitment`, and **`History`** with visual before → after diffs and **1-Click Revert** to restore prior snapshots).
   - **Delist Confirmation Drawer**: ends a listing with an official eBay `EndReason` code and logs a tracked `Delist` operation.
3. **Add Product Studio (`add-listing.component.ts`)**:
   - **2-column Shopify/Stripe layout**: Title/SKU/Subtitle (with live `80` and `55` char counters), **Product Photos (Image URLs)** gallery right near the top (live thumbnails, Primary badge, single add + bulk `|`/`newline` paste, `X / 24` counter, HTTPS validation), `C:` auto-parts specifics, and repeatable Vehicle Fitment rows on the left; **Live eBay Card Preview**, Pricing/Stock, US Motors Category/Condition, and Shipping Policies on the sticky right rail.
4. **Ended Listings (`candidates.component.ts`)**: Filterable tabs (`All`, `Eligible`, `Blocked`, `Has Fitment`) with a slide-over Listing Inspector showing live eligibility blockers, stock policy applied, `PreviewHash`, and **Approve & Queue Relist** button.
5. **Bulk CSV Import Studio (`imports.component.ts`)**:
   - Supports official 55-column `#INFO` Seller Hub templates and parent-child `Compatibility` fitment rows.
   - **Column Manager**: remove any unwanted column (`×` on chips or table headers), **Remove Empty Columns**, **Restore Removed Columns**, and **`+ Add Column`** (with eBay presets).
   - **Pinned-Left Row Controls**: checkbox, instant red `×` **Remove Row**, **Remove Selected Rows**, **Remove All Blocked**, and **Undo Removed Rows**.
   - **Inline Editable Spreadsheet**: edit any cell inline with **real-time eBay re-validation**, **Bulk Edit Column** (`Fill Empty Cells` / `Overwrite All Rows`), per-row Details & Fitment drawer with `PicURL` image previews, **Download Cleaned CSV**, and **Push Valid to eBay** (creates Active Listings tracked as `BulkUpload`).
6. **Inventory Stock CSV (`inventory-csv.component.ts`)**: Uploads warehouse stock CSVs to activate fail-closed inventory protection and manage eBay SKU → Warehouse SKU mappings.
7. **Operations & Audit (`operations.component.ts`)**: Filterable by State (`All`, `Needs Reconciliation`, `Succeeded`, `Failed`) **and Action Type** (`Create`, `Revise`, `Relist`, `Delist`, `BulkUpload`), with a slide-over state transition timeline, **Cancel**, and **Check on eBay / Reconcile** controls.
8. **eBay Account (`ebay-connection.component.ts`) & Settings (`settings.component.ts`)**: OAuth connect/disconnect, CSV data export, and password-confirmed GDPR account deletion.

---

## 5. Official eBay Blueprint, Demo CSV Templates & Automated Tests

- **Documentation (`docs/`)**:
  - `docs/ebay-portal-blueprint.md`: Verified eBay Developers Portal reference (3 non-mixable API routes, 55-column US Auto Parts CSV schema, Media/Taxonomy/Metadata/Account/Analytics API limits, and Action-by-Action API matrix).
  - `docs/sandbox-spike-checklist.md`: Step-by-step live Sandbox verification checklist for when your eBay Developer approval arrives.
  - `docs/templates/`: 5 ready-to-use CSVs (`ebay-autoparts-template.csv`, `demo-bulk-create-autoparts.csv`, `demo-bulk-edit-autoparts.csv`, `demo-validation-errors-test.csv`, `demo-inventory-stock.csv`).
- **Test Projects (`tests/`) & CI (`.github/workflows/ci.yml`)**:
  - `Relister.UnitTests` (`DomainSafetyTests.cs`): State machine transitions, fail-closed eligibility rules, `PreviewHash` determinism, CSV formula-injection guards.
  - `Relister.ContractTests` (`EbayContractTests.cs`): eBay adapter contract & account-deletion SHA-256 webhook verification.
  - `Relister.IntegrationTests` (`RelisterWorkflowIntegrationTests.cs`): End-to-end EF Core + workflow + idempotency + tenant isolation tests.
  - `Relister.SandboxE2E` (`SandboxSpikeTests.cs`): Ready for live eBay Sandbox execution once keys arrive.
  - `web/src/app/app.spec.ts`: Angular Vitest suite verifying bootstrap & zero-`localStorage` auth token security.

---

## 6. Current Status & What Remains for Live Production

| Area | Status | Notes |
| :--- | :--- | :--- |
| Core Backend, EF Core SQL Schema, RLS, Auth, Outbox | **Complete & Building (`0 warnings, 0 errors`)** | Run `db/003_v05_token_length_patch.sql` in SSMS if not yet applied. |
| Single Add Product, Full Edit Active Listings, Delist, Relist | **Complete & Tracked End-to-End** | All 5 action types (`Create`, `Revise`, `Relist`, `Delist`, `BulkUpload`) tracked in SQL + Operations UI. |
| Bulk CSV Import (Column/Row Removal, Undo, Inline Edit, Push) | **Complete (Client-Side up to ~2k rows)** | Upgrade to server-side SQL staging when scaling to 10k–100k rows per upload. |
| Live eBay Sandbox/Production Calls | **Blocked on eBay Developer Approval** | Flip `Ebay:UseMock = false`, add Sandbox ClientId/Secret/RuName, run `sandbox-spike-checklist.md`, and wire live Inventory/GraphQL/Sell Feed HTTP methods in `EbayCapabilityAdapter.cs`. |
| Production Hardening | **Planned Next** | Before/after field diffs in `OperationEvents`, per-action daily caps, bulk Active Listings actions, Application Growth Check, and HTTPS Production webhook verification. |
