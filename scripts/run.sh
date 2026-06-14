#!/usr/bin/env bash
# Populate the topic once, then run all three settle modes back-to-back so the only
# variable between runs is how (or whether) each message is completed.
set -euo pipefail

: "${ASB_NAMESPACE:?set ASB_NAMESPACE=<ns>.servicebus.windows.net (see scripts/provision.sh)}"
MESSAGES="${MESSAGES:-200000}"
SIZE="${SIZE:-1024}"
PROJ="src/AsbCompletionBenchmark"

run() {  # $1 = settle mode, $2.. = extra args
  local mode="$1"; shift
  echo "════════ repopulate ($MESSAGES msgs) ════════"
  dotnet run -c Release --project "$PROJ" -- populate \
    --namespace "$ASB_NAMESPACE" --messages "$MESSAGES" --size "$SIZE" | tail -1
  echo "════════ consume --settle $mode $* ════════"
  dotnet run -c Release --project "$PROJ" -- consume \
    --namespace "$ASB_NAMESPACE" --settle "$mode" "$@"
  echo
}

# Baseline: no completion at all (combined receive+delete in one request).
run receivedelete --concurrency 20
# Microsoft Learn's exact receive sample: PeekLock + explicit per-message Complete.
run complete       --concurrency 20
# PeekLock with the SDK auto-completing after the handler returns.
run autocomplete   --concurrency 20
