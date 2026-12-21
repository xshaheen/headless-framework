# Headless.Tabular.Imports.Abstractions

Contracts for the stateful preview-then-confirm tabular import pipeline and multi-part blob exports:

- `ITabularImportPipeline`, `ITabularImportHandler<TRow>`, `ITabularImportInspector`, `ITabularImportSweeper`
- `ITabularBlobExportService` (multi-part blob exports with repeated headers and optional presigned URLs)
- `IUnitOfWorkTabular` and `unit.Tabular` for atomic chunk checkpoints inside `IUnitOfWork`
- Localized `TabularImportsErrors` (`g:tabular_import_*` in `en`, `ar`, `ar-EG`)

For zero-database CSV and `.xlsx` reading, writing, and workbook templates, reference `Headless.Tabular.Abstractions` and `Headless.Tabular` instead.
