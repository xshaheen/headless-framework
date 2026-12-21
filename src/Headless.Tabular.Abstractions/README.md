# Headless.Tabular.Abstractions

Zero-database contracts for Headless CSV and `.xlsx` reading, writing, multi-sheet workbooks, and template generation:

- `ITabularReader`, `ITabularWriter`, `ITabularExportService`
- `ITabularWorkbookReader`, `ITabularWorkbookSession` (multi-sheet `.xlsx` reading with exact 1-based Excel row numbers)
- `IXlsxWorkbookWriter` and workbook/template models (visibility, defined names, dropdown validations, merged cells, declarative styles, opt-in formula cells)
- `TabularCellValue`, `TabularRow`, `TabularLimitsOptions`, `TabularException`, and localized `TabularErrors` (`en`, `ar`, `ar-EG`)

For stateful preview-then-confirm imports and multi-part blob exports, see `Headless.Tabular.Imports.Abstractions`.
