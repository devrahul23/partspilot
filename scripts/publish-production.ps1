<#
.SYNOPSIS
  Packages eBay Manager as a single-host production release:
  - Builds the Angular 22 SPA into src/Relister.Api/wwwroot
  - Publishes Relister.Api (API + bundled Angular UI) to artifacts/publish/api
  - Publishes Relister.Worker (background bulk & sold-order sync) to artifacts/publish/worker
#>
param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
    Write-Host "==> 1/4 Building Angular production bundle..." -ForegroundColor Cyan
    npm --prefix web run build -- --configuration=production
    if ($LASTEXITCODE -ne 0) { throw "Angular production build failed." }

    $spaSource = Join-Path $root "web\dist\web\browser"
    if (-not (Test-Path $spaSource)) {
        $spaSource = Join-Path $root "web\dist\web"
    }
    if (-not (Test-Path (Join-Path $spaSource "index.html"))) {
        throw "Could not locate built Angular index.html under $spaSource"
    }

    Write-Host "==> 2/4 Copying Angular SPA into src/Relister.Api/wwwroot..." -ForegroundColor Cyan
    $wwwroot = Join-Path $root "src\Relister.Api\wwwroot"
    if (Test-Path $wwwroot) {
        Remove-Item $wwwroot -Recurse -Force
    }
    New-Item -ItemType Directory -Path $wwwroot | Out-Null
    Copy-Item -Path (Join-Path $spaSource "*") -Destination $wwwroot -Recurse -Force

    Write-Host "==> 3/4 Publishing Relister.Api (Web + API)..." -ForegroundColor Cyan
    $apiOut = Join-Path $root "artifacts\publish\api"
    dotnet publish src/Relister.Api/Relister.Api.csproj -c $Configuration -o $apiOut
    if ($LASTEXITCODE -ne 0) { throw "Relister.Api publish failed." }

    Write-Host "==> 4/4 Publishing Relister.Worker (Background Engine)..." -ForegroundColor Cyan
    $workerOut = Join-Path $root "artifacts\publish\worker"
    dotnet publish src/Relister.Worker/Relister.Worker.csproj -c $Configuration -o $workerOut
    if ($LASTEXITCODE -ne 0) { throw "Relister.Worker publish failed." }

    Write-Host ""
    Write-Host "Production single-host bundle ready!" -ForegroundColor Green
    Write-Host "  Web + API : $apiOut"
    Write-Host "  Worker    : $workerOut"
    Write-Host ""
    Write-Host "Deploy artifacts/publish/api to Azure App Service / Container Apps / VPS (1 HTTPS domain, zero CORS)."
    Write-Host "Set Auth__InviteCode=<secret> to gate signups for private beta, or leave blank for open self-serve SaaS."
}
finally {
    Pop-Location
}
