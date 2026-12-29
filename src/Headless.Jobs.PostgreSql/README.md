# Headless.Jobs.PostgreSql

Stores jobs in PostgreSQL.

## Why use this package

Provides the durable Jobs store on PostgreSQL. It needs no EF Core `DbContext` or migration, and it works with Native AOT. Claims and leases are decided by the database clock, and a job can be enqueued inside the caller's PostgreSQL unit-of-work transaction. It can share an `NpgsqlDataSource` with the application.

## Install

```bash
dotnet add package Headless.Jobs.PostgreSql
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Jobs storage guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/jobs/storage.md#headlessjobspostgresql)
