<#
.SYNOPSIS
  Builds the single-host eBay Manager package (Angular 22 SPA + .NET 10 Relister.Api),
  creates artifacts/publish/relister-azure.zip, and optionally deploys it to Azure App Service.

.EXAMPLE
  # Build zip + generate strong random Production secrets:
  .\scripts\deploy-azure.ps1 -GenerateSecrets

.EXAMPLE
  # Build zip and deploy directly to Azure App Service (requires Azure CLI: az login):
  .\scripts\deploy-azure.ps1 -ResourceGroup "rg-ebaymanager" -WebAppName "ebaymanager-demo"
#>
param(
    [string]$Configuration = "Release",
    [string]$ResourceGroup = "",
    [string]$WebAppName = "",
    [switch]$GenerateSecrets
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
    if ($GenerateSecrets) {
        $jwtBytes = New-Object byte[] 48
        $vaultBytes = New-Object byte[] 32
        $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
        try {
            $rng.GetBytes($jwtBytes)
            $rng.GetBytes($vaultBytes)
        }
        finally {
            $rng.Dispose()
        }
        $jwtKey = [Convert]::ToBase64String($jwtBytes)
        $vaultKey = [Convert]::ToBase64String($vaultBytes)

        Write-Host ""
        Write-Host "=== Generated Production Secrets (paste into Azure App Service -> Environment variables) ===" -ForegroundColor Green
        Write-Host "Jwt__SigningKey          = $jwtKey"
        Write-Host "TokenVault__Keys__1      = $vaultKey"
        Write-Host "============================================================================================" -ForegroundColor Green
        Write-Host ""
    }

    Write-Host "==> 1/3 Building single-host bundle via publish-production.ps1..." -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "publish-production.ps1") -Configuration $Configuration

    $apiDir = Join-Path $root "artifacts\publish\api"
    $zipPath = Join-Path $root "artifacts\publish\relister-azure.zip"

    Write-Host "==> 2/3 Packaging $zipPath (Linux-safe forward-slash zip)..." -ForegroundColor Cyan
    if (Test-Path $zipPath) {
        Remove-Item $zipPath -Force
    }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $apiFull = (Resolve-Path $apiDir).Path
    $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -Path $apiFull -Recurse -File) {
            $rel = $file.FullName.Substring($apiFull.Length + 1).Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive,
                $file.FullName,
                $rel,
                [System.IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally {
        $archive.Dispose()
    }

    $zipMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    Write-Host "Packaged $zipPath ($zipMb MB)" -ForegroundColor Green

    if (-not [string]::IsNullOrWhiteSpace($ResourceGroup) -and -not [string]::IsNullOrWhiteSpace($WebAppName)) {
        if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
            throw "Azure CLI (az) is not installed. Install it from https://aka.ms/installazurecliwindows or upload $zipPath via Azure Portal -> App Service -> Deployment Center."
        }

        Write-Host "==> 3/3 Deploying zip to Azure App Service '$WebAppName' in '$ResourceGroup'..." -ForegroundColor Cyan
        az webapp deploy --resource-group $ResourceGroup --name $WebAppName --src-path $zipPath --type zip
        if ($LASTEXITCODE -ne 0) {
            throw "az webapp deploy failed."
        }

        Write-Host ""
        Write-Host "Deployed! Verify health at: https://$WebAppName.azurewebsites.net/ready" -ForegroundColor Green
    }
    else {
        Write-Host ""
        Write-Host "==> 3/3 Ready to upload to Azure App Service!" -ForegroundColor Cyan
        Write-Host "  Option A (Azure CLI):  az webapp deploy -g <ResourceGroup> -n <WebAppName> --src-path `"$zipPath`" --type zip"
        Write-Host "  Option B (Browser):    Open https://<WebAppName>.scm.azurewebsites.net/ZipDeployUI and drag-drop relister-azure.zip"
    }
}
finally {
    Pop-Location
}
