# System Design — eBay Listing Manager (US Auto Parts SaaS)

> **Audience:** Written so **everyone** — business owners, auto-parts operations managers, junior developers, and senior architects — can understand how every piece of this system works and why it was designed this way.

---

## 1. The Big Picture (In 30 Seconds)

Auto-parts sellers on eBay Motors (`EBAY_MOTORS_US`) manage **10,000 to 100,000+ listings** with strict requirements: 80-character titles, up to 24 HTTPS product photos, `C:` item specifics (`Brand`, `MPN`, `OE/OEM`, `Prop 65`), heavy-part shipping dimensions, and multi-row vehicle compatibility (`Year / Make / Model / Trim / Engine`).

When legacy tools like **E-Link** shut down, sellers face three dangerous risks:
1. **Overselling out-of-stock parts** (hurts eBay Seller Defect Rate).
2. **Creating duplicate listings** during retries/timeouts (violates eBay policy — risks store suspension).
3. **Mixing incompatible eBay APIs** (eBay rejects Sell Inventory API calls on Trading/E-Link-created listings).

**eBay Listing Manager** solves all three with a **safety-first, approval-first, multi-tenant architecture** built on **.NET 10 (EF Core)**, **SQL Server (with Row-Level Security)**, **Background Workers**, and **Angular 22**.

---

## 2. High-Level System Architecture

```mermaid
flowchart LR
    USER["Auto-Parts Seller / Team\n(Browser: Light & Dark UI)"]

    subgraph FE["Frontend — Angular 22 SPA (web/)"]
        SPA["Dashboard · Active & Ended Listings\nAdd Product · Bulk CSV Import\nInventory Stock · Operations · Settings"]
        AUTH_MEM["In-Memory JWT Signal\n(Zero localStorage tokens)"]
    end

    subgraph API_LAYER["Backend API — Relister.Api (.NET 10)"]
        MW["Security Headers · Rate Limiter\nJWT Auth · Tenant Context"]
        CTRL["Controllers\nAuth · Listings · BulkImports\nOperations · Inventory · Account · Webhooks"]
        APP["Application Layer\nWorkflows · Safety Caps · FluentValidation"]
        DOM["Domain Layer (Pure C#)\n10-State Machine · Eligibility · PreviewHash"]
    end

    subgraph DATA["Data & Messaging — SQL Server (RelisterDb)"]
        RLS["Row-Level Security (RLS)\n+ EF Global Tenant Filters"]
        TABLES[("19 Tables\nListings · Snapshots · BulkBatches\nInventoryCsv · Operations · Audit")]
        OUTBOX[("Transactional Outbox\ndbo.OutboxMessages")]
    end

    subgraph BG["Background Engine — Relister.Worker"]
        DISP["OutboxDispatcherWorker\nClaims Jobs · 429 Backoff Retries"]
        SYNC["PeriodicSyncAndWebhookWorker\nCatalog Sync · Account Deletion"]
    end

    subgraph EBAY_INT["eBay Integration — Relister.Integrations.Ebay"]
        ROUTER["Route-Aware Adapter\n(Branches on CreatedVia)"]
        INV_API["Sell Inventory API\n(2M/day, 25/batch)"]
        GQL_API["GraphQL Listing API\n(5k/day/op, E-Link items)"]
        FEED_API["Sell Feed API\n(FX_LISTING CSV / LMS XML)"]
        SUP_API["Media · Taxonomy · Metadata\nAccount · Analytics · OAuth"]
    end

    USER --> SPA
    SPA --> AUTH_MEM
    AUTH_MEM -->|HTTPS + JWT + httpOnly Cookie| MW
    MW --> CTRL --> APP --> DOM
    APP --> RLS --> TABLES
    APP --> OUTBOX
    OUTBOX -->|Polls & Claims Atomically| DISP
    DISP --> APP
    SYNC --> APP
    APP --> ROUTER
    ROUTER --> INV_API
    ROUTER --> GQL_API
    ROUTER --> FEED_API
    ROUTER --> SUP_API
```

### Why Every Layer Exists
- **Angular 22 Frontend (`web/`):** Fast seller console with live previews, inline spreadsheet editing, photo galleries, and zero sensitive tokens in `localStorage`.
- **`Relister.Api` (Fast Gatekeeper):** Validates inputs, enforces **Global Pause / Workspace Kill Switch / Per-Action Daily Safety Caps**, writes atomically to SQL Server, and returns fast.
- **`Relister.Domain` (Pure Rules):** Zero external dependencies; contains the 10-state machine, eligibility engine, `PreviewHash` calculator, and CSV formula-injection guard.
- **SQL Server + RLS (`RelisterDb`):** Single source of truth for listings, CSV batches, warehouse stock, operations, audit logs, and outbox messages.
- **`Relister.Worker` (Resilient Background Engine):** Runs slow or rate-limited eBay calls unattended, handles HTTP `429` exponential backoff, pauses on ambiguous timeouts, polls eBay Feed Result Files, and processes eBay webhooks.

---

## 3. Core End-to-End Workflows

### 3.1 Bulk CSV Import → Clean → SQL Staging → Partial-Success Push
*Answers: "What happens when I upload a CSV, edit cells, remove columns/rows, and 3 rows have errors?"*

```mermaid
sequenceDiagram
    actor Seller
    participant UI as Bulk CSV Studio (Angular)
    participant API as BulkImports & Listings API
    participant SQL as SQL Server (RelisterDb)
    participant Worker as Relister.Worker (Live Scale)
    participant eBay as eBay API (FX_LISTING / Inventory)

    Seller->>UI: Drop CSV file (up to 55 official eBay columns)
    UI->>UI: Parse #INFO header, parent rows + child Compatibility fitment
    UI->>UI: Live-validate every row (80-char title, HTTPS PicURL, ConditionID, Brand)
    UI->>API: POST /api/v1/bulk-imports (save full batch + rows)
    API->>SQL: Insert BulkImportBatch + BulkImportRows (RLS protected)

    Seller->>UI: Remove unwanted columns, remove/fix bad rows inline
    UI->>API: PUT /api/v1/bulk-imports/{batchId} (save draft edits + soft deletes)
    API->>SQL: Update batch & rows atomically

    Seller->>UI: Click "Push Ready Rows" (Blocked rows automatically skipped)
    loop For each Ready row (or Feed chunk at 100k scale)
        UI->>API: POST /api/v1/listings (Source = BulkCsv)
        API->>SQL: Check Kill Switch + DailyCreateCap
        alt Allowed & Valid
            API->>SQL: Save Listing + Snapshot + ListingOperation(BulkUpload) + AuditLog
            API-->>UI: 201 Created (EbayItemId)
            UI->>API: PATCH /api/v1/bulk-imports/{batchId}/rows/{rowId} (Pushed + Timestamp)
        else Per-Row Error (400)
            API-->>UI: 400 Validation Error (exact message)
            UI->>API: PATCH row (Failed + Error + Timestamp) & continue remaining rows
        else Store Guardrail Hit (409 Paused / 429 Cap / 401 Auth)
            API-->>UI: 409 / 429 Circuit Breaker Triggered
            UI->>UI: Pause remaining rows untouched + show banner
        end
    end

    Note over Worker,eBay: In Live 100k Production Mode, Worker chunks Ready rows into <=14.9MB / <=150,000-line FX_LISTING CSVs (Production-only; no Sandbox),<br/>uploads to Sell Feed API, polls getTask, and maps download_result_file back to every SQL row.

    Seller->>UI: Click "Download Failed Rows CSV" (if any issues)
    UI-->>Seller: Downloads original columns + IssueStage + ErrorDetails + FailedAt
```

---

### 3.2 Approval-First Relist with Warehouse Stock Safety & Anti-Duplicate Guard
*Answers: "How do Inventory Stock CSV, Ended Listings, and Operations & Jobs work together so we never oversell or create duplicates?"*

```mermaid
sequenceDiagram
    actor Seller
    participant UI as Angular Console
    participant API as Relister.Api
    participant SQL as SQL Server (Outbox + Lock)
    participant Worker as Relister.Worker
    participant eBay as eBay API

    Note over Seller,SQL: Morning Step: Upload 2-column Warehouse Stock CSV (SKU, Quantity)
    Seller->>UI: Upload stock.csv in Inventory Stock
    UI->>API: POST /api/v1/inventory/imports
    API->>SQL: Save InventoryCsvImports + Rows + Auto SKU Mappings (Mode = FailClosedCsv)

    Note over Seller,API: Step 1: Preview & Safety Check
    Seller->>UI: Click an Ended Listing to inspect
    UI->>API: POST /api/v1/listings/{id}/relist-preview
    API->>SQL: Check Warehouse Qty > 0, CSV Freshness (<24h), Caps, Pause, Active Lock
    API-->>UI: Eligible + ProposedQty + 64-char SHA-256 PreviewHash

    Note over Seller,SQL: Step 2: Explicit Approval (Transactional Outbox)
    Seller->>UI: Click "Approve & Queue Relist"
    UI->>API: POST /api/v1/listings/{id}/relist-approval (PreviewHash + Idempotency-Key)
    API->>SQL: Verify PreviewHash matches live RowVersion & Stock
    API->>SQL: 1 TX: Insert ListingOperation(Queued) + OperationEvent + OutboxMessage + AuditLog
    API-->>UI: 202 Accepted (OperationId)

    Note over Worker,eBay: Step 3: Background Worker Execution
    Worker->>SQL: Poll Outbox & Atomically Claim (Queued -> Running)
    Worker->>eBay: Pre-Check GetCurrentListingState (already active?)
    alt Already Active on eBay
        Worker->>SQL: Mark Succeeded (No duplicate created!)
    else Confirmed Ended
        Worker->>eBay: RelistListing (using CreatedVia route)
        alt Timeout / Ambiguous Network Error
            Worker->>SQL: Transition -> RequiresReconciliation (STOP! Never blindly retry)
        else HTTP 429 Rate Limited
            Worker->>SQL: Set NextRetryAt (backoff + jitter) -> Queued
        else eBay Accepted
            Worker->>eBay: VerifyListing (confirm Active + NewItemId)
            Worker->>SQL: Mark Succeeded + Save ListingLineage (OriginalItemId -> NewItemId)
        end
    end
```

---

### 3.3 Single Add, Active Edit, Bulk Actions & Delist (Every Action Tracked)

```mermaid
flowchart TD
    ACT["Seller Action\nAdd Product · Inline Edit · Full Edit\nBulk Price · Bulk Stock · Delist · Bulk Delist"]
    VAL["1. FluentValidation\n80-char Title · 55-char Subtitle · Valid ConditionID\nPublic HTTPS Images (SSRF Guard) · No CSV Formulas"]
    GUARD["2. Fail-Closed Safety Guardrails\nGlobal Pause? -> 409\nWorkspace Kill Switch? -> 409\nPer-Action Daily Cap (used + batch > cap)? -> 429"]
    TX["3. Single SQL Transaction\nUpdate dbo.Listings (RowVersion++)\nAppend dbo.ListingSnapshots (Full JSON)\nInsert dbo.ListingOperations (Create/Revise/Delist/BulkUpload)\nInsert dbo.OperationEvents + dbo.AuditLogs"]
    OPS["4. Immediately Visible in Operations & Audit\nFilterable by Action Type & State + Full Timeline"]

    ACT --> VAL --> GUARD --> TX --> OPS
```

---

## 4. Authoritative 10-State Operation Machine

Every listing operation moves strictly through validated transitions enforced by `OperationStateMachine.cs`:

```mermaid
stateDiagram-v2
    [*] --> PendingApproval
    [*] --> Approved
    PendingApproval --> Approved: Seller approves
    PendingApproval --> Cancelled: Seller cancels
    Approved --> Queued: Outbox queued
    Approved --> Cancelled: Seller cancels
    Queued --> Running: Worker atomic claim
    Queued --> Cancelled: Seller cancels before pickup
    Queued --> Skipped: Policy/state changed
    Running --> Verifying: eBay accepted call
    Running --> Queued: HTTP 429 backoff (NextRetryAt)
    Running --> RequiresReconciliation: Ambiguous timeout
    Running --> Failed: Known eBay rejection
    Verifying --> Succeeded: Confirmed Active on eBay
    Verifying --> RequiresReconciliation: Verification ambiguous
    Verifying --> Failed: Not active after call
    RequiresReconciliation --> Succeeded: Reconcile confirms eBay succeeded
    RequiresReconciliation --> Queued: Reconcile confirms not run + retry approved
    RequiresReconciliation --> Failed: Reconcile confirms not run
    Succeeded --> [*]
    Failed --> [*]
    Cancelled --> [*]
    Skipped --> [*]
```

---

## 5. Complete Database Design (19 SQL Server Tables)

All tenant tables enforce **double isolation**: EF Core global query filters (`TenantId`) **AND** SQL Server Row-Level Security (`sec.TenantIsolationPolicy` via `SESSION_CONTEXT('TenantId')`).

```mermaid
erDiagram
    Tenants ||--o{ Users : has
    Tenants ||--o{ EbayAccounts : connects
    Tenants ||--|| TenantLimits : configures
    Tenants ||--o{ Listings : owns
    Tenants ||--o{ InventoryCsvImports : uploads
    Tenants ||--o{ SkuMappings : maps
    Tenants ||--o{ BulkImportBatches : stages
    Tenants ||--o{ AuditLogs : records

    EbayAccounts ||--o{ Listings : manages
    Listings ||--o{ ListingSnapshots : versions
    Listings ||--o{ ListingOperations : tracks

    ListingOperations ||--o{ OperationEvents : logs
    ListingOperations ||--o{ ListingLineages : creates
    ListingOperations ||--o{ OutboxMessages : enqueues

    InventoryCsvImports ||--o{ InventoryCsvRows : contains
    BulkImportBatches ||--o{ BulkImportRows : contains
```

### Table-by-Table Purpose

| Group | Tables | What They Store |
| :--- | :--- | :--- |
| **Identity & Auth** | `Tenants`, `Users`, `RefreshTokens` | Multi-tenant workspaces, PBKDF2 password hashes + lockout counters, hashed rotating refresh tokens with reuse detection. |
| **eBay Accounts** | `EbayAccounts` | Seller eBay User ID, **AES-256-GCM encrypted refresh token (`NVARCHAR(MAX)` for 4,000-char tokens)**, `KeyVersion`, scopes, sync timestamp. |
| **Catalog & Snapshots** | `Listings`, `ListingSnapshots` | Active & Ended items (`EbayItemId`, `SKU`, `Price`, `Qty`, `Status`, `ManagementSource/CreatedVia`, `HasFitment`, `RowVersion`) + versioned full JSON snapshots (Image URLs, `C:` specifics, shipping policies, vehicle fitment). |
| **Warehouse Stock** | `InventoryCsvImports`, `InventoryCsvRows`, `SkuMappings` | 2-column warehouse `SKU,Quantity` snapshots used as a fail-closed safety brake before relisting, plus eBay-SKU-to-Warehouse-SKU mappings. |
| **Bulk CSV Staging** | `BulkImportBatches`, `BulkImportRows` | Permanent SQL storage for uploaded 55-column CSVs, column include/exclude config, edited cell values, soft-deleted rows (`IsDeleted` for Undo), fitment child rows, per-row `Pushed/Failed` outcomes, and failure timestamps. |
| **Operations & Reliability** | `ListingOperations`, `OperationEvents`, `ListingLineages`, `OutboxMessages` | Every `Create`, `Revise`, `Relist`, `Delist`, and `BulkUpload` job; active-only unique lock index (`WHERE State IN (1,2,3,4,5,9)`); state timeline; `OriginalItemId -> NewItemId` lineage; transactional worker queue. |
| **Guardrails & Compliance** | `TenantLimits`, `SystemFlags`, `WebhookEvents`, `AuditLogs` | Per-action daily caps (`Create`, `Revise`, `Relist`, `Delist`), `TenantPause` kill switch, `GlobalPause` flag, deduplicated eBay Account Deletion webhooks, append-only audit trail. |

---

## 6. Route-Aware eBay Integration Design (`CreatedVia`)

eBay enforces strict API boundaries: **you cannot mix APIs on the same listing**. Our adapter branches on each listing's `ManagementSource`:

```mermaid
flowchart TD
    OP["Listing Action\n(Create · Revise · Relist · Delist · Bulk)"]
    CHECK{"Check Listing.ManagementSource\n(CreatedVia)"}

    OP --> CHECK
    CHECK -->|"New SKU-first catalog\n(InventoryApi)"| INV["Sell Inventory API\n2,000,000 calls/day\nBulk 25 SKUs/call\nREST JSON + Compatibility API"]
    CHECK -->|"Existing E-Link / Trading item\n(TradingApi / ThirdPartyTool / GraphQl)"| GQL["GraphQL Listing API\ngraphqlapi.ebay.com/graphql\n5,000 calls/actions per day (default)\nupdateListing · relistListing · endListing"]
    CHECK -->|"10k-100k Bulk Batch\n(SellFeedLms / Bulk CSV)"| FEED["Sell Feed API (100k/day)\nFX_LISTING CSV (Prod-only, <=14.9MB / 150k lines)\nor LMS_* XML (<=15 MB)\nAsync Task + ResultFile"]
```

### Supporting eBay APIs (All Quotas Configured in `Ebay:Limits`)
- **Media API (`apim.ebay.com`, `200k/day` for `image` resource, `50 POST / 5s` burst throttle):** Ingests public HTTPS image URLs into permanent eBay-hosted (`i.ebayimg.com`) URLs via `MediaPostRateThrottle`. *(Note: `1M/day` is for Media `document`, not `image`.)*
- **Taxonomy API (US Motors Tree `100`, `5,000 calls/day`):** Fetches required `C:` item specifics (`get_item_aspects_for_category`) and valid `Year / Make / Model / Trim / Engine` vehicle values (`get_compatibility_property_values`). **Cached in SQL (`dbo.FitmentCompatibilityCacheEntries`, 7-day TTL) — never called live per row.**
- **Metadata API (`EBAY_MOTORS_US`, `5,000 calls/day`):** Confirms which leaf categories support fitment (`get_automotive_parts_compatibility_policies`) and which Condition IDs each category allows (`get_item_condition_policies`, **cached in SQL `dbo.CategoryConditionPolicyCacheEntries`, 24h TTL**).
- **Account API:** Pulls active Shipping, Payment, and Return Business Policies (validating mandatory 30+ day free returns on US `New`/`New other` P&A listings `> $10`; `Used` `3000` is exempt).
- **Developer Analytics API (`GET /developer/analytics/v1_beta/rate_limit/`):** Monitors live daily API quotas so workers throttle before hitting HTTP `429`.

---

## 7. Security, Safety & Anti-Failure Architecture

| Threat / Operational Risk | Engineered Control |
| :--- | :--- |
| **Cross-tenant data leak** | JWT-derived `TenantId` + EF Core global query filters + SQL Server Row-Level Security (`sp_set_session_context`). |
| **XSS stealing auth tokens** | Access token stored strictly in Angular memory (`signal`); refresh token in `httpOnly`, `SameSite=Strict` cookie with rotation & reuse revocation. |
| **Database leak exposing eBay tokens** | Refresh tokens encrypted at rest with **AES-256-GCM** + versioned `KeyVersion` for zero-downtime key rotation. |
| **Duplicate eBay listings** | 4 layers: `PreviewHash` freshness check → `Idempotency-Key` → SQL active-only unique lock index → Pre-relist live eBay state check + `RequiresReconciliation` on timeouts. |
| **Accidental store wipeout / runaway CSV** | Global Pause flag + Workspace Emergency Kill Switch (`TenantPause`) + separate **Per-Action Daily Safety Caps** (`Create`, `Revise`, `Relist`, `Delist`). |
| **Overselling out-of-stock parts** | Fail-closed Warehouse Stock CSV mode blocks `Qty = 0`, unmapped SKUs, and stale CSVs (`> CsvMaxAgeHours`). |
| **SSRF via malicious image URLs** | Strict HTTPS-only validator blocks `http://`, `localhost`, `127.0.0.1`, `169.254.*`, `10.*`, `192.168.*`, and unencoded spaces. |
| **CSV Formula Injection (Excel)** | Blocks formula prefixes (`=`, `+`, `-`, `@`) on SKUs and neutralizes them with a leading quote on CSV exports. |
| **eBay Compliance / GDPR** | `GET/POST /api/v1/webhooks/ebay` SHA-256 challenge + async deletion; self-service CSV data export + password-verified account anonymization. |

---

## 8. Scaling Blueprint (From 1 Pilot Store to 100k+ Multi-Tenant SaaS)

| Stage | Catalog Size | How the Architecture Scales |
| :--- | :--- | :--- |
| **Phase 1: Local Pilot (Now)** | 100 – 2,000 parts | Single `Relister.Api` + LocalDB/SQL Server + `DirectScopeOperationQueue` + browser CSV editor backed by `BulkImportBatches`. |
| **Phase 2: Your Company Store** | 100,000 auto parts | Separate `Relister.Api` + `Relister.Worker` instances + SQL Server + Hangfire. Production `FX_LISTING` CSVs chunked within Seller Hub limits (**≤ 14.9 MB / ≤ 150,000 lines** per file; LMS XML **≤ 15 MB**), respecting **5,000 calls/actions per day (default, without Application Growth Check)** or higher post-AGC quotas (`Feed API 100,000/day`, `Inventory API 2,000,000/day`). Paginated server-side grid reads on `BulkImportRows`. |
| **Phase 3: Multi-Tenant SaaS** | 50+ auto-parts sellers (5M+ listings) | Horizontal stateless `Relister.Api` replicas behind load balancer; multiple `Relister.Worker` pods (safe because `TryClaimOperationForExecutionAsync` uses atomic SQL `ExecuteUpdateAsync` compare-and-set); Azure Key Vault / KMS for AES-GCM keys; partitioned SQL indexes on `(TenantId, Status)` and `(TenantId, BatchId, RowNumber)`; per-tenant rate-limit queues backed by eBay Analytics API. |

---

## 9. Plain-English Glossary (For Anyone New to the Project)

- **Tenant:** One company/store workspace. Every seller's data is strictly isolated from all other sellers.
- **Row-Level Security (RLS):** A built-in SQL Server lock that refuses to return another tenant's rows even if application code has a bug.
- **Transactional Outbox:** Writing a job into a SQL table (`OutboxMessages`) in the *same* database transaction as the listing change, so a background worker is guaranteed to pick it up even if the server crashes.
- **Fail-Closed:** If anything is uncertain (stock CSV is old, SKU is unmapped, safety cap reached, eBay timed out), the system **blocks or pauses** rather than guessing and damaging your eBay store.
- **`PreviewHash`:** A cryptographic fingerprint of a listing's exact price, stock, and version at the moment you previewed it — prevents approving stale data if anything changed a second later.
- **`RequiresReconciliation`:** A safety pause when eBay times out mid-request. Forces the system to check eBay's actual live state before retrying, preventing duplicate listings.
- **`CreatedVia` (`ManagementSource`):** Which eBay API originally created a listing (`InventoryApi`, `TradingApi`, `ThirdPartyTool` like E-Link, `GraphQlListingApi`, or `SellFeedLms`).
- **`FX_LISTING`:** eBay's official **Sell Feed API** feed type for uploading Seller Hub CSV files programmatically (**Production-only**; not supported in eBay Sandbox).
- **`RuName`:** eBay's internal Redirect URL identifier configured in the eBay Developer Portal for OAuth login callbacks.
