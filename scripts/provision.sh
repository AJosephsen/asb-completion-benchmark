#!/usr/bin/env bash
# Provision a Premium *partitioned* Service Bus namespace for the benchmark, and grant
# the signed-in identity the data roles so DefaultAzureCredential works (no connection
# strings). Premium partitioned is Microsoft's recommended high-throughput setup
# ("Use partitioned premium namespaces"). 4 partitions force a 4 MU floor (~$2.96/hr) —
# tear it down with teardown.sh when you're done.
set -euo pipefail

RG="${RG:-asb-bench-rg}"
LOCATION="${LOCATION:-westeurope}"
NS="${NS:-asbbench$RANDOM}"
MU="${MU:-4}"
PARTITIONS="${PARTITIONS:-4}"

echo "Resource group : $RG ($LOCATION)"
echo "Namespace      : $NS  (Premium, ${MU} MU, ${PARTITIONS} partitions)"

az group create -n "$RG" -l "$LOCATION" -o none

az servicebus namespace create -g "$RG" -n "$NS" -l "$LOCATION" \
  --sku Premium --capacity "$MU" --premium-messaging-partitions "$PARTITIONS" -o none

SCOPE=$(az servicebus namespace show -g "$RG" -n "$NS" --query id -o tsv)
OID=$(az ad signed-in-user show --query id -o tsv 2>/dev/null || true)
# Fall back to the access-token oid (works for managed identity / service principal logins).
if [ -z "${OID:-}" ]; then
  OID=$(az account get-access-token --query accessToken -o tsv | cut -d. -f2 \
        | { read -r p; case $(( ${#p} % 4 )) in 2) p="$p==";; 3) p="$p=";; esac; echo "$p"; } \
        | tr '_-' '/+' | base64 -d 2>/dev/null | grep -o '"oid":"[^"]*"' | cut -d'"' -f4)
fi
echo "Granting data roles to principal: $OID"
for ROLE in "Azure Service Bus Data Sender" "Azure Service Bus Data Receiver"; do
  az role assignment create --assignee-object-id "$OID" --assignee-principal-type User \
    --role "$ROLE" --scope "$SCOPE" -o none || \
  az role assignment create --assignee-object-id "$OID" --assignee-principal-type ServicePrincipal \
    --role "$ROLE" --scope "$SCOPE" -o none
done

echo
echo "Done. Export this and run the benchmark:"
echo "  export ASB_NAMESPACE=\"$NS.servicebus.windows.net\""
echo "  export RG=\"$RG\""
echo "(RBAC can take a minute or two to propagate.)"
