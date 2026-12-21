# Headless.Tabular.PostgreSql

PostgreSQL import-run ledger provider for `Headless.Tabular`.

## Why use this package

Persists tabular import runs, fenced row leases, chunk checkpoints, and expiry sweeps in PostgreSQL through a Headless `SchemaContribution`, supporting atomic `unit.Tabular` checkpointing in the same database transaction as domain writes.

## Install

```bash
dotnet add package Headless.Tabular.PostgreSql
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Tabular Import and Export guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/tabular.md#headlesstabularpostgresql)
