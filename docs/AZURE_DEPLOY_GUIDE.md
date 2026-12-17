# Azure Deployment Guide (Free Demo → Paid Production)

Deploy **eBay Manager** (`Relister.Api` + bundled Angular 22 SPA + embedded background worker) onto **Azure App Service + Azure SQL Database** for **\$0 during your demo/validation phase**, then scale up to paid production with zero code changes or data migration.

---

## Architecture on Azure

- **Phase 1 — \$0 Free Demo / Pilot (1 App Service + Free Azure SQL):**
  - **Azure App Service (Linux, .NET 10, F1 Free or B1 Basic):** Serves the Angular UI (`wwwroot`), REST API (`/api/*`), and embedded background worker (`Worker__EnableEmbedded=true`).
  - **Azure SQL Database (Free Offer — 100,000 vCore sec/mo, 32 GB storage):** Runs your exact SQL Server schema, Row-Level Security (RLS), RCSI, and 100k bulk indexes.
- **Phase 2 — Paid Production (when you sign paying sellers):**
  - Upgrade App Service to **B1/B2/P0v3** (enable **Always On** so background sync never sleeps).
  - Add a custom domain (e.g., `app.yourbrand.com`) with Azure's free managed TLS certificate.
  - Switch eBay env vars from `Sandbox` → `Production`.
  - *(Optional at high volume)* Set `Worker__EnableEmbedded=false` and host `Relister.Worker` as a separate WebJob / Container App.

---

## Step 1: Create Azure SQL Database (Free Offer — \$0)

1. Sign in to [portal.azure.com](https://portal.azure.com).
2. Search **SQL databases** → click **Create**.
3. When prompted at the top, click **Apply offer** for **Azure SQL Database free offer** (choose **Auto-pause** when free limit is reached so you are never unexpectedly billed).
4. Set:
   - **Resource group:** Create new, e.g. `rg-ebaymanager`
   - **Database name:** `RelisterDb`
   - **Server:** Create new, e.g. `ebaymanager-sql` → choose **Use SQL authentication** → set `sqladmin` + strong password (save it!).
   - **Region:** Pick the closest region (e.g., `East US` or `Central India`) — use the **same region** for App Service.
5. In the **Networking** tab:
   - Set **Connectivity method:** `Public endpoint`
   - Check **Allow Azure services and resources to access this server** (`Yes`)
   - Check **Add current client IP address** (`Yes`) so you can run the schema scripts from your PC.
6. Click **Review + create** → **Create**.
7. Once deployed, apply all 8 database scripts from your PC:

```powershell
.\scripts\apply-azure-sql.ps1 `
  -Server "ebaymanager-sql.database.windows.net" `
  -Database "RelisterDb" `
  -Username "sqladmin" `
  -Password "YourStrongPassword!"
```

> **Tip:** If you don't have `sqlcmd` installed, open **Azure Portal → RelisterDb → Query editor** and run `db/001_initial_schema.sql` through `db/007_password_reset_and_notifications.sql` in order.

---

## Step 2: Create Azure App Service (.NET 10)

1. In Azure Portal, search **App Services** → **Create → Web App**.
2. Set:
   - **Resource group:** `rg-ebaymanager`
   - **Name:** e.g. `ebaymanager-demo` *(gives you `https://ebaymanager-demo.azurewebsites.net` with free HTTPS)*
   - **Publish:** `Code`
   - **Runtime stack:** `.NET 10 (LTS)`
   - **Operating System:** `Linux` (recommended — cheaper & fast) or `Windows`
   - **Region:** Same region as your Azure SQL Server
   - **Pricing plan:** **Free F1** (for \$0 demo) or **Basic B1** (~\$13/mo — unlocks **Always On** + custom domain SSL for live pilots)
3. Click **Review + create** → **Create**.
4. *(If using Basic B1 or higher)* Go to **Settings → Configuration → General settings** → set **Always On = On** so your embedded background worker stays awake for 15-minute sold-order syncs and bulk jobs.

---

## Step 3: Generate Secrets & Configure Environment Variables

First, generate brand-new production keys and build the deployment zip on your PC:

```powershell
.\scripts\deploy-azure.ps1 -GenerateSecrets
```

Copy the generated `Jwt__SigningKey` and `TokenVault__Keys__1`, then open **Azure Portal → Your Web App → Settings → Environment variables**.

### App settings (add these exact keys)

> **Note:** On **Linux App Service**, use **double underscore `__`** (e.g. `Database__Provider`). On Windows App Service, both `__` and `:` work, so `__` works everywhere.

| Name | Value (Demo / Sandbox) | Change for Paid Production |
| :--- | :--- | :--- |
| `ASPNETCORE_ENVIRONMENT` | `Production` | `Production` |
| `Database__Provider` | `SqlServer` | `SqlServer` |
| `ConnectionStrings__DefaultConnection` | `Server=tcp:ebaymanager-sql.database.windows.net,1433;Initial Catalog=RelisterDb;Persist Security Info=False;User ID=sqladmin;Password=YOUR_PWD;MultipleActiveResultSets=True;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;` | Same (or rotate password) |
| `Worker__EnableEmbedded` | `true` | `true` *(or `false` if running dedicated `Relister.Worker`)* |
| `Jwt__SigningKey` | *(paste generated 64-char secret)* | Keep secret! |
| `TokenVault__CurrentKeyVersion` | `1` | `1` |
| `TokenVault__Keys__1` | *(paste generated 32-byte Base64 key)* | Keep secret! |
| `Email__PublicAppUrl` | `https://ebaymanager-demo.azurewebsites.net` | `https://app.yourbrand.com` |
| `Cors__AllowedOrigins__0` | `https://ebaymanager-demo.azurewebsites.net` | `https://app.yourbrand.com` |
| `Auth__RegistrationEnabled` | `true` | `true` |
| `Auth__InviteCode` | `DEMO2026` *(optional gate so strangers can't spam)* | Leave blank for open signup |
| `Ebay__UseMock` | `false` *(or `true` for zero-eBay clickable demo)* | `false` |
| `Ebay__Environment` | `Sandbox` | `Production` |
| `Ebay__ClientId` | *(your eBay Sandbox App ID)* | *(your eBay Production App ID)* |
| `Ebay__ClientSecret` | *(your eBay Sandbox Cert ID)* | *(your eBay Production Cert ID)* |
| `Ebay__RedirectUri` | *(your eBay Sandbox RuName)* | *(your eBay Production RuName)* |
| `Ebay__AccountDeletionVerificationToken` | *(any random 32–64 char string)* | Same token entered in eBay Developer Portal |
| `Ebay__AccountDeletionEndpointUrl` | `https://ebaymanager-demo.azurewebsites.net/api/v1/webhooks/ebay` | `https://app.yourbrand.com/api/v1/webhooks/ebay` |

### Optional Real Email (SMTP) — for Forgot Password & Listing Change Alerts
| Name | Example (Gmail App Password / Brevo / Resend) |
| :--- | :--- |
| `Email__Enabled` | `true` |
| `Email__SmtpHost` | `smtp.gmail.com` (or `smtp-relay.brevo.com`) |
| `Email__SmtpPort` | `587` |
| `Email__EnableSsl` | `true` |
| `Email__Username` | `you@gmail.com` |
| `Email__Password` | *(16-char Gmail App Password or SMTP API key)* |
| `Email__FromEmail` | `you@gmail.com` |
| `Email__FromName` | `eBay Manager` |

Click **Apply** → **Confirm** to restart the App Service with these settings.

---

## Step 4: Deploy Your App to Azure

Pick either method:

### Method A — 1-Command CLI Deploy (Fastest)
```powershell
az login
.\scripts\deploy-azure.ps1 -ResourceGroup "rg-ebaymanager" -WebAppName "ebaymanager-demo"
```

### Method B — Browser Drag-and-Drop (Zero CLI Needed)
1. Run `.\scripts\deploy-azure.ps1` locally to create `artifacts\publish\relister-azure.zip`.
2. Open `https://ebaymanager-demo.scm.azurewebsites.net/ZipDeployUI` in your browser (sign in with Azure).
3. Drag and drop `relister-azure.zip` onto the page.

---

## Step 5: Verify Everything Is Live

1. Check API + Database health:
   - `https://ebaymanager-demo.azurewebsites.net/health` → `{"status":"healthy"}`
   - `https://ebaymanager-demo.azurewebsites.net/ready` → `{"status":"ready"}` *(proves Azure SQL connection works!)*
2. Open `https://ebaymanager-demo.azurewebsites.net`:
   - Confirm the Landing Page loads cleanly over HTTPS.
   - Click **Create Workspace** and register your demo workspace (e.g. **Benzeen Auto Parts**).
3. Update your **eBay Developer Portal → User Tokens → RuName**:
   - Set **Your auth accepted URL** to `https://ebaymanager-demo.azurewebsites.net/api/v1/ebay/callback`.
   - Click **Connect eBay** in the app and verify listings sync.
4. *(If SMTP configured)* Go to **Settings → Email Alerts → Send Test Email**.

---

## Step 6: Going From Free Demo → Paid Production

When real sellers want to sign up and pay:
1. **Upgrade App Service:** Scale up from `F1 Free` → `B1 Basic` (or `P0v3`) and enable **Always On**.
2. **Add Custom Domain:** App Service → **Settings → Custom domains** → add `app.yourbrand.com` + free App Service Managed Certificate.
3. **Unlock eBay Production Keyset:**
   - In eBay Developer Portal → **Alerts & Notifications → Marketplace Account Deletion**, paste:
     - Endpoint: `https://app.yourbrand.com/api/v1/webhooks/ebay`
     - Token: exact value of `Ebay__AccountDeletionVerificationToken`
   - Click **Save** (eBay verifies the endpoint automatically) → create your **Production RuName** → update the 5 `Ebay__*` Production variables in Azure.
4. **Open Signup:** Clear `Auth__InviteCode` so any yard can self-register!
