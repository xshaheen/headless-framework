# Headless.Jobs.EntityFramework

Entity Framework Core persistence provider for `Headless.Jobs` — durable, distributed, multi-node job storage with database-clock lease authority.

## Why use this package

Provides persistence of time jobs and cron occurrences across restarts and across multiple nodes, using EF Core-mapped tables. Integrates with `Headless.Coordination` for distributed node identity (`cluster/node@incarnation` owner tags), dead-node recovery, and fail-stop on membership loss.

## Install

```bash
dotnet add package Headless.Jobs.EntityFramework
```

For SQL Server, install `Headless.Jobs.EntityFramework.SqlServer` for native claims or `Headless.Sql.SqlServer` for portable claims. The base store and `Headless.Jobs.EntityFramework.PostgreSql` do not install SqlClient.

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Jobs (Background Jobs) guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/jobs/storage.md#headlessjobsentityframework)
