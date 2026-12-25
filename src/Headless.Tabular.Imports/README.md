# Headless.Tabular.Imports

Stateful preview-then-confirm tabular import pipeline and multi-part blob export runtime for Headless:

- Stages uploads in `IBlobStorage` with SHA-256 verification and preview expiry
- Validates previews into `New`, `Update`, `Skip`, and `Invalid` outcomes with row, column, and code errors, and cell values only on request
- Confirms idempotently inline, via Headless Jobs (`UseJobsConfirm`), or via the Messaging outbox (`UseOutboxConfirm`)
- Commits chunk checkpoints and progress counts atomically inside `IUnitOfWork` (`unit.Tabular`)
- Lists every row an import skipped or refused, with a stable code (`ITabularImportInspector.ListRowResultsAsync`)
- Pair with a ledger provider: `Headless.Tabular.Imports.PostgreSql`, `Headless.Tabular.Imports.SqlServer`, or `Headless.Tabular.Imports.InMemory`

For zero-database CSV and `.xlsx` reading, writing, and multi-sheet workbook templates, install `Headless.Tabular` alone and call `AddHeadlessTabular()`.
