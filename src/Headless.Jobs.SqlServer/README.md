# Headless.Jobs.SqlServer

Stores jobs in SQL Server.

## Why use this package

Provides the durable Jobs store on SQL Server. It needs no EF Core `DbContext` or migration, and it works with Native AOT. Claims and leases are decided by the database clock, and a job can be enqueued inside the caller's SQL Server unit-of-work transaction.

## Install

```bash
dotnet add package Headless.Jobs.SqlServer
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Jobs storage guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/jobs/storage.md#headlessjobssqlserver)
