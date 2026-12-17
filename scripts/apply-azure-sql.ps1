<#
.SYNOPSIS
  Applies all RelisterDb SQL scripts (001 through 007) in exact order against an Azure SQL Database
  (or any SQL Server instance).

.EXAMPLE
  .\scripts\apply-azure-sql.ps1 -Server "myserver.database.windows.net" -Database "RelisterDb" -Username "sqladmin" -Password "YourStrongPassword!"
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Server,

    [Parameter(Mandatory = $true)]
    [string]$Database,

    [Parameter(Mandatory = $true)]
    [string]$Username,

    [Parameter(Mandatory = $true)]
    [string]$Password
)

$ErrorActionPreference = "Stop"

if (-not (Get-Command sqlcmd -ErrorAction SilentlyContinue)) {
    throw "sqlcmd is not installed or not in PATH. Install SQL Server Command Line Utilities (sqlcmd) or run the db/*.sql files in order inside Azure Portal -> SQL Database -> Query editor."
}

$root = Split-Path -Parent $PSScriptRoot
$dbDir = Join-Path $root "db"

$scripts = @(
    "001_initial_schema.sql",
    "002_rls_policies.sql",
    "003_v05_token_length_patch.sql",
    "004_per_action_safety_caps.sql",
    "005_bulk_import_batches.sql",
    "006_ebay_metadata_cache.sql",
    "006_enable_rcsi_and_100k_indexes.sql",
    "007_password_reset_and_notifications.sql"
)

Write-Host "==> Applying $($scripts.Count) SQL scripts to $Server / $Database ..." -ForegroundColor Cyan

foreach ($name in $scripts) {
    $path = Join-Path $dbDir $name
    if (-not (Test-Path $path)) {
        throw "Missing SQL script: $path"
    }

    Write-Host "  -> Running $name ..." -ForegroundColor Yellow
    sqlcmd -S $Server -d $Database -U $Username -P $Password -N -I -l 30 -b -i $path
    if ($LASTEXITCODE -ne 0) {
        throw "Failed while executing $name (exit code $LASTEXITCODE)."
    }
}

Write-Host ""
Write-Host "All Azure SQL scripts applied successfully!" -ForegroundColor Green
