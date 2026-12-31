# Headless.Tabular

Zero-database CSV and `.xlsx` format and workbook layer for Headless:

- Guarded CSV reading and writing (`CsvHelper`) with strict UTF-8/UTF-16 decoding, explicit parse culture, delimiter sniffing, and `CsvInjection.Escape`
- Opt-in source-faithful reading: tolerant CSV quoting, raw CSV record text, and `.xlsx` cell text as Excel shows it
- Guarded `.xlsx` single-sheet and multi-sheet workbook reading behind declared zip-header and actual inflated-byte budget protection
- Zero-dependency streaming `.xlsx` table writer (`ITabularWriter`) and multi-sheet template/styled workbook writer (`IXlsxWorkbookWriter`) over BCL `ZipArchive` + `XmlWriter`
- Register with `services.AddHeadlessTabular(...)` — zero SQL, Blobs, Jobs, Messaging, or UnitOfWork dependencies

For the stateful preview-then-confirm import pipeline and multi-part blob exports, install `Headless.Tabular.Imports` and a storage provider (`Headless.Tabular.Imports.PostgreSql`, `Headless.Tabular.Imports.SqlServer`, or `Headless.Tabular.Imports.InMemory`).
