---
domain: Tabular Import and Export
packages: Tabular.Abstractions, Tabular, Tabular.Imports.Abstractions, Tabular.Imports, Tabular.Imports.Sql, Tabular.Imports.InMemory, Tabular.Imports.PostgreSql, Tabular.Imports.SqlServer
---

# Tabular Import and Export

> Zero-database CSV and `.xlsx` streaming readers, multi-sheet workbook reader, template/styled `.xlsx` workbook writer, inflated-byte zip-bomb protection, plus an optional stateful preview-then-confirm import pipeline (`Headless.Tabular.Imports`) with fenced chunked resume over Blobs, explicit `IUnitOfWork`, Jobs, and the Messaging outbox.

## Orientation

The tabular packages split cleanly into two independent layers:

- **Zero-database format & workbook layer (`Headless.Tabular` + `Headless.Tabular.Abstractions`):** Install `Headless.Tabular` and call `services.AddHeadlessTabular()`. Zero dependencies on SQL, Fencing, Blobs, UnitOfWork, Jobs, or Messaging. Covers guarded CSV and `.xlsx` streaming (`ITabularReader`, `ITabularWriter`, `ITabularExportService`), multi-sheet `.xlsx` workbook reading (`ITabularWorkbookReader`), and multi-sheet `.xlsx` templates / error-annotated report workbooks (`IXlsxWorkbookWriter`).
- **Stateful preview-then-confirm import pipeline (`Headless.Tabular.Imports` + one provider):** Install `Headless.Tabular.Imports.PostgreSql`, `Headless.Tabular.Imports.SqlServer`, or `Headless.Tabular.Imports.InMemory` (for tests) and call `services.AddHeadlessTabularImports(tabular => ...)`. Adds `IBlobStorage` upload staging, validate-only previews, multi-part blob exports (`ITabularBlobExportService`), atomic chunk checkpointing (`unit.Tabular`), crash resume, expiry sweeps, and Jobs/Outbox confirm adapters.
- Domain libraries that only read/write spreadsheets reference `Headless.Tabular.Abstractions`; domain libraries that declare `ITabularImportHandler<TRow>` or call `ITabularImportPipeline`, `ITabularImportInspector`, `ITabularBlobExportService`, or `unit.Tabular` reference `Headless.Tabular.Imports.Abstractions`.

## Agent Rules

- Pass an explicit `CultureInfo` in `TabularReadOptions.Culture` and `TabularImportStageRequest.Culture`. Never depend on `CultureInfo.CurrentCulture`, because request and background job culture can change how decimals like `1,5` parse. Both options default to `CultureInfo.InvariantCulture`.
- Never guess legacy CSV code pages. Default CSV reading accepts UTF-8 (with or without BOM) and UTF-16 with BOM using strict decoding, refusing invalid bytes with `TabularErrors.Codes.TabularInvalidEncoding` (`g:tabular_invalid_encoding`). Only decode a legacy code page such as Windows-1256 when the caller selects `Encoding` or `CodePage` explicitly (register `CodePagesEncodingProvider` in the host for legacy code pages).
- Reject legacy binary `.xls` uploads. Both readers refuse OLE2 `.xls` files with `g:tabular_unsupported_format`.
- Keep `TabularWriteOptions.FormulaInjection` at its default (`TabularFormulaInjectionPolicy.Escape`) for CSV exports meant for spreadsheets. Do not prefix `'` in `.xlsx` cells: plain `TabularCellValue.FromText(...)` cells are emitted as `inlineStr` and never write `<f>` elements; only explicit opt-in `TabularCellValue.Formula(...)` emits `<f>` for calculated template columns.
- Use `ITabularWorkbookReader` when reading multiple worksheets from the same `.xlsx` (for example, a hidden `_meta` sheet followed by a main data sheet) so the zip archive is validated and opened once. Set `TabularReadOptions.HeaderRowIndex` and `StartRow` for templates with grouped banner rows; `.xlsx` `TabularRow.RowNumber` always reports the actual 1-based Excel row number (matching what users see in Excel even when blank rows are skipped).
- Enlist chunk checkpoints in the same transaction as your domain writes by calling `await chunk.CommitCheckpointAsync(unit, ct)` (or `await unit.Tabular.RecordChunkCheckpointAsync(chunk.Checkpoint, ct)`) inside `IUnitOfWorkFactory.RunAsync(...)`. A crash after chunk N then resumes at chunk N + 1 with zero duplicate rows.
- Report a row your commit refused or skipped with `chunk.Report(row.RowNumber, TabularRowOutcome.Invalid, "product:duplicate_sku")` (or pass the optional `column` overload `chunk.Report(row.RowNumber, TabularRowOutcome.Invalid, "product:duplicate_sku", "sku")`, callable multiple times per row for the same `Skip`/`Invalid` outcome) before you commit the checkpoint. Do not throw for one bad row: an exception stops the import at that chunk. Pass a stable code, never a value from the file, because the code is stored. `Report` throws `InvalidOperationException` once the checkpoint is recorded.
- Call `chunk.ClearReports()` first inside a `RunAsync` block that can replay. Reports live on the chunk, so without it a replay keeps the reports of the failed attempt, and `Report` throws.
- Leave `TabularImportPreviewRequest.IncludeCellValues` and `TabularReadOptions.IncludeCellValues` off unless the caller may read the file. They return raw cell text, whole malformed records, and match keys, which can hold personal data.
- Let a `TabularException` escape an HTTP handler. It carries an `Error`, so the API exception handler answers it: 400 for a file the caller has to fix (an unsupported format, a size limit, a missing sheet), 404 for an unknown import id, and 409 for an import whose state refuses the call. An import type no handler is registered for answers 400 when the request names it. When a stored run names it, the host is misconfigured and the call throws `InvalidOperationException`.
- Do not put cell values in `TabularRowError.Message`, `TabularRowError.Code`, or a handler's exception message. The framework returns the first two as they are and logs the exception. It also stores the message of a `TabularException` in `TabularImportRun.FailureMessage`.
- Provision the staging blob container before the first `StageAsync` call (`IBlobContainerManager.EnsureContainerAsync` or IaC), and run `resources provision` before starting the host when using `UsePostgreSql` or `UseSqlServer`.
- Opt into `tabular.UseJobsConfirm()` or `tabular.UseOutboxConfirm()` only for the confirm transport your host wires (`AddHeadlessJobs` or `AddHeadlessMessaging` with a Queue transport). A host that calls `UseOutboxConfirm()` and never `AddHeadlessMessaging` fails to start.
- Keep `UseInMemory()` out of multi-instance production hosts: its ledger lives in process memory and cannot enlist in a relational `IUnitOfWork`.

## Core Concepts

### Zero-DB format and workbook layer (`Headless.Tabular`)

- **Per-open limits (`TabularLimitsOptions`).** Every read enforces `MaxBytes` (default 50 MiB), `MaxRows` (default 250,000), `MaxColumns` (default 256), and `MaxRecordLength` (default 1 MiB). `MaxFieldLength` (off by default) also limits one CSV field. Per-open overrides passed through `TabularReadOptions.Limits` are validated against the same rules as `TabularOptions.Limits` and throw `ArgumentException` when invalid. For `.xlsx`, `TabularZipGuard` caps the bytes read while loading the central directory (`MaxCentralDirectoryBytes`, default 4 MiB, `g:tabular_zip_central_directory_limit_exceeded`), then validates `MaxEntries` (default 1,000), declared uncompressed size, and compression ratio, refuses with `g:tabular_invalid_archive` any entry whose declared compressed size is negative or larger than the archive as well as any archive whose entries together claim more compressed bytes than the file holds, and streams every entry through an actual inflated-byte budget stream so forged zip headers cannot bypass decompression caps.
- **CSV (`ITabularReader` / `ITabularWriter`).** Reads and writes with delimiter sniffing (`,;\t|`), Excel `sep=` directive support, strict encoding checks, malformed-row collection, and `CsvInjection.Escape` on write. An explicit `Delimiter` (on read, write, or `StageAsync`) must be a single character other than `\r`, `\n`, or `"`; anything else throws `ArgumentException`. `QuoteMode` (on `TabularReadOptions` and `TabularImportStageRequest`) defaults to `TabularQuoteMode.Strict` (RFC 4180: malformed records, including stray quotes inside unquoted fields, are skipped and reported as `g:tabular_malformed_record`). Set `TabularQuoteMode.Lenient` to keep stray unescaped quotes inside unquoted fields (such as `Apt 5"` or `12" pipe`) as literal text while preserving RFC 4180 quoted-field parsing; records with text after a closing quote or an unterminated quoted field are still reported as `g:tabular_malformed_record`. Set `TabularQuoteMode.Tolerant` when no record may be lost to its quoting (see [Read a file exactly as its author wrote it](#read-a-file-exactly-as-its-author-wrote-it)). `DateOnly`, `DateTime`, and `DateTimeOffset` cells are written as ISO 8601 in the Gregorian calendar, whatever `TabularWriteOptions.Culture` is.
- **CSV header and first row.** `HeaderRowIndex`, `StartRow`, and `SkipEmptyRows` apply to CSV too, and count the rows of the file (an Excel `sep=` directive line is not counted as a row). The header is the first non-blank record at or after `HeaderRowIndex`. Rows above it are skipped, malformed ones without a report. A malformed header fails `OpenAsync` with `g:tabular_malformed_record`, because skipping it would make the first data row the header. Rows between the header and `StartRow` are skipped as well: they keep their numbers, but do not appear in `ITabularRowReader.Errors` or count toward `MaxRows`. From `StartRow` on, a malformed record is skipped, listed in `Errors`, and counted toward `MaxRows`. With `SkipEmptyRows = true` (default), blank lines and separator-only padding rows whose parsed fields are all empty (or whitespace when `TrimWhitespace = true`, such as trailing `,,,,` lines exported from Excel/Calc) are skipped without counting toward `MaxRows` while preserving 1-based physical `RowNumber` for subsequent rows; with `SkipEmptyRows = false`, they are yielded as empty rows and count toward `MaxRows`.
- **CSV row numbers.** `RowNumber` reports the 1-based physical file row number, matching `.xlsx` worksheet row numbers: with a header on row 1, the first data row is `2` (and `1` when `HasHeaderRow = false`). It counts headers, skipped pre-start rows, blank lines (with `TrimWhitespace`, a line of only spaces is blank too), and malformed records in one sequence. An Excel `sep=` directive line is not counted as a row, and a quoted field that spans lines is still one row.
- **Single-sheet & multi-sheet `.xlsx` reading (`ITabularReader` / `ITabularWorkbookReader`).** Reads forward-only behind the zip limits. `ITabularWorkbookReader.OpenAsync` opens the archive once, exposes `WorksheetNames` (with OOXML `ST_Xstring` `_xHHHH_` escapes decoded for `WorksheetNames`, `OpenWorksheetAsync`, and `TabularReadOptions.SheetName`), supports `HeaderRowIndex`, `StartRow`, and `SkipEmptyRows`, and reports actual 1-based Excel row numbers (`RowNumber`). Malformed workbook or worksheet XML fails with `g:tabular_invalid_archive`, opening a workbook with no worksheets through `ITabularReader` fails with `g:tabular_sheet_not_found`, and `MaxRecordLength` is checked on raw cell text (including the header row) before `TrimWhitespace` trims spaces.
- **`.xlsx` date cells.** Excel stores a date as a number, and only the cell's number format marks it as a date. A cell whose format shows a day, month, or year (the first section of a multi-section format decides) reads as ISO 8601 text in the Gregorian calendar whatever `TabularReadOptions.Culture` is: `yyyy-MM-dd` for a whole day, the round-trip `O` form when it has a time of day. A workbook saved with the 1904 date system (`date1904="1"` or `"true"`) is read in that system. Parse these values with `CultureInfo.InvariantCulture`, not the file's culture. Three cases stay plain numbers: a format that shows only a time or a duration (`h:mm`, `[h]:mm`), a locale-specific built-in date format (ids 27–36 and 50–58), and a serial that names no date, such as a negative one, or `0` or `60` in the 1900 date system.
- **`.xlsx` formula errors.** A cell holding a formula error such as `#N/A` or `#DIV/0!` reads as `null` in `TabularRow.Values` (or as its error text with `IncludeErrorText`), and `ITabularRowReader.Errors` gets one entry per cell: `RowNumber`, the column header (`null` when that column has none), `Code` = `g:tabular_formula_error`, and a localized `Message`. With `IncludeCellValues`, `RawValue` is the error token (`#NULL!`, `#DIV/0!`, `#VALUE!`, `#REF!`, `#NAME?`, `#NUM!`, or `#N/A`); a newer error such as `#SPILL!` leaves it `null`. Check `Errors` while you read, or a required-field check reports the cell as blank. To bound memory, once `Errors` holds 100,000 formula errors each later row lists only its first error cell: its other error cells still read `null` with no entry, so treat the whole row as bad. Every row with an error cell keeps at least one entry, so `Headless.Tabular.Imports` still marks it `Invalid`. Past that point an import counts entries, not cells: the preview error count is lower than the number of bad cells whatever `MaxErrors` is, and a request with `MaxErrors` above 100,000 does not list the omitted cells even when the preview does not report the list as truncated. The row is returned even with `SkipEmptyRows`, a header cell that holds an error reads as an empty header, and the typed text `#N/A` stays an ordinary value.
- **Flat streaming `.xlsx` writing (`ITabularWriter` / `ITabularExportService`).** Zero-dependency streaming writer (`ZipArchive` + `XmlWriter`) emitting `inlineStr` cells with flat memory at 100k+ rows, async-only non-seekable HTTP stream support (no synchronous writes on archive finalization), RTL (`rightToLeft="1"`), frozen headers, custom number formats, XML 1.0 control-character stripping, OOXML `ST_Xstring` escaping for literal `_xHHHH_` sequences (including worksheet names), Excel grid bounds (1,048,576 rows and 16,384 columns), column widths from 0.01 to 255, and Excel worksheet-name validation (1–31 characters, no `: \ / ? * [ ]`, control/illegal XML characters, leading/trailing `'`, or reserved `History`). Dates before `1900-01-01` (UTC for `DateTimeOffset`) are written as ISO 8601 inline strings instead of Excel 1900-epoch serial numbers, matching how Excel stores pre-1900 dates without failing the export.
- **Multi-sheet `.xlsx` workbook and template writing (`IXlsxWorkbookWriter`).** Zero-dependency streaming writer supporting multiple worksheets (`Visible`, `Hidden`, `VeryHidden`, requiring at least one `Visible` worksheet and setting `bookViews/workbookView/@activeTab` when leading sheets are hidden), workbook `definedNames`, `<dataValidations type="list">` dropdowns, `<mergeCells>` banners (a range of one cell is left out, so a banner also works over a single column), deduplicated declarative `XlsxCellStyle` styles (bold/colored fonts, solid fills for header bands and error/valid row highlighting, text wrapping, thin borders; empty/whitespace `NumberFormat` falls back to style, column, or type defaults), auto-estimated column widths (ignoring Unicode combining marks such as Arabic harakat), auto-estimated wrapped row heights, ISO 8601 inline text for dates before `1900-01-01`, and explicit opt-in `TabularCellValue.Formula(...)` cells. All metadata known up front (worksheet names, visibility, Excel row/column and freeze-pane limits, non-overlapping merged ranges, defined-name identifiers/uniqueness/formulas, data-validation `Sqref`/`Formula1`, column widths from 0.01 to 255 with `MinWidth <= MaxWidth`, row heights from 0.01 to 409 points, font sizes from 1 to 409 points, and in-memory rows and styles) is validated before writing the first byte so a refused workbook leaves the destination untouched. A defined name starts with a letter, `_`, or `\`, continues with letters, digits, `_`, `.`, `\`, or `?`, and cannot read as a cell reference such as `Q4` or `R1C1`. `Sqref` is stored as plain cell ranges: a `$` before a column or a row is dropped, one anywhere else is refused, and `A:A` or `1:3` becomes the cells it spans.
- **Repeatable `.xlsx` bytes.** Both `.xlsx` writers stamp every zip entry with 1980-01-01 00:00 instead of the current time, so writing the same content with the same options gives the same bytes. You can hash, cache, compare, or sign an export by its bytes. The bytes can still differ between operating systems, between package or .NET runtime versions, and between a seekable and a non-seekable destination, so compare only exports written the same way in the same environment.

### Read a file exactly as its author wrote it

The defaults suit typed imports: a malformed CSV record is skipped and reported, and an `.xlsx` number reads as its stored binary value. Change them when you show, compare, or archive what the file says. Every option below is on `TabularReadOptions` and off by default.

```csharp
await using var reader = await tabularReader.OpenAsync(
    stream,
    TabularFormat.Csv,
    new TabularReadOptions
    {
        QuoteMode = TabularQuoteMode.Tolerant,
        IncludeRawRecords = true,
        SkipEmptyRows = false,
    },
    cancellationToken
);

await foreach (var row in reader.ReadRowsAsync(cancellationToken))
{
    var source = row.RawRecord!;
    var record = source.Text[source.RecordStart..]; // With its quotes and line ending.
}
```

**CSV**

- `TabularQuoteMode.Tolerant` gives the same fields as Python's `csv` module with `strict=False`. `A,"12"x` reads as `A` and `12x`, and `B,"open` at the end of the file reads as `B` and `open`. It never reports `g:tabular_malformed_record`. A quote that is never closed takes the rest of the file into one field, so such a file can fail with `g:tabular_record_length_exceeded`. Set `Limits.MaxFieldLength` to stop it early. Prefer `Strict` when a wrong quote must stop a row from being imported.
- For untrusted files, `Tolerant` checks `MaxColumns`, `MaxRecordLength`, and `MaxFieldLength` while it reads a record, so a file over a limit fails after a few buffers, not after the whole record is in memory. Set `Limits.MaxFieldLength` to refuse one runaway field and still accept a row of many long fields, which a low `MaxRecordLength` would refuse. It counts the characters of the field's value: enclosing quotes do not count, and a doubled quote counts as one. Whitespace around the value counts even when `TrimWhitespace` removes it. It also applies to rows above the header and before `StartRow`; `MaxColumns` does not.
- A failed `Tolerant` read cannot continue: reading again throws the same exception.
- In `Tolerant`, `g:tabular_invalid_encoding` carries the `RowNumber` of the record that holds the invalid byte, and you get every row before it first. `OpenAsync` reads up to the header, or up to the first returned row of a file without a header, so it throws the exception when the byte is in or above that record. In the other modes the error has no row number and can come before rows that are valid.
- `IncludeRawRecords` needs `Tolerant`; with another mode `OpenAsync` throws `ArgumentException`, because those modes drop records. It keeps the decoded text of the header (`reader.CsvSource.HeaderRecord`) and of each row (`row.RawRecord`), line ending included. `FieldEnds` holds the index in `Text` just after each field.
- To rebuild the decoded file, join `HeaderRecord.Text`, every `RawRecord.Text` in order, and `CsvSource.TrailingText`. Text the reader skipped (a `sep=` line, rows above the header, blank lines with `SkipEmptyRows`) is at the start of the next record's `Text`, before `RecordStart`. Text skipped after the last row is in `TrailingText`, which stays `null` until you have read every row.
- `reader.CsvSource` also reports `Encoding`, `HasByteOrderMark`, and `Delimiter`, in every quote mode. It is `null` for `.xlsx`.

**`.xlsx`**

| Option | Stored cell | Off | On |
| --- | --- | --- | --- |
| `FormatNumbers` | `0.30000000000000004` | `0.30000000000000004` | `0.3` (15 significant digits) |
| `FormatNumbers` | `12345678901234567890` | `1.2345678901234567E+19` | `12345678901234567890` |
| `FormatNumbers` | `123` with the format `00000` | `123` | `00123` |
| `UppercaseBooleans` | boolean `1` | `true` | `TRUE` |
| `IncludeErrorText` | error `#N/A` | `null` | `#N/A`, still listed in `Errors` |

- `FormatNumbers` applies no other number format: `0.00`, `#,##0`, currency, and percent cells keep their plain digits. The decimal separator follows `Culture`.
- With `SkipEmptyRows = false`, `row.IsStored` and `row.FieldCount` tell empty `.xlsx` rows apart. A row number the sheet does not hold has `IsStored = false`. A stored row with no cells has `FieldCount = 0`. A row of empty cells has a `FieldCount` above 0. `FieldCount` is the position of the row's last stored cell, while `Values` is padded to the header width. In CSV, `FieldCount` is the number of fields in the record, and 0 for a blank line.
- Empty rows stored after the last value are left out unless `IncludeTrailingEmptyRows` is on, because a sheet formatted far below its data can hold many, and each one counts toward `MaxRows`.
- Set `Limits.MaxRetainedBytes` when you read untrusted workbooks in a small process. The other limits bound the file, but one shared-string table inside them can still take several times `MaxBytes` in memory.

**Verify:** read a file with `IncludeRawRecords` and assert that the joined text equals the decoded input.

### Preview-then-confirm import pipeline (`Headless.Tabular.Imports`)

1. **Stage (`StageAsync`).** Validates `ImportType`, `ImportId`, `OwnerId`, `FileName` (<= 256 UTF-16 characters, no NUL or unpaired surrogates), and `Culture` (non-null, name <= 64 characters) before reading or uploading bytes, streams the upload through `SizeLimitedReadStream`, computes its SHA-256 digest, records the `Staged` ledger row with its owner, explicit parse culture, and preview expiry (`ExpiresAt`), and uploads the bytes to `IBlobStorage`. On upload failure, it deletes any uploaded bytes and removes the staged row so the same `ImportId` can be retried (or cancels the row for the sweeper if blob deletion fails); if the run was cancelled or expired mid-upload, the uploaded blob is deleted before failing.
2. **Preview (`PreviewAsync`).** Runs `ValidateHeadersAsync(headers, ct)` on your `ITabularImportHandler<TRow>` before reading data rows (including for 0-row files; returning a non-null `Error` throws `TabularException` without marking the run `Previewed`), then runs a validate-only pass (`ParseAndValidateAsync` + `ClassifyBatchAsync`), classifying every row into `New`, `Update`, `Skip`, or `Invalid` and collecting errors with `RowNumber`, `Column`, `Code`, and `Message`. Preview-stage `Skip` and `Invalid` row results (preserving every issue's `Column`, `Code`, and `IssueIndex`, never cell values) are persisted so `ITabularImportInspector.ListRowResultsAsync` serves `Previewed` and `Confirming` runs too. A row the reader reports an error for, such as an `.xlsx` formula error cell, is `Invalid` once however many cells failed, and its handler never sees it. Set `IncludeCellValues` on the request to also get `RawValue` and each sample row's `Key`. Writes no domain data.
3. **Confirm (`ConfirmAsync`).** Verifies `ExpectedContentSha256` (`g:tabular_import_hash_mismatch`), rejects expired previews (`g:tabular_import_expired`) and previews with invalid rows unless `AllowInvalidRows = true` (`g:tabular_import_has_invalid_rows`), optionally records `ConfirmedBy` and opaque PII-free `Metadata` on the winning transition, and atomically transitions `Previewed -> Confirming`. Repeating `ConfirmAsync` with the same SHA-256 is idempotent (`NewlyConfirmed = false`): if a call without a unit of work fails while dispatching, or if a previous `Job`-mode confirm job reached a terminal state (such as `Failed` after exhausting retries) while the run is still `Confirming`, repeat `ConfirmAsync` with the same digest to re-dispatch a fresh job using the run's stored confirm mode (or continue an unleased `Inline` run). Dispatches inline (`Inline`), as a Headless Job (`Job`), or through the Messaging outbox queue (`Outbox`).
4. **Chunked execution, hooks, & crash resume (`ExecuteConfirmAsync`).** Acquires a fenced row lease (`FencedRows`, `LeaseTakeover.Allowed`) under a unique per-execution holder, runs registered `ITabularImportExecutionHook`s (and the handler itself if it implements `ITabularImportExecutionHook`) around execution (`OnExecuteConfirmAsync` establishes ambient context such as `ICurrentPrincipalAccessor` so `AsyncLocal<T>` flows into every chunk commit and terminal callback), runs `ValidateHeadersAsync`, streams the staged blob skipping rows `<= LastCommittedRow`, excludes rows classified `Invalid` from `chunk.Rows`, commits chunks through `CommitChunkAsync`, updates `LastCommittedRow` and outcome counts while renewing the lease atomically in the same statement, replaces preview row results for the committed range with authoritative chunk results, and settles the run as `Completed` (running `OnCompletingAsync(unitOfWork, completingRun, ct)` inside the same transaction so audit rows, `unitOfWork.Outbox` messages, or `unitOfWork.Jobs` follow-ups commit or roll back atomically with completion; see [Write in the completion transaction](#write-in-the-completion-transaction)) or `Failed` on coded file/format `TabularException` (stripping NULs and unpaired surrogates before truncating `FailureCode` and `FailureMessage`), invoking `OnCompletedAsync` or `OnFailedAsync` after durable settlement. On cancellation, an unexpected failure, or when the executing host does not register the run's handler (`InvalidOperationException`), the pipeline releases the lease so another worker can resume immediately without waiting for lease expiry; post-commit autonomous checkpoints and terminal completion settle with `CancellationToken.None`.
5. **Multi-part blob exports (`ITabularBlobExportService`), expiry sweep (`ITabularImportSweeper`), and inspection (`ITabularImportInspector`).** Splits large exports into numbered parts with repeated headers and optional presigned download URLs, validates `PathPrefix` (refusing slash-only prefixes and invalid blob paths) and `DownloadFileName` (refusing empty stems, directory separators, and control characters) before enumerating rows, and deletes already-uploaded parts best-effort on failure or cancellation. The expiry sweep cleans up expired, cancelled, and failed staged uploads (plus stalled unleased `Confirming` runs past `StalledConfirmTimeout` when configured, and remaining blobs of completed runs when `DeleteStagedBlobOnComplete` is enabled), rotating failed blob deletes behind fresh candidates so poison blobs cannot starve newer runs. Inspection exposes tenant-scoped run queries with ordinal `OwnerId` and indexed `ContentSha256` filtering across all providers.

### Write in the completion transaction

`OnCompletingAsync` receives the unit of work that completes the run. Pass that unit to every write that must commit or roll back with the completion:

```csharp
public sealed class ImportAuditHook(IAuditLog<AppDbContext> auditLog) : ITabularImportExecutionHook
{
    public async ValueTask OnCompletingAsync(IUnitOfWork unitOfWork, TabularImportRun completingRun, CancellationToken ct)
    {
        await auditLog.LogAsync(
            unitOfWork,
            new AuditLogWriteRequest { Action = "import.completed", EntityId = completingRun.ImportId },
            ct
        );
    }
}
```

- `IAuditLog<TContext>.LogAsync(unitOfWork, request, ct)` works with every audit storage (EF Core, PostgreSQL, SQL Server) when the audit table is in the import store's database. Another database throws `InvalidOperationException`, and the run stays `Confirming`.
- The PostgreSQL and SQL Server import stores run the completion on their own ADO.NET connection. A `DbContext` you inject is not part of it. Its `SaveChanges`, and `LogAsync(request, ct)` without the unit, commit on their own, so their rows stay when the completion rolls back.
- For other tables, run commands on the transaction of `(IRelationalUnitOfWorkResource)unitOfWork.Resource`.
- `UseInMemory` completes the run in a unit with no transaction, so `LogAsync(unitOfWork, …)` throws there. Test this hook against a relational store.

### Read what happened to each row

`ITabularImportInspector.ListRowResultsAsync` lists the rows a previewed, confirming, or completed import did not write: rows classified `Skip`, rows that failed parsing or validation, malformed CSV records, rows with `.xlsx` formula errors, and rows your handler reported. Each entry holds `RowNumber`, `IssueIndex` (0-based within a row so multi-issue rows keep every issue), `Outcome`, optional `Column`, and optional `Code`. It never holds a cell value. Rows that were written are not listed. Preview-stage row results are replaced per chunk as confirmation commits and cleared of any remaining preview entries on completion.

```csharp
public async ValueTask CommitChunkAsync(TabularImportChunk<ProductImportRow> chunk, CancellationToken cancellationToken)
{
    // One handler and its DbContext serve every chunk, and RunAsync refuses a context that still tracks the last one.
    db.ChangeTracker.Clear();

    await units.RunAsync(
        db,
        async (unit, ct) =>
        {
            chunk.ClearReports();

            foreach (var row in chunk.Rows.Where(row => row.Outcome is TabularRowOutcome.New or TabularRowOutcome.Update))
            {
                if (!await TrySaveAsync(row.Value, ct))
                {
                    chunk.Report(row.RowNumber, TabularRowOutcome.Invalid, "product:duplicate_sku");
                }
            }

            await chunk.CommitCheckpointAsync(unit, ct);
        },
        cancellationToken
    );
}
```

```csharp
var page = await inspector.ListRowResultsAsync(
    importId,
    new TabularImportRowResultQuery
    {
        Outcome = TabularRowOutcome.Invalid,
        AfterRowNumber = lastItem.RowNumber,
        AfterIssueIndex = lastItem.IssueIndex,
    },
    cancellationToken
);
```

- The committed counts follow your reports. Reporting a `New` row as `Invalid` lowers `CommittedNewCount` and raises `CommittedInvalidCount`; reporting multiple issues for the same row keeps every issue ordered by `IssueIndex` while counting the row once.
- `Column` and `Code` preserve every reported or validation issue (cut to 128 characters). Both are `null` when `ClassifyBatchAsync` alone returned `Skip` or `Invalid`.
- Pass both `AfterRowNumber` and `AfterIssueIndex` from the last returned item for lossless pagination across multi-issue rows; omitting `AfterIssueIndex` advances strictly past `AfterRowNumber`.
- Reporting a row after `CommitCheckpointAsync` throws `InvalidOperationException` when `CommitChunkAsync` returns, because nothing would store the report.
- A chunk is the unit of resume. If your handler saves rows in transactions of its own and the process stops halfway through the chunk, the resumed import runs `ClassifyBatchAsync` on the whole chunk again. Return `Skip` there for a row that is already saved.

**Verify:** confirm a file with one bad row and `AllowInvalidRows = true`, then assert that `ListRowResultsAsync` returns that row's number and code.

## Choosing a Provider (Imports Pipeline)

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| `Headless.Tabular.Imports.PostgreSql` | Application data lives in PostgreSQL | Not on PostgreSQL | Requires `resources provision` before start |
| `Headless.Tabular.Imports.SqlServer` | Application data lives in SQL Server | Not on SQL Server | Requires `resources provision` before start |
| `Headless.Tabular.Imports.InMemory` | Unit tests or single-node local development | Multiple instances or relational `unit.Tabular` | Ledger resets on restart; cannot join relational transactions |

---

## Headless.Tabular.Abstractions & Headless.Tabular

Zero-database format and workbook layer.

### Setup

```bash
dotnet add package Headless.Tabular
```

```csharp
using Headless.Tabular;

builder.Services.AddHeadlessTabular(options =>
{
    options.Limits.MaxBytes = 25 * 1024 * 1024;
    options.Limits.MaxRows = 100_000;
});
```

**Verify:** invalid `TabularOptions.Limits` fail host startup with `OptionsValidationException`. `ITabularReader`, `ITabularWriter`, `ITabularWorkbookReader`, `IXlsxWorkbookWriter`, and `ITabularExportService` resolve with zero database, blob, Jobs, or Messaging registrations.

---

## Headless.Tabular.Imports.Abstractions & Headless.Tabular.Imports

Stateful preview-then-confirm import pipeline, multi-part blob exports, and Jobs/Outbox confirm adapters.

### Setup

```bash
dotnet add package Headless.Tabular.Imports.PostgreSql
```

```csharp
using Headless.Jobs;
using Headless.Tabular;

builder.Services.AddPostgreSqlSql(connectionString);
builder.Services.AddHeadlessJobs(); // UseJobsConfirm() adds two jobs; the package is Headless.Jobs
builder.Services.AddHeadlessTabularImports(tabular =>
{
    tabular.UsePostgreSql();
    tabular.UseJobsConfirm();
    tabular.ConfigureOptions(options =>
    {
        options.StagingContainer = "tabular-imports";
        options.ChunkSize = 500;
        options.DefaultConfirmMode = TabularConfirmMode.Job;
    });
    tabular.ConfigureFormats(formats => formats.Limits.MaxRows = 100_000);
    tabular.AddImportHandler<ProductImportHandler, ProductImportRow>("catalog.products");
    tabular.AddExecutionHook<AuditPrincipalImportHook>();
});
```

`AddHeadlessTabularImports` automatically registers `AddHeadlessTabular`. Calling it without a storage provider or with two storage providers throws `InvalidOperationException`.

### Configuration

`TabularOptions` defaults (format guards):

| Option | Default | Effect |
| --- | --- | --- |
| `Limits.MaxBytes` | 50 MiB | Maximum upload / open stream size in bytes |
| `Limits.MaxRows` | 250,000 | Maximum data rows per open |
| `Limits.MaxColumns` | 256 | Maximum columns per open |
| `Limits.MaxRecordLength` | 1,048,576 | Maximum character length per record/row |
| `Limits.MaxFieldLength` | `null` (no cap) | Maximum characters in the value of one CSV field. Must be positive. Fails with `g:tabular_field_length_exceeded` and the row number. `Tolerant` checks it while the field is read; `Strict` and `Lenient` check it once the record is split, and only on records they return. Ignored for `.xlsx` |
| `Limits.MaxRetainedBytes` | `null` (no cap) | Maximum estimated memory in bytes an open `.xlsx` workbook keeps: the copy of a non-seekable input, shared strings, styles, sheet names, and the current row. Must be positive. Fails with `g:tabular_retained_memory_limit_exceeded` while the data loads |
| `Limits.Zip.MaxCentralDirectoryBytes` | 4 MiB | Maximum bytes read while loading the `.xlsx` central directory, end records included |
| `Limits.Zip.MaxEntries` | 1,000 | Maximum zip entries in `.xlsx` |
| `Limits.Zip.MaxUncompressedBytes` | 250 MiB | Maximum declared and actual inflated bytes in `.xlsx` |
| `Limits.Zip.MaxCompressionRatio` | 100.0 | Maximum uncompressed/compressed ratio above `RatioThresholdBytes` (64 KiB); must be a finite number greater than 1 |

Set `TabularImportsOptions` with `tabular.ConfigureOptions()` (binding `Headless:Tabular:Imports`, `TabularImportsOptions.SectionPath`), `tabular.ConfigureOptions(IConfiguration)`, `tabular.ConfigureOptions(options => …)`, or its `(options, IServiceProvider)` overload. The calls run in the order you write them, and a later call overrides an earlier one, so bind a section before the delegate that adjusts it. `Headless.Tabular.Imports` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion. See [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

`TabularImportsOptions` defaults (pipeline):

| Option | Default | Effect |
| --- | --- | --- |
| `StagingContainer` | `"tabular-imports"` | Blob container holding staged uploads |
| `StagingPrefix` | `"staged"` | Key prefix inside `StagingContainer` |
| `DefaultPreviewTtl` | 24 hours | Lifetime before an unconfirmed preview expires (positive, bounded by `MaxPreviewTtl`) |
| `MaxPreviewTtl` | 7 days | Upper bound for per-request `PreviewTtl` (at least `DefaultPreviewTtl`, at most 3,650 days) |
| `ChunkSize` | 500 | Rows classified and committed per chunk |
| `DefaultMaxPreviewErrors` | 1,000 | Maximum errors returned by `PreviewAsync` |
| `ConfirmLeaseDuration` | 5 minutes | Fenced lease duration renewed on every chunk checkpoint |
| `DefaultConfirmMode` | `Inline` | Default mode when `ConfirmAsync` omits `Mode` |
| `SweepInterval` | 15 minutes | In-process sweep cadence (positive, at most `uint.MaxValue - 1` ms / ~49.7 days; suppressed when `UseJobsConfirm()` is enabled; set `null` to disable) |
| `SweepBatchSize` | 100 | Maximum expired runs processed per sweep pass |
| `BlobStoreName` | `null` | Optional named `IBlobStorage` key |
| `DeleteStagedBlobOnComplete` | `false` | Deletes the staged blob after confirmation completes; when enabled, the sweep also deletes remaining blobs from completed imports, including ones that completed before the option was turned on |
| `StalledConfirmTimeout` | `null` | Opt-in timeout after which `ITabularImportSweeper` transitions unleased `Confirming` runs (never leased, released without resuming, or whose lease expired past this timeout) to `Expired` and deletes their staged blobs (`null` disables; positive, at most 3,650 days when set) |
| `Retention.Window` | `null` | Opt-in retention window for terminal runs (`Completed`, `Failed`, `Cancelled`, `Expired`). `null` disables row deletion |
| `Retention.BatchSize` | `500` | Maximum runs deleted per retention batch (`1..4_000`) |
| `Retention.MaxBatchesPerRun` | `20` | Maximum batches executed per retention pass (`1..1_000`) |
| `Retention.MaxRunDuration` | 30 seconds | Soft monotonic time budget per retention pass (`(0, 10m]`) |

### Retention

Row-level retention for `TabularImportRuns` and `TabularImportRowResults` is opt-in: set `TabularImportsOptions.Retention.Window` (for example `TimeSpan.FromDays(90)`). `AddHeadlessTabularImports` registers `ITabularImportRetention` and the `IRetentionTarget` named `tabular.imports` (run automatically by `headless.retention` when `Headless.Jobs` is installed, or via `retention run --target tabular.imports`).

- **Two-phase safety:** eligible terminal runs (`Completed`, `Failed`, `Cancelled`, `Expired`, never `Staged`, `Previewed`, `Confirming`, or actively leased) whose `UpdatedAt` is older than `Retention.Window` on the store clock first have any remaining staged blobs deleted in tenant-scoped batches before transactional child-first deletion (`TabularImportRowResults` in separate bounded chunks, then `TabularImportRuns`). A blob deletion failure skips that run for the current pass so its row stays retryable without orphaning blobs.
- **Deduplication window:** `ContentSha256` idempotency checks only inspect existing run rows. Once a terminal run row is deleted past `Retention.Window`, uploading the same file again is accepted as a new import.

**Verify:** configure `options.Retention.Window`, run `dotnet MyApp.dll retention list` to confirm `tabular.imports` is `Enabled`, and invoke `ITabularImportRetention.PurgeAsync` or `retention run --target tabular.imports` against expired terminal runs.

### Import job retries

`UseJobsConfirm()` adds two jobs. The host must also install `Headless.Jobs`, which this package does not bring, and call `AddHeadlessJobs`, or it does not start. Each declares its own failure policy, so `DefaultFailurePolicy` changes neither.

- **`tabular.import-confirm`** makes up to 5 delayed retries, from 30 seconds capped at 15 minutes, and resumes after the last committed row. A lease another execution holds (`g:tabular_import_lease_conflict`) and a handler this host does not register (`InvalidOperationException`) retry too. Any other `TabularException` fails the job at once, because the run is already `Failed` or does not exist. When the store cannot record that failure, `ExecuteConfirmAsync` throws the store's exception instead of the coded one, the run stays `Confirming`, and the job retries.
- **Longer leases.** A worker that died keeps its lease until `ConfirmLeaseDuration` ends. The retries span at least 12 minutes, which covers the default of 5. When you raise the option above 10 minutes, replace the policy with `Tune("tabular.import-confirm", job => job.FailurePolicy(...))`.
- **After the last retry** the job is `Failed` and the run stays `Confirming`. Once the cause is gone, either [requeue the job](jobs/failures.md#requeue-a-failed-job) or call `ConfirmAsync` again with the same `ExpectedContentSha256` to enqueue a fresh confirm job and resume from `LastCommittedRow`.
- **`tabular.import-sweep`** does not retry. The next sweep, 15 minutes later, repeats a failed one.

### Error catalogs

- Format errors live in `TabularErrors.Codes` (`Headless.Tabular.Abstractions`, `g:tabular_*`) with `en`, `ar`, and `ar-EG` localizations.
- Pipeline errors live in `TabularImportsErrors.Codes` (`Headless.Tabular.Imports.Abstractions`, `g:tabular_import_*`) with `en`, `ar`, and `ar-EG` localizations.
- A dedicated dashboard SPA is not shipped in this package family; confirm jobs and outbox messages appear in the Jobs and Messaging dashboards, and `ITabularImportInspector` exposes run status and progress counts for custom UIs or a future dashboard module.

---

## Headless.Tabular.Imports.InMemory

In-process import-run ledger provider using `RowLeaseRules` (zero SQL dependencies). A host outside `Development` and `Test` that registers it fails to start until you allow the `Tabular.Imports.InMemory` [development-only rule](utilities.md#development-only-rules).

```bash
dotnet add package Headless.Tabular.Imports.InMemory
```

```csharp
builder.Services.AddHeadlessTabularImports(tabular =>
{
    tabular.UseInMemory();
    tabular.AddImportHandler<ProductImportHandler, ProductImportRow>("catalog.products");
    tabular.AddExecutionHook<AuditPrincipalImportHook>();
});
```

---

## Headless.Tabular.Imports.PostgreSql

PostgreSQL import-run ledger provider backed by `tabular_import_runs`, `tabular_import_row_results`, and `tabular_import_run_generations` (via shared `Headless.Tabular.Imports.Sql`).

```bash
dotnet add package Headless.Tabular.Imports.PostgreSql
```

```csharp
builder.Services.AddPostgreSqlSql(connectionString);
builder.Services.AddHeadlessTabularImports(tabular =>
{
    tabular.UsePostgreSql();
    tabular.AddImportHandler<ProductImportHandler, ProductImportRow>("catalog.products");
    tabular.AddExecutionHook<AuditPrincipalImportHook>();
});
```

`UsePostgreSql` also accepts a connection string, `IConfiguration`, `Action<PostgreSqlTabularOptions>`, or `Action<PostgreSqlTabularOptions, IServiceProvider>`. `PostgreSqlTabularOptions` exposes `ConnectionString` (required unless `DataSource` is set), `DataSource` (caller-owned `NpgsqlDataSource?`, takes precedence over `ConnectionString`, inherited automatically by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source), and `CommandTimeout` (default 30 seconds). Override the schema with `tabular.ConfigureStorage(s => s.Schema = "custom")`.

---

## Headless.Tabular.Imports.SqlServer

SQL Server import-run ledger provider backed by `TabularImportRuns`, `TabularImportRowResults`, and `TabularImportRunGenerations` (via shared `Headless.Tabular.Imports.Sql`).

```bash
dotnet add package Headless.Tabular.Imports.SqlServer
```

```csharp
builder.Services.AddSqlServerSql(connectionString);
builder.Services.AddHeadlessTabularImports(tabular =>
{
    tabular.UseSqlServer();
    tabular.AddImportHandler<ProductImportHandler, ProductImportRow>("catalog.products");
    tabular.AddExecutionHook<AuditPrincipalImportHook>();
});
```

`UseSqlServer` also accepts a connection string, `IConfiguration`, `Action<SqlServerTabularOptions>`, or `Action<SqlServerTabularOptions, IServiceProvider>`.
