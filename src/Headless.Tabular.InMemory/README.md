# Headless.Tabular.InMemory

In-process import-run ledger provider for `Headless.Tabular`.

## Why use this package

Backs the tabular import pipeline in memory with `RowLeaseRules` and resource-less `IUnitOfWork` enlistment for unit tests and single-instance local development. Not for multi-instance production hosts.

## Install

```bash
dotnet add package Headless.Tabular.InMemory
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Tabular Import and Export guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/tabular.md#headlesstabularinmemory)
