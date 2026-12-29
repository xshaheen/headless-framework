# Headless.Jobs.Sqlite

Stores jobs in a SQLite file.

## Why use this package

Provides the durable Jobs store for several processes on one host that share a SQLite file, such as an embedded or edge deployment. SQLite locking does not work over a network file system, so every node must run on the host that holds the file. Keyed jobs, idempotent enqueue, and a job's `ClusterMaxConcurrency` are not supported: use the PostgreSQL or SQL Server provider for those.

## Install

```bash
dotnet add package Headless.Jobs.Sqlite
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Jobs storage guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/jobs/storage.md#headlessjobssqlite)
