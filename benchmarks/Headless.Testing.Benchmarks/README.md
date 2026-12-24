# Headless Testing benchmarks

Measures one `DatabaseReset.ResetAsync` on PostgreSQL across all three first-party `PostgreSqlResetStrategy` modes
(`ReplicaDelete`, `DirtyTruncate`, and `OrderedDelete`).

The schema has 150 tables, each with an identity primary key, a secondary index, and a text column; the last 100 each
reference an earlier table. Before every reset the iteration setup writes one row into `DirtyTables` tables (0, 3, 30,
or 150), as a test would, so one iteration is exactly one reset.

```bash
make bench BENCH_AREA=Testing
```

Each benchmark process starts its own container (the image the integration fixtures pin) and creates a throwaway
database in it. To run against a server you already have, set `HEADLESS_BENCH_POSTGRES` to an admin connection
string; the run creates its own database there and drops it afterwards.

On a machine that also has a newer .NET major installed, pin the run to .NET 11 with `DOTNET_ROLL_FORWARD=Major`:
the SDK writes `rollForward: LatestMajor`, and BenchmarkDotNet 0.15.8 fails its validation on a runtime it does not
recognize.

## Results

PostgreSQL 18.7 in a local container, .NET 10 on Arm64, 100-table schema (20 parents, 60 children, 18 leaves, 2 cycle
tables, plus 2 preserved tables), 30 measured iterations per case after 5 warmups:

| Dirty tables | Former Respawn `TRUNCATE ALL` | `ReplicaDelete` (default) | `DirtyTruncate` |
| ---: | ---: | ---: | ---: |
| 0 | 20.7 ms | 1.0 ms | 1.9 ms |
| 3 | 20.8 ms | 1.9 ms | 3.4 ms |
| 30 | 20.0 ms | 2.2 ms | 12.0 ms |
| 100 | 19.4 ms | 2.2 ms | 20.1 ms |

Each iteration is one reset, so BenchmarkDotNet's advice to raise an iteration above 100 ms does not apply.
