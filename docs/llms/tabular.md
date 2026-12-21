---
domain: Tabular Import and Export
packages: Tabular.Abstractions, Tabular, Tabular.InMemory, Tabular.PostgreSql, Tabular.SqlServer
---

# Tabular Import and Export

> Guarded CSV and `.xlsx` streaming readers and writers, multi-part blob exports, and a preview-then-confirm import pipeline with fenced chunked resume over Blobs, explicit `IUnitOfWork`, Jobs, and the Messaging outbox.

## Orientation

Use `Headless.Tabular` whenever an application imports or exports CSV or `.xlsx` files.

- For format-only streaming (HTTP export endpoints, report downloads, or one-shot parsing with limits), install `Headless.Tabular` and call `services.AddHeadlessTabularFormats()`.
- For staged preview-then-confirm imports with progress tracking, crash resume, and expiry cleanup, install `Headless.Tabular` plus one ledger provider (`Headless.Tabular.PostgreSql`, `Headless.Tabular.SqlServer`, or `Headless.Tabular.InMemory` for tests) and call `services.AddHeadlessTabular(tabular => ...)`.
- Domain libraries that declare `ITabularImportHandler<TRow>` or call `ITabularReader`, `ITabularWriter`, `ITabularExportService`, `ITabularImportPipeline`, `ITabularImportInspector`, or `unit.Tabular` reference only `Headless.Tabular.Abstractions`.

## Agent Rules

- Pass an explicit `CultureInfo` in `TabularReadOptions.Culture` and `TabularImportStageRequest.Culture`. Never depend on `CultureInfo.CurrentCulture`, because request and background job culture can change how decimals like `1,5` parse. Both options default to `CultureInfo.InvariantCulture`.
- Never guess legacy CSV code pages. Default CSV reading accepts UTF-8 (with or without BOM) and UTF-16 with BOM using strict decoding, refusing invalid bytes with `TabularErrors.Codes.TabularInvalidEncoding` (`g:tabular_invalid_encoding`). Only decode a legacy code page such as Windows-1256 when the caller selects `Encoding` or `CodePage` explicitly (register `CodePagesEncodingProvider` in the host for legacy code pages).
- Reject legacy binary `.xls` uploads. Both readers refuse OLE2 `.xls` files with `g:tabular_unsupported_format`.
- Keep `TabularWriteOptions.FormulaInjection` at its default (`TabularFormulaInjectionPolicy.Escape`) for CSV exports meant for spreadsheets. Do not prefix `'` in `.xlsx` cells: the `.xlsx` writer emits every text cell as `inlineStr` and never writes data into formula elements.
- Enlist chunk checkpoints in the same transaction as your domain writes by calling `await chunk.CommitCheckpointAsync(unit, ct)` (or `await unit.Tabular.RecordChunkCheckpointAsync(checkpoint, ct)`) inside `IUnitOfWorkFactory.RunAsync(...)`. A crash after chunk N then resumes at chunk N + 1 with zero duplicate rows.
- Provision the staging blob container before the first `StageAsync` call (`IBlobContainerManager.EnsureContainerAsync` or IaC), and run `resources provision` before starting the host when using `UsePostgreSql` or `UseSqlServer`.
- Opt into `tabular.UseJobsConfirm()` or `tabular.UseOutboxConfirm()` only for the confirm transport your host wires (`AddHeadlessJobs` or `AddHeadlessMessaging` with a Queue transport).
- Keep `UseInMemory()` out of multi-instance production hosts: its ledger lives in process memory and cannot enlist in a relational `IUnitOfWork`.

## Core Concepts

### Format guards and streaming

- **Per-open limits (`TabularLimitsOptions`).** Every read enforces `MaxBytes` (default 50 MiB), `MaxRows` (default 250,000), `MaxColumns` (default 256), and `MaxRecordLength` (default 1 MiB). For `.xlsx`, `TabularZipLimitsOptions` pre-scans `MaxEntries` (default 1,000), `MaxUncompressedBytes` (default 250 MiB), and `MaxCompressionRatio` (default 100 above 64 KiB) before Sylvan opens the package.
- **CSV.** Wraps CsvHelper with delimiter sniffing (`,;\t|`), Excel `sep=` directive support, strict encoding checks, malformed-row collection with 1-based row numbers, and `CsvInjection.Escape` on write.
- **`.xlsx` reading and writing.** Reads forward-only through Sylvan.Data.Excel behind the zip pre-scan guard. Writes through a zero-dependency streaming writer (`ZipArchive` + `XmlWriter`) that emits `inlineStr` cells, keeps memory flat at 100k+ rows, streams directly to non-seekable HTTP responses, strips XML 1.0 illegal control characters, and supports `TabularSheetOptions.RightToLeft`, frozen header rows, and custom number formats.
- **Multi-part exports (`ITabularExportService`).** Streams directly to an HTTP response stream via `ExportToStreamAsync`, or uploads to `IBlobStorage` via `ExportToBlobsAsync`. Setting `MaxPartBytes` or `MaxRowsPerPart` splits output into numbered parts (`-part-0001`, `-part-0002`, ...) with the header row repeated in every part, SHA-256 metadata, and optional presigned download URLs.

### Preview-then-confirm import pipeline

1. **Stage (`StageAsync`).** Streams the upload through `SizeLimitedReadStream`, computes its SHA-256 digest, uploads it to `IBlobStorage`, and records a `Staged` run with its owner, explicit parse culture, and preview expiry (`ExpiresAt`).
2. **Preview (`PreviewAsync`).** Runs a validate-only pass through your `ITabularImportHandler<TRow>` (`ParseAndValidateAsync` + `ClassifyBatchAsync`), classifying every row into `New`, `Update`, `Skip`, or `Invalid` and collecting errors with `RowNumber`, `Column`, `Code`, `Message`, and `RawValue`. Writes no domain data.
3. **Confirm (`ConfirmAsync`).** Verifies `ExpectedContentSha256` (refusing mismatches with `g:tabular_import_hash_mismatch`), rejects expired previews (`g:tabular_import_expired`) and previews with invalid rows unless `AllowInvalidRows = true` (`g:tabular_import_has_invalid_rows`), and atomically transitions `Previewed -> Confirming`. Repeating `ConfirmAsync` with the same SHA-256 is idempotent (`NewlyConfirmed = false`). Dispatches inline (`Inline`), as a Headless Job (`Job`), or through the Messaging outbox queue (`Outbox`). The overload taking `IUnitOfWork` enlists both the state transition and `unit.Jobs` or `unit.Outbox` dispatch in the caller's transaction.
4. **Chunked execution & crash resume (`ExecuteConfirmAsync`).** Acquires a fenced row lease (`FencedRows`, `LeaseTakeover.Allowed`), streams the staged blob skipping rows `<= LastCommittedRow`, classifies and commits chunks through `CommitChunkAsync`, updates `LastCommittedRow` and outcome counts while renewing the lease atomically in the same statement, and settles the run as `Completed` (or `Failed` on coded `TabularException`).
5. **Expiry sweep (`ITabularImportSweeper`) & inspection (`ITabularImportInspector`).** Marks expired `Staged`/`Previewed` runs as `Expired`, deletes abandoned blobs with retry safety on transient blob-delete failures, and exposes lock-free tenant-scoped `GetAsync`, `ListAsync`, and `GetCountsAsync` reads.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| `Headless.Tabular.PostgreSql` | Application data lives in PostgreSQL | Not on PostgreSQL | Requires `resources provision` before start |
| `Headless.Tabular.SqlServer` | Application data lives in SQL Server | Not on SQL Server | Requires `resources provision` before start |
| `Headless.Tabular.InMemory` | Unit tests or single-node local development | Multiple instances or relational `unit.Tabular` | Ledger resets on restart; cannot join relational transactions |

---

## Headless.Tabular.Abstractions

Contracts for format streaming (`ITabularReader`, `ITabularWriter`, `ITabularExportService`, `TabularCellValue`, `TabularRow`, `TabularRowError`), the import pipeline (`ITabularImportHandler<TRow>`, `ITabularImportPipeline`, `ITabularImportInspector`, `ITabularImportSweeper`), enlisted checkpointing (`unit.Tabular`), `TabularException`, and localized `TabularErrors` (`en`, `ar`, `ar-EG`).

Reference it alone in domain libraries; it has no registration entry point or options.

---

## Headless.Tabular

Format-layer runtime, streaming `.xlsx` writer, multi-part blob export, preview-then-confirm import pipeline, Jobs and Messaging outbox confirm adapters, and shared relational ledger logic.

### Setup

```bash
dotnet add package Headless.Tabular
```

Format-only setup (no database ledger required):

```csharp
using Headless.Tabular;

builder.Services.AddHeadlessTabularFormats(options =>
{
    options.Limits.MaxBytes = 25 * 1024 * 1024;
    options.Limits.MaxRows = 100_000;
});
```

Full import pipeline setup with PostgreSQL and Jobs confirmation:

```csharp
using Headless.Tabular;

builder.Services.AddHeadlessTabular(tabular =>
{
    tabular.UsePostgreSql();
    tabular.UseJobsConfirm();
    tabular.Configure(options =>
    {
        options.StagingContainer = "tabular-imports";
        options.ChunkSize = 500;
        options.DefaultConfirmMode = TabularConfirmMode.Job;
    });
    tabular.AddImportHandler<ProductImportHandler, ProductImportRow>("catalog.products");
});
```

**Verify:** invalid options fail host startup with `OptionsValidationException`. Calling `AddHeadlessTabular` without a storage provider or with two storage providers throws `InvalidOperationException`. In a test, stage, preview, and confirm a CSV and assert `Completed` with expected `CommittedNewCount`.

### Configuration

`TabularOptions` defaults:

| Option | Default | Effect |
| --- | --- | --- |
| `Limits.MaxBytes` | 50 MiB | Maximum upload / open stream size in bytes |
| `Limits.MaxRows` | 250,000 | Maximum data rows per open |
| `Limits.MaxColumns` | 256 | Maximum columns per open |
| `Limits.MaxRecordLength` | 1,048,576 | Maximum character length per record/row |
| `Limits.Zip.MaxEntries` | 1,000 | Maximum zip entries in `.xlsx` |
| `Limits.Zip.MaxUncompressedBytes` | 250 MiB | Maximum declared uncompressed bytes in `.xlsx` |
| `Limits.Zip.MaxCompressionRatio` | 100.0 | Maximum uncompressed/compressed ratio above `RatioThresholdBytes` (64 KiB) |
| `StagingContainer` | `"tabular-imports"` | Blob container holding staged uploads |
| `StagingPrefix` | `"staged"` | Key prefix inside `StagingContainer` |
| `DefaultPreviewTtl` | 24 hours | Lifetime before an unconfirmed preview expires |
| `MaxPreviewTtl` | 7 days | Upper bound for per-request `PreviewTtl` |
| `ChunkSize` | 500 | Rows classified and committed per chunk |
| `DefaultMaxPreviewErrors` | 1,000 | Maximum errors returned by `PreviewAsync` |
| `ConfirmLeaseDuration` | 5 minutes | Fenced lease duration renewed on every chunk checkpoint |
| `DefaultConfirmMode` | `Inline` | Default mode when `ConfirmAsync` omits `Mode` |
| `SweepInterval` | 15 minutes | In-process sweep cadence (ignored when `UseJobsConfirm()` is enabled; set `null` to disable) |
| `SweepBatchSize` | 100 | Maximum expired runs processed per sweep pass |
| `BlobStoreName` | `null` | Optional named `IBlobStorage` key |
| `DeleteStagedBlobOnComplete` | `false` | Deletes the staged blob once confirmation completes |

### Design and runtime behavior

- `AddHeadlessTabular` registers `ITabularReader`, `ITabularWriter`, `ITabularExportService`, `ITabularImportPipeline`, `ITabularImportInspector`, `ITabularImportSweeper`, and the `unit.Tabular` feature as singletons.
- `UseJobsConfirm()` contributes `tabular.import-confirm` and the recurring `tabular.import-sweep` (`0 */15 * * * *`) jobs through `ConfigureJobs`, and suppresses the in-process `TabularImportSweepService` timer to avoid duplicate sweeps.
- `UseOutboxConfirm()` contributes the `tabular.import-confirm` queue consumer and message contract through `ConfigureMessaging`.
- Error codes live in `TabularErrors.Codes` (`g:tabular_*`) with localized descriptions in `en`, `ar`, and `ar-EG`.
- A dedicated dashboard SPA is not shipped in this package family; confirm jobs and outbox messages already appear in the Jobs and Messaging dashboards, and `ITabularImportInspector` exposes run status and progress counts for custom UIs or a future dashboard module.

---

## Headless.Tabular.InMemory

In-process import-run ledger provider using `RowLeaseRules`.

### Setup

```bash
dotnet add package Headless.Tabular.InMemory
```

```csharp
builder.Services.AddHeadlessTabular(tabular =>
{
    tabular.UseInMemory();
    tabular.AddImportHandler<ProductImportHandler, ProductImportRow>("catalog.products");
});
```

**Verify:** runs stage, preview, confirm, and sweep in process memory using the registered `TimeProvider`. Enlisting `unit.Tabular` on a relational `IUnitOfWork` throws `InvalidOperationException`.

---

## Headless.Tabular.PostgreSql

PostgreSQL import-run ledger provider backed by `tabular_import_runs` and `tabular_import_run_generations`.

### Setup

```bash
dotnet add package Headless.Tabular.PostgreSql
```

```csharp
builder.Services.AddPostgreSqlSql(connectionString);
builder.Services.AddHeadlessTabular(tabular =>
{
    tabular.UsePostgreSql();
    tabular.AddImportHandler<ProductImportHandler, ProductImportRow>("catalog.products");
});
```

`UsePostgreSql` also accepts a connection string, `IConfiguration`, `Action<PostgreSqlTabularOptions>`, or `Action<PostgreSqlTabularOptions, IServiceProvider>`. Override the schema with `tabular.ConfigureStorage(s => s.Schema = "custom")`.

**Verify:** run `resources provision` (or `SchemaRunner.ApplyAsync` in tests), then assert `tabular_import_runs` exists and an enlisted `unit.Tabular.RecordChunkCheckpointAsync` commits and rolls back with the `NpgsqlConnection` transaction.

---

## Headless.Tabular.SqlServer

SQL Server import-run ledger provider backed by `TabularImportRuns` and `TabularImportRunGenerations`.

### Setup

```bash
dotnet add package Headless.Tabular.SqlServer
```

```csharp
builder.Services.AddSqlServerSql(connectionString);
builder.Services.AddHeadlessTabular(tabular =>
{
    tabular.UseSqlServer();
    tabular.AddImportHandler<ProductImportHandler, ProductImportRow>("catalog.products");
});
```

`UseSqlServer` also accepts a connection string, `IConfiguration`, `Action<SqlServerTabularOptions>`, or `Action<SqlServerTabularOptions, IServiceProvider>`.

**Verify:** run `resources provision` (or `SchemaRunner.ApplyAsync` in tests), then assert `TabularImportRuns` exists and an enlisted `unit.Tabular.RecordChunkCheckpointAsync` commits and rolls back with the `SqlConnection` transaction under both RCSI off and RCSI on.
