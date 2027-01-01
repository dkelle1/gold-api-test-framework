#!/usr/bin/env bash
# Compares the RUNNING demo services with the committed contracts and saves their live swagger
# for review (Linux / macOS / CI). Start the stack first:
#     docker compose -f examples/demo-shop/docker-compose.yml up -d --build --wait
#
# The committed contracts (DemoShop.Clients/swagger) are curated: required fields, documented
# 401/403 responses, nullability. The live Swashbuckle output is less precise, so nothing is
# overwritten - the live files go to DemoShop.Clients/swagger/.live/ (git-ignored) and the drift
# report tells what changed. Copy over by hand what you want to keep, then run regenerate-all.sh.
# Services, ports and contract files come from the service catalog (services.catalog.json).
#
# Usage:
#   ./examples/demo-shop/api-tests/scripts/refresh-swagger.sh                 # all services
#   ./examples/demo-shop/api-tests/scripts/refresh-swagger.sh --service OrderService
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"   # examples/demo-shop/api-tests
repo_root="$(cd "$root/../../.." && pwd)"
python_bin="$(command -v python3 || command -v python)"

export OPENAPI_TOOLS_CONFIG="$root/openapi-tools.json"
live_dir="$root/DemoShop.Clients/swagger/.live"

"$python_bin" "$repo_root/tools/contract_drift.py" --save-live "$live_dir" --fail-on none "$@"

echo
echo "Live contracts saved to ${live_dir#"$repo_root"/} - review the report above before changing"
echo "the committed contracts, then run regenerate-all.sh."
