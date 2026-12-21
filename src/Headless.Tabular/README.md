# Headless.Tabular

Guarded CSV and `.xlsx` format layer, streaming multi-part export, and preview-then-confirm import pipeline runtime.

## Why use this package

Provides `AddHeadlessTabularFormats` (for format-only CSV and `.xlsx` streaming) and `AddHeadlessTabular` (for Blobs-staged preview-then-confirm imports, fenced chunked resume, Jobs and Messaging outbox confirm adapters, expiry sweep, and `ITabularImportInspector`).

## Install

```bash
dotnet add package Headless.Tabular
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Tabular Import and Export guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/tabular.md#headlesstabular)
