#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Compares the RUNNING demo services with the committed contracts and saves their live
    swagger for review.

.DESCRIPTION
    Start the stack first:
        docker compose -f examples/demo-shop/docker-compose.yml up -d --build --wait

    IMPORTANT: the committed contracts (DemoShop.Clients/swagger) are curated (required
    fields, documented 401/403 responses, nullability). The live Swashbuckle output is less
    precise, so nothing is overwritten: the live files go to DemoShop.Clients/swagger/.live/
    (git-ignored) and the drift report tells what changed. Copy over by hand what you want
    to keep, then run regenerate-all.ps1. See docs/tutorial/02-onboard-a-service.md.

    Services, ports and contract files come from the service catalog
    (services.catalog.json) - there is no list of services in this script.
    Requires Python 3.10+ (tools/contract_drift.py).

.EXAMPLE
    ./examples/demo-shop/api-tests/scripts/refresh-swagger.ps1
    ./examples/demo-shop/api-tests/scripts/refresh-swagger.ps1 -Service OrderService
#>
param(
    [string[]]$Service = @()
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot                                 # examples/demo-shop/api-tests
$repoRoot = (Resolve-Path (Join-Path $root "../../..")).Path

$python = Get-Command python3 -ErrorAction SilentlyContinue
if (-not $python) { $python = Get-Command python -ErrorAction SilentlyContinue }
if (-not $python) { throw "Python 3.10+ is required (tools/contract_drift.py)." }

$env:OPENAPI_TOOLS_CONFIG = Join-Path $root "openapi-tools.json"
$liveDir = Join-Path $root "DemoShop.Clients/swagger/.live"

$toolArgs = @((Join-Path $repoRoot "tools/contract_drift.py"), "--save-live", $liveDir, "--fail-on", "none")
foreach ($name in $Service) { $toolArgs += @("--service", $name) }

& $python.Source @toolArgs
if ($LASTEXITCODE -ne 0) { throw "contract_drift.py failed (exit code $LASTEXITCODE)" }

Write-Host ""
Write-Host "Live contracts saved to DemoShop.Clients/swagger/.live - review the report above before" -ForegroundColor Yellow
Write-Host "changing the committed contracts, then run regenerate-all.ps1." -ForegroundColor Yellow
