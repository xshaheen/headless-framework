# Headless request benchmarks

Measures what one authenticated API request costs on a real Kestrel host with PostgreSQL and Redis, and which part of
the framework each cost belongs to.

`WholeRequest` authenticates a token, resolves the tenant, checks two permissions and one feature, reads one setting
and one cached value, and saves one entity in a unit of work. Every other row runs one of those parts alone, or a
reference to compare it with: `SaveWithPlainEfCore` is the same save through a `DbContext` that uses nothing from
Headless, and `SaveWithPooledContext` leases the context from a pool instead of creating one per request.

Each row reports three numbers per request:

- **Allocated KB**, for the whole process. The client allocates nothing. The console also prints `own`, which leaves
  out what an authenticated request that does nothing already costs.
- **SQL statements**, counted by PostgreSQL, so the `BEGIN` and `COMMIT` of a transaction are included.
- **Redis commands**, counted by the client.

Those numbers repeat. The time does not on a shared machine, so read it only as a ratio between two runs.

Each row runs with the in-memory, Redis, and hybrid cache. A `Warm` row repeats one request. A `Cold` row gives each
request its own tenant and user, so the caches hold only what every tenant shares.

```bash
make bench BENCH_AREA=Request
make bench BENCH_AREA=Request BENCH_FILTER='*WholeRequest*'
make bench-compare BENCH_AREA=Request BASE=origin/main
```

The run needs Docker: it starts its own Redis, and its own PostgreSQL unless `HEADLESS_BENCH_POSTGRES` holds the
connection string of a server that preloads `pg_stat_statements`. On that server it creates one database and drops it
at the end.

To see where a row allocates, repeat its request for some seconds, and attach a profiler to the process id that the
`READY` line prints:

```bash
dotnet run -c Release --project benchmarks/Headless.Request.Benchmarks -- --load /permissions Redis 60
```
