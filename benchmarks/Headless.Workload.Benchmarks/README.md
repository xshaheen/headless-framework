# Headless workload benchmarks

Measures what one whole operation costs on PostgreSQL and SQL Server, from the caller's first call to the end of the
handler, on tables that already hold finished rows:

- `Save`: one entity saved in a unit of work.
- `Message`: the same save, so it includes that cost, plus a message published in the unit, relayed, consumed through the transactional inbox, and
  marked finished on both sides. The transport is in memory, so the figures are the storage's.
- `Job`: a one-off job enqueued on its own, claimed, run, and marked finished.
- `JobInUnit`: the same save, so it includes that cost, plus a job enqueued in the unit, claimed after the commit, run,
  and marked finished. One worker per host claims after the commits of every caller, so compare several
  `--concurrency` values: a single caller never shows how they share it.

```bash
make bench BENCH_AREA=Workload
make bench BENCH_AREA=Workload BENCH_FILTER='*Job(*PostgreSql*'
make bench-compare BENCH_AREA=Workload BENCH_FILTER='*PostgreSql*' BASE=origin/main
```

The `short` job runs 300 operations of each scenario and any other job 3,000, one at a time, on 200,000 finished rows
per table.

## Read the figures

- **Allocated, Statements, and Page reads** count work, not time, so the load on the machine hardly moves them. Compare
  these first. Page reads are the pages the server touched, in its cache or not. Between runs of the same code,
  allocations and statements stay within about 3% and page reads within about 8%, so repeat a run before you trust a
  smaller difference.
- **Server ms, p50, p99, and Ops/s** move with whatever else the machine does. Compare them only between runs taken
  alone, one after the other.
- Compare an engine with itself. PostgreSQL counts `BEGIN`, `COMMIT`, savepoints, and the pool's session reset as
  statements, and SQL Server does not, so its count is lower for the same work.
- The run also prints each statement with its calls and page reads per operation, which shows where a total comes from.

On an ARM64 host SQL Server runs under x86_64 emulation, so read its times relative to each other, not as absolute
rates.

## Price a change before writing it

Run the project directly to reach its own options: `--operations`, `--history` (finished rows per table),
`--concurrency` (callers at once, and messages the consumer handles at once, up to 255), and `--setup-sql`. The last
one runs SQL after the history load, so it prices a dropped or added index in one run:

```bash
dotnet run -c Release --project benchmarks/Headless.Workload.Benchmarks -- \
  --filter '*Job(*PostgreSql*' --setup-sql 'DROP INDEX headless.ix_time_jobs_correlation_id'
```

Each engine starts its own container (the images the integration fixtures pin) and creates a throwaway database in it.
To run against a server you already have, set `HEADLESS_BENCH_POSTGRES` or `HEADLESS_BENCH_SQLSERVER` to an admin
connection string; the run creates its own database there and drops it afterwards. That PostgreSQL server must preload
`pg_stat_statements`, and nothing else should use either server during the run.
