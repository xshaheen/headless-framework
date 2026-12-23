# Headless.EntityFramework.SqlServer

Row-lock queries for Entity Framework Core on SQL Server.

## Why use this package

Locks the rows an EF Core query reads until the transaction ends, without raw SQL. The query keeps its filters, tenant isolation, ordering, and concurrency columns, and a query whose rows cannot be locked throws instead of running unlocked.

## Install

```bash
dotnet add package Headless.EntityFramework.SqlServer
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [ORM guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/orm.md#headlessentityframeworksqlserver)
