# Headless Testing benchmarks

Measures one `DatabaseReset.ResetAsync` on PostgreSQL, under Respawn's own adapter (`DbAdapter.Postgres`, a truncate
of every table) and under `HeadlessDbAdapter.PostgresDirtyTables` (a truncate of the tables holding rows).

The schema has 150 tables, each with an identity primary key, a secondary index, and a text column; the last 100 each
reference an earlier table. Before every reset the iteration setup writes one row into `DirtyTables` tables (0, 3, 30,
or 150), as a test would, so one iteration is exactly one reset.

```bash
make bench BENCH_AREA=Testing
```

Each benchmark process starts its own container (the image the integration fixtures pin) and creates a throwaway
database in it. To run against a server you already have, set `HEADLESS_BENCH_POSTGRES` to an admin connection
string; the run creates its own database there and drops it afterwards.

On a machine that also has a newer .NET major installed, pin the run to .NET 10 with `DOTNET_ROLL_FORWARD=Major`:
the SDK writes `rollForward: LatestMajor`, and BenchmarkDotNet 0.15.8 fails its validation on a runtime it does not
recognize.

## Results

PostgreSQL 18.1 in a local container, .NET 10.0.15 on Arm64, `BENCH_JOB=medium` (2 launches, 15 iterations each):

| Dirty tables | `DbAdapter.Postgres` | `HeadlessDbAdapter.PostgresDirtyTables` |
| ---: | ---: | ---: |
| 0 | 58.1 ms | 2.5 ms |
| 3 | 56.7 ms | 6.5 ms |
| 30 | 54.3 ms | 35.6 ms |
| 150 | 50.6 ms | 50.4 ms |

Each iteration is one reset, so BenchmarkDotNet's advice to raise an iteration above 100 ms does not apply.
