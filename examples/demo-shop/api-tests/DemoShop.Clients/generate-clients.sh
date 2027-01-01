#!/usr/bin/env bash
# Generates NSwag clients from the OFFLINE contracts in swagger/ (Linux / macOS).
# Same as generate-clients.bat - no running services needed.
#
# Prerequisite: dotnet tool install -g NSwag.ConsoleCore
# To compare the contracts with running services: ../scripts/refresh-swagger.sh
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

for config in nswag-auth.nswag nswag-product.nswag nswag-order.nswag; do
  echo "Generating from $config ..."
  nswag run "$config"
done

echo "Done. Generated clients are in the Generated/ folder."
