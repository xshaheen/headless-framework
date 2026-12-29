# Headless Messaging Benchmarks

Micro-benchmarks for the per-message **publish/consume dispatch** paths in `Headless.Messaging`. The suite
isolates the residual per-dispatch allocation costs a hot-path performance audit identified, so candidate
optimizations can be validated against a baseline.

The benchmarks drive the publish/consume middleware pipelines directly (synchronous, in-process, no transport
or background processor), so they measure exactly the dispatch plumbing — not transport or storage I/O.

## Run

```bash
# All benchmarks (full job — final comparison runs)
dotnet run -c Release --project benchmarks/Headless.Messaging.Benchmarks -- --filter '*'

# Fast smoke check (reduced job)
dotnet run -c Release --project benchmarks/Headless.Messaging.Benchmarks -- --job short --filter '*'

# Dry run (correctness only, not timing)
dotnet run -c Release --project benchmarks/Headless.Messaging.Benchmarks -- -j Dry --filter '*'
```

BenchmarkDotNet writes Markdown and HTML artifacts under `artifacts/benchmark/messaging`. `MemoryDiagnoser` is
always enabled — the **Allocated** column is the headline metric for these allocation-reduction findings.

## Lanes

- **`ConsumeDispatchBenchmarks`** — full per-dispatch path via `ExecuteAsync`, parameterized by registered
  middleware count (0 / 1 / 5). Each call exercises the residual consume dispatch costs:
  - **F-2** middleware resolution (`_ResolveMiddleware`): `GetServices` + LINQ/array materialization per call.
  - Headers: the message carries ten, as a delivered one does. The context reads them in place, so their count must not
    move `Allocated`.
- **`PublishDispatchBenchmarks`** — full per-publish path via `ExecuteAsync`, parameterized by middleware count
  (0 / 1 / 5) and header count (0 / 8). This isolates publish-context creation, header snapshotting, middleware
  service resolution, and delegate-chain construction without transport/storage work.
- **`MessageHeaderBenchmarks`** — isolates the header copy a publish makes: `new MessageHeader(headers)` parameterized by
  header count (4 / 8 / 16), so it can be read independently of the rest of the publish path.

## Database scenarios

Standalone console scenarios against real databases in containers (they need Docker). They print a table instead of
running under BenchmarkDotNet.

- **`relay`** (`PostgreSqlRelayScenario`) — the durable relay against PostgreSQL: publish, lease, and succeed, at
  publish concurrency 1 / 8 / 32.
- **`outbox-save`** (`OutboxSaveScenario`) — an EF Core save carrying 1 / 10 / 100 integration events into the
  enlisted outbox, on PostgreSQL and SQL Server: save latency (mean, p50, p95) and the commands the client sent per
  save. On an ARM host SQL Server runs under emulation, so compare its rows only with each other.
- **`storage-lifecycle [seconds] [rounds] [relaxed]`** (`StorageLifecycleScenario`) — one message's five storage
  commits (store published, succeed, store received, lease, succeed) on PostgreSQL and SQL Server, at 1 / 16 / 64
  workers: messages per second, mean latency per call, and each engine's waits and costliest statements. `relaxed`
  commits without waiting for the log flush, which removes the disk from the comparison; it is a measurement mode, not a
  setting to run. Compare the engines only on x86-64. Set `HEADLESS_BENCH_POSTGRES` and `HEADLESS_BENCH_SQLSERVER` to
  use running servers instead of containers. The scenario clears those servers' statistics and plan cache and changes
  PostgreSQL's server-wide `synchronous_commit` while it runs, so never point it at a shared server.

```bash
dotnet run -c Release --project benchmarks/Headless.Messaging.Benchmarks -- outbox-save
```
