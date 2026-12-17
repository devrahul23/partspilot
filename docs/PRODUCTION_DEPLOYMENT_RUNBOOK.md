# eBay Manager (Benzeen Auto Parts) — Production Deployment & Go-Live Runbook

This runbook covers moving **eBay Manager** from local Sandbox testing to **real eBay Production** + **Azure App Service / Container Apps** + **Azure SQL**.

---

## 1. eBay Developer Production Cutover Checklist

1. **Production Keyset Approval**
   - In [developer.ebay.com](https://developer.ebay.com), wait for Production keyset approval.
   - Create a **Production RuName** with:
     - **Privacy Policy URL:** `https://<your-domain>/privacy`
     - **Auth Accepted URL:** `https://<your-domain>/ebay-connection`
     - **Auth Declined URL:** `https://<your-domain>/ebay-connection?declined=true`
     - **OAuth Enabled:** Checked (with all required `sell.inventory`, `sell.account`, `sell.fulfillment.readonly`, `sell.analytics.readonly`, `commerce.identity.readonly`, `sell.marketing`, `commerce.media` scopes).
2. **Application Growth Check (AGC — Free, Recommended for 50k–100k Catalogs)**
   - Default Trading/LMS limits are **5,000 calls/day**.
   - Submitting eBay's free **Application Growth Check** increases Production Trading API limits up to **1.5M calls/day** while keeping **Sell Inventory API at 2M/day** and **Sell Feed API (`FX_LISTING`) at 100k calls/day (150,000 lines / 14.9 MB per file)**.
3. **Production Environment Variables (Store in Azure Key Vault — Never Commit to Git)**
   ```bash
   ASPNETCORE_ENVIRONMENT=Production
   Database__Provider=SqlServer
   ConnectionStrings__DefaultConnection="Server=tcp:<server>.database.windows.net,1433;Initial Catalog=RelisterDb;..."
   Jwt__SigningKey="<64-char cryptographically random secret>"
   Jwt__Issuer="Relister.Api"
   Jwt__Audience="Relister.Web"
   Ebay__UseMock=false
   Ebay__Environment=Production
   Ebay__ClientId="<Production App ID>"
   Ebay__ClientSecret="<Production Cert ID>"
   Ebay__RedirectUri="<Production RuName>"
   Ebay__WebhookVerificationToken="<32-80 char random token for Marketplace Account Deletion>"
   Ebay__WebhookEndpointUrl="https://<your-api-domain>/api/v1/webhooks/ebay/account-deletion"
   Auth__RegistrationEnabled=true
   Auth__InviteCode=""   # Set a secret code to restrict signups to invited yards, or leave empty for open self-serve SaaS
   Email__Enabled=true
   Email__SmtpHost="smtp.resend.com"   # or smtp.gmail.com / smtp.sendgrid.net / smtp.postmarkapp.com
   Email__SmtpPort=587
   Email__EnableSsl=true
   Email__Username="<SMTP username / 'resend'>"
   Email__Password="<SMTP password / API key>"
   Email__FromEmail="alerts@yourdomain.com"
   Email__FromName="eBay Manager"
   Email__PublicAppUrl="https://<your-domain>"
   ```

---

## 2. Database Setup (Azure SQL / SQL Server)

1. **Generate & Apply Versioned EF Core Migrations**
   `RelisterDbContextFactory` is ready in `src/Relister.Infrastructure/Persistence/RelisterDbContextFactory.cs`:
   ```powershell
   dotnet tool install --global dotnet-ef
   dotnet ef migrations add InitialProductionSchema --project src/Relister.Infrastructure --startup-project src/Relister.Api
   dotnet ef database update --project src/Relister.Infrastructure --startup-project src/Relister.Api
   ```
2. **Apply Row-Level Security (RLS), RCSI & Covering 100k Indexes**
   - Azure SQL enables `READ_COMMITTED_SNAPSHOT ON` by default; on self-hosted SQL Server run `db/006_enable_rcsi_and_100k_indexes.sql`.
   - Apply tenant RLS security policy from `db/001_init_schema_and_rls.sql` & `db/005_bulk_import_batches.sql`.
   - Verify `SELECT name, is_read_committed_snapshot_on FROM sys.databases WHERE name = 'RelisterDb';` returns `1`.

---

## 3. Single-Host Distribution & Packaging (1 URL, Zero CORS)

Run the one-command packager to build the Angular SPA directly into `Relister.Api/wwwroot` and publish both binaries:
```powershell
.\scripts\publish-production.ps1
```
- **API + Web (`artifacts/publish/api`):** Serves the public Landing Page (`/`), self-serve Signup/Login (`/login`, `/signup`), Dashboard, and `/api/v1/*` from **one HTTPS domain** (e.g., `https://app.yourdomain.com`). Customers never install anything and never touch eBay Developer keys. In Production, `EmbeddedOutboxWorker` is disabled automatically so web nodes stay stateless.
- **Worker (`artifacts/publish/worker`):** Run as a dedicated always-on container/WebJob:
  - `OutboxDispatcherWorker`: dispatches queued Relists & processes **25-item Bulk CSV/Excel chunks**.
  - `PeriodicSyncAndWebhookWorker`:
    - Processes eBay Marketplace Account Deletion webhooks continuously.
    - Runs **Auto Sold-Order Sync every 10 minutes** (marks sold Qty=1 parts `Ended` automatically to prevent overselling).
    - Runs **10-way parallel Catalog Sync every 30 minutes**.
  - Hangfire SQL Server storage handles durable retries and dead-letter visibility.

---

## 4. High-Volume 50k–100k Operations in Production

| Volume | Recommended Route | Endpoint / UI Action |
|---|---|---|
| **1 – 500 parts** | 25-item Bulk Sell Inventory API + 5–10-way parallel publish/withdraw | **Start Job** in Bulk CSV / Excel Studio |
| **501 – 100,000 parts (Production only)** | **eBay Sell Feed API (`FX_LISTING`)** — auto-chunked at 14.5 MB / 140,000 lines per file | **Submit via Production FX_LISTING Feed** (`POST /api/v1/bulk-imports/{id}/submit-feed`) + **Check Feed Status** (`GET /feed-status`) |

> **Reminder:** `FX_LISTING` is strictly blocked in Sandbox (`FX_LISTING_SANDBOX_UNSUPPORTED`) per official eBay documentation. It unlocks automatically as soon as `Ebay__Environment=Production`.

---

## 5. Pre-Launch Verification Steps
1. Connect real Benzeen Production eBay account via **eBay Account → Connect eBay**.
2. Click **Sync eBay** and verify Active + Ended listings hydrate with photos, aspects, and fitment.
3. Verify **Settings → Daily Safety Caps** (start conservative on Day 1, e.g., `Create: 100`, `Relist: 50`, `Delist: 50`, then raise as confidence grows).
4. List **3 test parts** via UI / Excel, verify on live `ebay.com`, edit price/photo, delist 1, relist 1, and confirm Audit History + Operations log cleanly.
