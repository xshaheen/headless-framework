# Headless.Jobs.Sql

The relational job store that the PostgreSQL, SQL Server, and SQLite Jobs providers share.

## Why use this package

You do not install it for its own sake: it comes with a raw-SQL Jobs provider. It holds the one implementation of the job store, so leases, fencing, retries, and workflow gates behave the same on every engine, and each provider package supplies only its dialect and its tables.

## Install

```bash
dotnet add package Headless.Jobs.Sql
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Jobs storage guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/jobs/storage.md#headlessjobssql)
