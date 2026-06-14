# asb-completion-benchmark

A small, reproducible .NET benchmark that isolates **how fast a consumer can receive and
*complete* (settle) messages on an Azure Service Bus topic subscription** — using only
the patterns Microsoft itself documents, so the result can't be waved away as "you held
it wrong."

> **Thesis:** message *completion* (the `PeekLock` settle round-trip) is the dominant
> cost on the receive path, and even with every documented throughput lever applied, a
> subscription's drain rate lands well below Microsoft's own published **~4 MB/s per
> Messaging Unit** egress figure. This repo lets anyone measure it on their own namespace.

## Status

🟡 **Harness complete; first-party measured numbers pending.** The benchmark code,
provisioning/run/teardown scripts, and methodology are done and follow Microsoft's
official guidance. The [Results](#results) table is a template — run `./scripts/run.sh`
against your own Premium namespace to populate it. The "Preliminary observation" below the
table records what we saw in earlier runs with the same SDK and pattern, pending
reproduction through this exact tool. Code in this repo has not yet been compiled in CI.

## Why this is a fair test

Every choice here is the one Microsoft recommends in
[*Performance best practices for Azure Service Bus*](https://learn.microsoft.com/en-us/azure/service-bus-messaging/service-bus-performance-improvements):

| Recommendation (Microsoft Learn) | What this repo does |
| --- | --- |
| Use the latest SDK `Azure.Messaging.ServiceBus` (the older `Microsoft.Azure.ServiceBus` is retired 30 Sep 2026) | Uses `Azure.Messaging.ServiceBus` 7.18.x |
| "AMQP is the most efficient … it implements batching and prefetching" | AMQP (the SDK default) |
| Reuse factories/clients; don't recreate per message | `ServiceBusClient`/`Sender`/`Processor` created once and reused |
| Receive sample: `ServiceBusProcessor` with `AutoCompleteMessages = false`, `MaxConcurrentCalls = 20`, `await args.CompleteMessageAsync(...)` | The `consume --settle complete` path is this sample verbatim |
| "Use multiple message factories to create receivers" | `--factories N` (one `ServiceBusClient` each) |
| Prefetch ≈ 20× processing rate | `--prefetch N` (configurable; off by default per the SDK default of 0) |
| "Use partitioned premium namespaces" | `scripts/provision.sh` creates Premium **partitioned** (4 MU / 4 partitions) |
| Password-less auth | `DefaultAzureCredential` (no connection strings) |

The two facts the thesis rests on are **Microsoft's own words**, not ours:

1. **Egress ceiling.** *"In benchmark tests, the results showed approximately **4 MB/second
   per Messaging Unit (MU) of ingress and egress**."*
2. **Completion is a second round-trip.** *"When operating in the default [PeekLock] mode,
   the client sends a request to receive a message … After the client has received the
   message, it sends a request to complete the message. When setting the receive mode to
   `ReceiveAndDelete`, both steps are combined in a single request."*

So the benchmark simply measures, on real infrastructure, **how much that second
round-trip costs** and **how close to 4 MB/s/MU egress you can actually get.**

## What it measures

Two phases, deliberately separated so sending is **never on the clock**:

- `populate` — fills the subscription with *N* messages (setup; its rate is reported only
  for context).
- `consume` — drains the subscription and reports **msg/s, MB/s**, and — in `complete`
  mode — the **latency distribution of `CompleteMessageAsync` itself** (p50/p95/p99/max).

Three settle modes isolate the cost of completion:

| `--settle` | Receive mode | Completion | Role |
| --- | --- | --- | --- |
| `receivedelete` | `ReceiveAndDelete` | none (combined) | **baseline** — no settle round-trip |
| `complete` | `PeekLock` | explicit `await CompleteMessageAsync` per message | Microsoft's receive sample |
| `autocomplete` | `PeekLock` | SDK auto-completes after the handler | convenience path |

The gap between `receivedelete` and `complete` is the **price of completion**.

## Quick start

Prereqs: .NET 10 SDK, Azure CLI logged in (`az login`), an Azure subscription.

```bash
# 1. Provision a Premium partitioned namespace + grant your identity the data roles
#    (~$2.96/hr while it exists — tear it down when done).
./scripts/provision.sh
export ASB_NAMESPACE="<printed-by-provision>.servicebus.windows.net"
export RG=asb-bench-rg

# 2. Populate once, then benchmark all three settle modes.
./scripts/run.sh

# 3. Stop billing.
./scripts/teardown.sh
```

Or drive it directly:

```bash
dotnet run -c Release --project src/AsbCompletionBenchmark -- \
  populate --namespace "$ASB_NAMESPACE" --messages 200000 --size 1024

dotnet run -c Release --project src/AsbCompletionBenchmark -- \
  consume  --namespace "$ASB_NAMESPACE" --settle complete --concurrency 20 --prefetch 0 --factories 1
```

## Results

Run `./scripts/run.sh` and paste your output here. Template:

| settle mode | concurrency | prefetch | factories | msg/s | MB/s | MB/s per MU | Complete p50 / p99 (ms) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| receivedelete | 20 | 0 | 1 | | | | n/a |
| complete | 20 | 0 | 1 | | | | |
| autocomplete | 20 | 0 | 1 | | | | n/a |

**Preliminary observation (to be reproduced with this tool).** In our own runs with the
same SDK, AMQP, and `ServiceBusProcessor` pattern against a Premium *partitioned*
namespace, per-consumer drain throughput sat in the **low hundreds of messages/second**,
and even with several competing consumers the aggregate stayed **roughly an order of
magnitude below the 4 MB/s/MU egress figure** Microsoft documents — with the `PeekLock` +
`CompleteMessageAsync` path notably slower than `ReceiveAndDelete`. This repo exists so
that claim is *measurable on your own namespace* rather than taken on faith.

## Interpreting the numbers fairly

- **`ReceiveAndDelete` is faster — by design, and at the cost of at-most-once delivery.**
  Microsoft says so explicitly; if you need at-least-once (defer/dead-letter/transactions),
  you pay for the completion round-trip.
- **Prefetch and more factories help receive, but don't remove the per-message settle.**
  Try `--prefetch` (≈20× your processing rate, per the docs) and `--factories` to push the
  number; the `complete` vs `receivedelete` gap is the part this benchmark is about.
- **MB/s, not msg/s, is Service Bus's native unit.** Small messages make the per-operation
  overhead dominate; the tool reports both and compares MB/s to the 4 MB/s/MU figure.

## References (Microsoft Learn / official)

- [Performance best practices for Azure Service Bus](https://learn.microsoft.com/en-us/azure/service-bus-messaging/service-bus-performance-improvements) — tier choice, 4 MB/s/MU benchmark, PeekLock vs ReceiveAndDelete, prefetch, multiple factories, the receive sample.
- [Prefetch messages](https://learn.microsoft.com/en-us/azure/service-bus-messaging/service-bus-prefetch)
- [Service Bus partitioning](https://learn.microsoft.com/en-us/azure/service-bus-messaging/service-bus-partitioning)
- [Official perf sample](https://github.com/Azure-Samples/service-bus-dotnet-messaging-performance) referenced by the docs.
- [`Azure.Messaging.ServiceBus`](https://www.nuget.org/packages/Azure.Messaging.ServiceBus) — the current SDK.

## License

MIT — see [LICENSE](LICENSE).
