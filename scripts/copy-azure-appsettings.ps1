<#
.SYNOPSIS
  Generates Azure App Service "Advanced edit" JSON for Environment variables -> App settings
  and copies it straight to your clipboard (without printing secrets to the console).

.EXAMPLE
  .\scripts\copy-azure-appsettings.ps1 -WebAppName "ebaymanager-demo-rahul" -SqlServer "ebaymanager-sql-rahul.database.windows.net" -SqlUser "CloudSAfd57bf37" -SqlPassword '<YourPassword>'
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$WebAppName,

    [string]$DefaultDomain = "",
    [string]$SqlServer = "ebaymanager-sql-rahul.database.windows.net",
    [string]$SqlDatabase = "RelisterDb",
    [string]$SqlUser = "CloudSAfd57bf37",

    [Parameter(Mandatory = $true)]
    [string]$SqlPassword,

    [string]$InviteCode = "",
    [switch]$MockEbay
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$apiProj = Join-Path $root "src\Relister.Api\Relister.Api.csproj"

# Load local user-secrets (if any) so existing eBay Sandbox / SMTP settings carry over cleanly
$secrets = @{}
try {
    $raw = dotnet user-secrets list --project $apiProj 2>$null
    foreach ($line in $raw) {
        if ($line -match '^\s*([^=]+?)\s*=\s*(.*)$') {
            $secrets[$Matches[1].Trim()] = $Matches[2].Trim()
        }
    }
}
catch {
    # Ignore if user-secrets unavailable
}

function New-RandomBytes([int]$bytesLen) {
    $b = New-Object byte[] $bytesLen
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($b) } finally { $rng.Dispose() }
    return $b
}

function New-RandomBase64([int]$bytesLen) {
    return [Convert]::ToBase64String((New-RandomBytes $bytesLen))
}

function New-RandomHex([int]$bytesLen) {
    return ([BitConverter]::ToString((New-RandomBytes $bytesLen)) -replace '-', '').ToLowerInvariant()
}

$hostName = if (-not [string]::IsNullOrWhiteSpace($DefaultDomain)) {
    $DefaultDomain.Trim() -replace '^https?://', '' -replace '/.*$', ''
} else {
    "$WebAppName.azurewebsites.net"
}
$appUrl = "https://$hostName"
$scmHost = $hostName -replace '\.azurewebsites\.net$', '.scm.azurewebsites.net'
$connStr = "Server=tcp:$SqlServer,1433;Initial Catalog=$SqlDatabase;Persist Security Info=False;User ID=$SqlUser;Password=$SqlPassword;MultipleActiveResultSets=True;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;"

$useMock = if ($MockEbay) { "true" } elseif ($secrets.ContainsKey("Ebay:ClientId") -and -not [string]::IsNullOrWhiteSpace($secrets["Ebay:ClientId"])) { "false" } else { "true" }
$ebayEnv = if ($secrets.ContainsKey("Ebay:Environment")) { $secrets["Ebay:Environment"] } else { "Sandbox" }
$ebayClientId = if ($secrets.ContainsKey("Ebay:ClientId")) { $secrets["Ebay:ClientId"] } else { "" }
$ebayClientSecret = if ($secrets.ContainsKey("Ebay:ClientSecret")) { $secrets["Ebay:ClientSecret"] } else { "" }
$ebayRedirectUri = if ($secrets.ContainsKey("Ebay:RedirectUri")) { $secrets["Ebay:RedirectUri"] } else { "$appUrl/api/v1/ebay/callback" }

$settings = @(
    @{ name = "ASPNETCORE_ENVIRONMENT"; value = "Production"; slotSetting = $false }
    @{ name = "Database__Provider"; value = "SqlServer"; slotSetting = $false }
    @{ name = "ConnectionStrings__DefaultConnection"; value = $connStr; slotSetting = $false }
    @{ name = "Worker__EnableEmbedded"; value = "true"; slotSetting = $false }
    @{ name = "Jwt__SigningKey"; value = (New-RandomBase64 48); slotSetting = $false }
    @{ name = "TokenVault__CurrentKeyVersion"; value = "1"; slotSetting = $false }
    @{ name = "TokenVault__Keys__1"; value = (New-RandomBase64 32); slotSetting = $false }
    @{ name = "Email__PublicAppUrl"; value = $appUrl; slotSetting = $false }
    @{ name = "Cors__AllowedOrigins__0"; value = $appUrl; slotSetting = $false }
    @{ name = "Auth__RegistrationEnabled"; value = "true"; slotSetting = $false }
    @{ name = "Auth__InviteCode"; value = $InviteCode; slotSetting = $false }
    @{ name = "Ebay__UseMock"; value = $useMock; slotSetting = $false }
    @{ name = "Ebay__Environment"; value = $ebayEnv; slotSetting = $false }
    @{ name = "Ebay__ClientId"; value = $ebayClientId; slotSetting = $false }
    @{ name = "Ebay__ClientSecret"; value = $ebayClientSecret; slotSetting = $false }
    @{ name = "Ebay__RedirectUri"; value = $ebayRedirectUri; slotSetting = $false }
    @{ name = "Ebay__AccountDeletionVerificationToken"; value = (New-RandomHex 24); slotSetting = $false }
    @{ name = "Ebay__AccountDeletionEndpointUrl"; value = "$appUrl/api/v1/webhooks/ebay"; slotSetting = $false }
)

# Carry over SMTP email settings if configured in local user-secrets
foreach ($k in @("Email:Enabled", "Email:SmtpHost", "Email:SmtpPort", "Email:EnableSsl", "Email:Username", "Email:Password", "Email:FromEmail", "Email:FromName")) {
    if ($secrets.ContainsKey($k) -and -not [string]::IsNullOrWhiteSpace($secrets[$k])) {
        $settings += @{ name = ($k -replace ':', '__'); value = $secrets[$k]; slotSetting = $false }
    }
}

$json = $settings | ConvertTo-Json -Depth 4
$json | Set-Clipboard

Write-Host ""
Write-Host "Copied $($settings.Count) Azure App Settings JSON to your clipboard!" -ForegroundColor Green
Write-Host "  App URL      : $appUrl"
Write-Host "  SQL Server   : $SqlServer / $SqlDatabase"
Write-Host "  eBay Mode    : UseMock=$useMock (Environment=$ebayEnv)"
Write-Host ""
Write-Host "Next in Azure Portal:" -ForegroundColor Cyan
Write-Host "  1. Open Web App '$WebAppName' -> Settings -> Environment variables -> App settings"
Write-Host "  2. Click 'Advanced edit' -> select all (Ctrl+A) -> paste (Ctrl+V) -> OK"
Write-Host "  3. Click 'Apply' -> 'Confirm'"
Write-Host "  4. Upload artifacts\publish\relister-azure.zip at: https://$scmHost/ZipDeployUI"
Write-Host "  5. Verify: $appUrl/ready"
