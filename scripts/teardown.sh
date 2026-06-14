#!/usr/bin/env bash
# Delete the whole resource group so nothing keeps billing (Premium SB is ~$0.74/hr/MU).
set -euo pipefail
RG="${RG:-asb-bench-rg}"
echo "Deleting resource group: $RG"
az group delete -n "$RG" --yes --no-wait
echo "Deletion started (--no-wait). Verify with: az group exists -n $RG"
