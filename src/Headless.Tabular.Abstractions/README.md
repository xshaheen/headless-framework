# Headless.Tabular.Abstractions

Contracts for Headless tabular import and export (CSV and `.xlsx`).

## Why use this package

Reference this package from domain or application libraries that define `ITabularImportHandler<TRow>`, stream CSV or `.xlsx` files through `ITabularReader` and `ITabularWriter`, or enlist chunk checkpoints through `unit.Tabular` without depending on concrete parser or storage packages.

## Install

```bash
dotnet add package Headless.Tabular.Abstractions
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Tabular Import and Export guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/tabular.md#headlesstabularabstractions)
