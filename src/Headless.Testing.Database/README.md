# Headless.Testing.Database

Fast first-party database resetter for PostgreSQL, SQL Server, and SQLite integration tests.

## Why use this package

Resets only the tables a test actually wrote while preserving migration history, Headless schema history, framework host-state tables, and caller-specified reference tables. Runs natively against any `DbConnection` with full `CancellationToken` support, logical schema and prefix isolation, and zero database-driver or ASP.NET Core dependencies.

## Install

```bash
dotnet add package Headless.Testing.Database
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Testing guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/testing.md#headlesstestingdatabase)
