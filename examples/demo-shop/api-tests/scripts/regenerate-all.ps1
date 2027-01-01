#!/usr/bin/env pwsh
<#
.SYNOPSIS
    One-stop regeneration pipeline after API endpoints or DTOs change.

.DESCRIPTION
    Chains the regeneration steps in the right order:

      1. (optional, -RefreshSwagger) Compare the RUNNING services with the committed
         contracts and save their live swagger for review (nothing is overwritten)
      2. (optional, -NSwag) Regenerate NSwag clients/DTOs from the offline
         swagger files (requires: dotnet tool install -g NSwag.ConsoleCore).
         NOTE: the demo shop uses hand-written DTOs (DemoShop.Clients/Dtos);
         NSwag writes Generated/*.generated.cs into the SAME namespaces, so
         only use -NSwag after deleting the hand-written DTO file of a service.
      3. Regenerate test-data builders (*.g.cs) and test scaffolds (*.cs.txt)
         from the offline swagger files via ApiTestFramework.Generator.Cli
         (configured by ../generator.json)
      4. Regenerate Postman/Bruno collections and k6 scripts (Python 3.10+;
         skipped with a warning when Python is not installed)
      5. Build the solution to verify everything still compiles

    With -Check nothing is written: the script fails when generated files differ
    from what the contracts produce (what CI does).

    Linux / macOS: use regenerate-all.sh (same steps).

    Hand-written builder customizations (DemoShop.Steps/Builders/Custom/*)
    are partial classes and are never touched by regeneration.

.EXAMPLE
    # Builders + scaffolds only (offline, most common during test development):
    ./examples/demo-shop/api-tests/scripts/regenerate-all.ps1

    # Compare with the running services first (review the drift report):
    ./examples/demo-shop/api-tests/scripts/regenerate-all.ps1 -RefreshSwagger

    # Verify only (CI):
    ./examples/demo-shop/api-tests/scripts/regenerate-all.ps1 -Check
#>
param(
    [switch]$RefreshSwagger,
    [switch]$NSwag,
    [switch]$Check
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot                                 # examples/demo-shop/api-tests
$repoRoot = (Resolve-Path (Join-Path $root "../../..")).Path

# --- 1. Refresh swagger from running services -------------------------------
if ($RefreshSwagger) {
    Write-Host "== Step 1: live services vs committed contracts" -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "refresh-swagger.ps1")
}
else {
    Write-Host "== Step 1: skipped (use -RefreshSwagger to compare with the running services)" -ForegroundColor DarkGray
}

# --- 2. NSwag clients --------------------------------------------------------
if ($NSwag) {
    Write-Host "== Step 2: regenerating NSwag clients" -ForegroundColor Cyan
    Push-Location (Join-Path $root "DemoShop.Clients")
    try {
        foreach ($config in "nswag-auth.nswag", "nswag-product.nswag", "nswag-order.nswag") {
            Write-Host "   nswag run $config" -ForegroundColor Gray
            nswag run $config
            if ($LASTEXITCODE -ne 0) { throw "NSwag failed for $config" }
        }
    }
    finally { Pop-Location }
}
else {
    Write-Host "== Step 2: skipped (use -NSwag to regenerate DTO clients)" -ForegroundColor DarkGray
}

# --- 3. Builders + test scaffolds -------------------------------------------
Write-Host "== Step 3: test-data builders and test scaffolds" -ForegroundColor Cyan
$generatorArgs = @("run", "--project", (Join-Path $repoRoot "framework/src/ApiTestFramework.Generator.Cli"), "--", "--config", (Join-Path $root "generator.json"))
if ($Check) { $generatorArgs += "--check" }
dotnet @generatorArgs
if ($LASTEXITCODE -ne 0) { throw "Generator CLI failed (or, with -Check, generated files are stale)" }

# --- 4. Collections + k6 ------------------------------------------------------
$python = Get-Command python3 -ErrorAction SilentlyContinue
if (-not $python) { $python = Get-Command python -ErrorAction SilentlyContinue }
if ($python) {
    Write-Host "== Step 4: Postman/Bruno collections and k6 scripts" -ForegroundColor Cyan
    $env:OPENAPI_TOOLS_CONFIG = Join-Path $root "openapi-tools.json"
    foreach ($tool in "generate_collections.py", "generate_k6.py") {
        $toolArgs = @((Join-Path $repoRoot "tools/$tool"))
        if ($Check) { $toolArgs += "--check" }
        & $python.Source @toolArgs
        if ($LASTEXITCODE -ne 0) { throw "$tool failed (or, with -Check, generated files are stale)" }
    }
}
else {
    Write-Warning "== Step 4: skipped - Python 3.10+ not found (collections and k6 scripts were not regenerated; CI checks them)"
}

if ($Check) {
    Write-Host ""
    Write-Host "Generated files are up to date." -ForegroundColor Green
    return
}

# --- 5. Verify ---------------------------------------------------------------
Write-Host "== Step 5: building solution" -ForegroundColor Cyan
dotnet build (Join-Path $repoRoot "ApiTestFramework.sln") -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "Build failed after regeneration - check generated code vs DTOs" }

Write-Host ""
Write-Host "Regeneration complete." -ForegroundColor Green
Write-Host "  - Builders:  DemoShop.Steps/Builders/<Service>/Generated/*.g.cs"
Write-Host "  - Custom:    DemoShop.Steps/Builders/Custom/*.cs (untouched)"
Write-Host "  - Scaffolds: DemoShop.Tests/Generated/*.cs.txt (promote to .cs by hand)"
