<#
.SYNOPSIS
  1-command Azure Web App provision + env-var configuration + zip deploy (reuses existing rg-ebaymanager,
  Free F1 App Service Plan, and RelisterDb Azure SQL Database).

.EXAMPLE
  .\scripts\deploy-new-azure-app.ps1 -WebAppName "partspilot-console" -SqlPassword '<YourPassword>'

.EXAMPLE
  # Also rebuild Angular + .NET 10 zip before deploying:
  .\scripts\deploy-new-azure-app.ps1 -WebAppName "partspilot-console" -SqlPassword '<YourPassword>' -Rebuild
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$WebAppName,

    [string]$ResourceGroup = "rg-ebaymanager",
    [string]$SqlServer = "ebaymanager-sql-rahul.database.windows.net",
    [string]$SqlDatabase = "RelisterDb",
    [string]$SqlUser = "CloudSAfd57bf37",

    [Parameter(Mandatory = $true)]
    [string]$SqlPassword,

    [string]$InviteCode = "",
    [switch]$MockEbay,
    [switch]$Rebuild
)

$ErrorActionPreference = "Stop"

if ($WebAppName -match 'ebay') {
    Write-Warning "Avoid putting 'ebay' in WebAppName — Google Safe Browsing flags '*.azurewebsites.net' URLs containing 'ebay' as phishing!"
}

if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
    throw "Azure CLI (az) is not installed. Run once: winget install -e --id Microsoft.AzureCLI   (then restart PowerShell and run: az login)"
}

$root = Split-Path -Parent $PSScriptRoot
$apiProj = Join-Path $root "src\Relister.Api\Relister.Api.csproj"
$zipPath = Join-Path $root "artifacts\publish\relister-azure.zip"

if ($Rebuild -or -not (Test-Path $zipPath)) {
    Write-Host "==> Building fresh single-host zip..." -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "deploy-azure.ps1")
}

Write-Host "==> 1/4 Checking Azure App Service Plan in '$ResourceGroup'..." -ForegroundColor Cyan
$planName = az appservice plan list -g $ResourceGroup --query "[0].name" -o tsv
if ([string]::IsNullOrWhiteSpace($planName)) {
    $planName = "ASP-rgebaymanager-free"
    Write-Host "  Creating Linux Free F1 plan '$planName' in Central India..." -ForegroundColor Yellow
    az appservice plan create -g $ResourceGroup -n $planName --sku F1 --is-linux --location centralindia | Out-Null
}
else {
    Write-Host "  Reusing existing plan: $planName" -ForegroundColor Gray
}

Write-Host "==> 2/4 Creating or verifying Web App '$WebAppName'..." -ForegroundColor Cyan
$existing = az webapp list -g $ResourceGroup --query "[?name=='$WebAppName'].name" -o tsv
if ([string]::IsNullOrWhiteSpace($existing)) {
    az webapp create -g $ResourceGroup -p $planName -n $WebAppName --runtime "DOTNETCORE:10.0" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to create Web App '$WebAppName'. Try another globally unique name." }
}

$defaultHost = (az webapp show -g $ResourceGroup -n $WebAppName --query "defaultHostName" -o tsv).Trim()
if ([string]::IsNullOrWhiteSpace($defaultHost)) {
    throw "Could not resolve defaultHostName for '$WebAppName'."
}
$appUrl = "https://$defaultHost"
Write-Host "  Live URL: $appUrl" -ForegroundColor Green

# Read local user-secrets (eBay Sandbox + SMTP) if configured
$secrets = @{}
try {
    $raw = dotnet user-secrets list --project $apiProj 2>$null
    foreach ($line in $raw) {
        if ($line -match '^\s*([^=]+?)\s*=\s*(.*)$') {
            $secrets[$Matches[1].Trim()] = $Matches[2].Trim()
        }
    }
}
catch {}

function New-RandomBytes([int]$bytesLen) {
    $b = New-Object byte[] $bytesLen
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($b) } finally { $rng.Dispose() }
    return $b
}
function New-RandomBase64([int]$bytesLen) { return [Convert]::ToBase64String((New-RandomBytes $bytesLen)) }
function New-RandomHex([int]$bytesLen) { return ([BitConverter]::ToString((New-RandomBytes $bytesLen)) -replace '-', '').ToLowerInvariant() }

$connStr = "Server=tcp:$SqlServer,1433;Initial Catalog=$SqlDatabase;Persist Security Info=False;User ID=$SqlUser;Password=$SqlPassword;MultipleActiveResultSets=True;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;"
$useMock = if ($MockEbay) { "true" } elseif ($secrets.ContainsKey("Ebay:ClientId") -and -not [string]::IsNullOrWhiteSpace($secrets["Ebay:ClientId"])) { "false" } else { "true" }
$ebayEnv = if ($secrets.ContainsKey("Ebay:Environment")) { $secrets["Ebay:Environment"] } else { "Sandbox" }
$ebayClientId = if ($secrets.ContainsKey("Ebay:ClientId")) { $secrets["Ebay:ClientId"] } else { "" }
$ebayClientSecret = if ($secrets.ContainsKey("Ebay:ClientSecret")) { $secrets["Ebay:ClientSecret"] } else { "" }
$ebayRedirectUri = if ($secrets.ContainsKey("Ebay:RedirectUri")) { $secrets["Ebay:RedirectUri"] } else { "$appUrl/api/v1/ebay/callback" }

$appSettings = @{
    ASPNETCORE_ENVIRONMENT                  = "Production"
    Database__Provider                      = "SqlServer"
    ConnectionStrings__DefaultConnection    = $connStr
    Worker__EnableEmbedded                  = "true"
    Jwt__SigningKey                         = (New-RandomBase64 48)
    TokenVault__CurrentKeyVersion           = "1"
    TokenVault__Keys__1                     = (New-RandomBase64 32)
    Email__PublicAppUrl                     = $appUrl
    Cors__AllowedOrigins__0                 = $appUrl
    Auth__RegistrationEnabled               = "true"
    Auth__InviteCode                        = $InviteCode
    Ebay__UseMock                           = $useMock
    Ebay__Environment                       = $ebayEnv
    Ebay__ClientId                          = $ebayClientId
    Ebay__ClientSecret                      = $ebayClientSecret
    Ebay__RedirectUri                       = $ebayRedirectUri
    Ebay__AccountDeletionVerificationToken  = (New-RandomHex 24)
    Ebay__AccountDeletionEndpointUrl        = "$appUrl/api/v1/webhooks/ebay"
}

foreach ($k in @("Email:Enabled", "Email:SmtpHost", "Email:SmtpPort", "Email:EnableSsl", "Email:Username", "Email:Password", "Email:FromEmail", "Email:FromName")) {
    if ($secrets.ContainsKey($k) -and -not [string]::IsNullOrWhiteSpace($secrets[$k])) {
        $appSettings[($k -replace ':', '__')] = $secrets[$k]
    }
}

Write-Host "==> 3/4 Applying $($appSettings.Count) Environment Variables..." -ForegroundColor Cyan
$tempSettingsFile = Join-Path $env:TEMP ("az-settings-" + [Guid]::NewGuid().ToString("N") + ".json")
try {
    $appSettings | ConvertTo-Json -Depth 4 | Set-Content -Path $tempSettingsFile -Encoding UTF8
    az webapp config appsettings set -g $ResourceGroup -n $WebAppName --settings "@$tempSettingsFile" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply Azure App Settings." }
}
finally {
    if (Test-Path $tempSettingsFile) { Remove-Item $tempSettingsFile -Force }
}

Write-Host "==> 4/4 Deploying $zipPath ..." -ForegroundColor Cyan
az webapp deploy -g $ResourceGroup -n $WebAppName --src-path $zipPath --type zip | Out-Null
if ($LASTEXITCODE -ne 0) { throw "az webapp deploy failed." }

Write-Host ""
Write-Host "DEPLOYED LIVE!" -ForegroundColor Green
Write-Host "  App URL   : $appUrl"
Write-Host "  Health    : $appUrl/ready"
Write-Host "  eBay Mode : UseMock=$useMock ($ebayEnv)"
Write-Host ""
Write-Host "Future code updates are now 1 command:" -ForegroundColor Cyan
Write-Host "  .\scripts\deploy-azure.ps1 -ResourceGroup `"$ResourceGroup`" -WebAppName `"$WebAppName`""
