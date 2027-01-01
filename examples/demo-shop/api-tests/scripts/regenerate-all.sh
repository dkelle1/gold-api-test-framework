#!/usr/bin/env bash
# One-stop regeneration after API endpoints or DTOs change (Linux / macOS / CI).
# Same steps as regenerate-all.ps1:
#
#   1. (optional, --refresh-swagger) show how the RUNNING services differ from the committed
#      contracts and save their live swagger for review (never overwrites a curated contract)
#   2. (optional, --nswag) regenerate NSwag clients/DTOs from the offline contracts
#      (requires: dotnet tool install -g NSwag.ConsoleCore). The demo shop uses hand-written
#      DTOs; only use --nswag after deleting the hand-written DTO file of a service.
#   3. regenerate test-data builders (*.g.cs) and test scaffolds (*.cs.txt) - generator.json
#   4. regenerate Postman/Bruno collections and k6 scripts - openapi-tools.json
#   5. build the solution to verify everything still compiles
#
# Usage:
#   ./examples/demo-shop/api-tests/scripts/regenerate-all.sh
#   ./examples/demo-shop/api-tests/scripts/regenerate-all.sh --refresh-swagger
#   ./examples/demo-shop/api-tests/scripts/regenerate-all.sh --check      # CI: verify only, write nothing
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"   # examples/demo-shop/api-tests
repo_root="$(cd "$root/../../.." && pwd)"
python_bin="$(command -v python3 || command -v python)"

refresh=false; nswag=false; check=()
for arg in "$@"; do
  case "$arg" in
    --refresh-swagger) refresh=true ;;
    --nswag) nswag=true ;;
    --check) check=(--check) ;;
    -h|--help) sed -n '2,19p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "Unknown option: $arg" >&2; exit 2 ;;
  esac
done

export OPENAPI_TOOLS_CONFIG="$root/openapi-tools.json"

if $refresh; then
  echo "== Step 1: live services vs committed contracts"
  "$root/scripts/refresh-swagger.sh"
else
  echo "== Step 1: skipped (use --refresh-swagger to compare with the running services)"
fi

if $nswag; then
  echo "== Step 2: regenerating NSwag clients"
  (cd "$root/DemoShop.Clients" && for config in nswag-auth.nswag nswag-product.nswag nswag-order.nswag; do
    echo "   nswag run $config"
    nswag run "$config"
  done)
else
  echo "== Step 2: skipped (use --nswag to regenerate DTO clients)"
fi

echo "== Step 3: test-data builders and test scaffolds"
dotnet run --project "$repo_root/framework/src/ApiTestFramework.Generator.Cli" -- --config "$root/generator.json" ${check[@]+"${check[@]}"}

echo "== Step 4: Postman/Bruno collections and k6 scripts"
"$python_bin" "$repo_root/tools/generate_collections.py" ${check[@]+"${check[@]}"}
"$python_bin" "$repo_root/tools/generate_k6.py" ${check[@]+"${check[@]}"}

if [ ${#check[@]} -eq 0 ]; then
  echo "== Step 5: building the solution"
  dotnet build "$repo_root/ApiTestFramework.sln" -v q --nologo
  echo
  echo "Regeneration complete."
  echo "  - Builders:  DemoShop.Steps/Builders/<Service>/Generated/*.g.cs"
  echo "  - Custom:    DemoShop.Steps/Builders/Custom/*.cs (untouched)"
  echo "  - Scaffolds: DemoShop.Tests/Generated/*.cs.txt (promote to .cs by hand)"
else
  echo
  echo "Generated files are up to date."
fi
