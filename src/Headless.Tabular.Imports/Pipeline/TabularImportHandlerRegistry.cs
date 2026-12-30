// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Tabular.Pipeline;

internal sealed class TabularImportHandlerRegistry(IEnumerable<ITabularImportHandlerAdapter> adapters)
{
    private readonly Dictionary<string, ITabularImportHandlerAdapter> _byType = _Build(adapters);

    public bool TryGet(string importType, [NotNullWhen(true)] out ITabularImportHandlerAdapter? adapter) =>
        _byType.TryGetValue(importType, out adapter);

    /// <summary>
    /// Gets the handler of a stored run. The run was staged with a handler, so a missing one is this host's setup and not
    /// a fault of the request.
    /// </summary>
    public ITabularImportHandlerAdapter GetRequired(string importType)
    {
        if (_byType.TryGetValue(importType, out var adapter))
        {
            return adapter;
        }

        throw new InvalidOperationException(
            $"The stored import has type '{importType}', and this host registers no tabular import handler for it."
        );
    }

    public bool Contains(string importType) => _byType.ContainsKey(importType);

    private static Dictionary<string, ITabularImportHandlerAdapter> _Build(
        IEnumerable<ITabularImportHandlerAdapter> adapters
    )
    {
        var map = new Dictionary<string, ITabularImportHandlerAdapter>(StringComparer.Ordinal);
        foreach (var adapter in adapters)
        {
            if (!map.TryAdd(adapter.ImportType, adapter))
            {
                throw new InvalidOperationException(
                    $"Multiple tabular import handlers are registered for import type '{adapter.ImportType}'."
                );
            }
        }

        return map;
    }
}

/// <summary>Type-erased execution adapter registered per <see cref="ITabularImportHandler{TRow}" /> at DI registration time.</summary>
internal interface ITabularImportHandlerAdapter
{
    string ImportType { get; }

    ITabularImportExecutionHook? ResolveExecutionHook(IServiceProvider scopedServices);

    ValueTask<TabularPreviewExecutionResult> PreviewAsync(
        ITabularRowReader rowReader,
        CultureInfo culture,
        int chunkSize,
        int maxErrors,
        int maxSampleRows,
        bool includeCellValues,
        IServiceProvider scopedServices,
        CancellationToken cancellationToken
    );

    ValueTask ExecuteConfirmAsync(
        TabularImportRun run,
        long leaseGeneration,
        ITabularRowReader rowReader,
        CultureInfo culture,
        int chunkSize,
        Func<IUnitOfWork?, TabularImportCheckpoint, CancellationToken, ValueTask> commitCheckpoint,
        IServiceProvider scopedServices,
        CancellationToken cancellationToken
    );
}

internal sealed record TabularPreviewExecutionResult(
    int TotalRows,
    int NewCount,
    int UpdateCount,
    int SkipCount,
    int InvalidCount,
    int ErrorCount,
    IReadOnlyList<TabularImportPreviewRow> SampleRows,
    IReadOnlyList<TabularRowError> Errors,
    bool ErrorsTruncated,
    IReadOnlyList<TabularImportRowResult> RowResults
);

internal sealed class TabularImportHandlerAdapter<THandler, TRow>(string importType) : ITabularImportHandlerAdapter
    where THandler : class, ITabularImportHandler<TRow>
{
    public string ImportType { get; } = importType;

    public ITabularImportExecutionHook? ResolveExecutionHook(IServiceProvider scopedServices) =>
        scopedServices.GetRequiredService<THandler>() as ITabularImportExecutionHook;

    public async ValueTask<TabularPreviewExecutionResult> PreviewAsync(
        ITabularRowReader rowReader,
        CultureInfo culture,
        int chunkSize,
        int maxErrors,
        int maxSampleRows,
        bool includeCellValues,
        IServiceProvider scopedServices,
        CancellationToken cancellationToken
    )
    {
        var handler = scopedServices.GetRequiredService<THandler>();
        var headerError = await handler
            .ValidateHeadersAsync(rowReader.Headers, cancellationToken)
            .ConfigureAwait(false);
        if (headerError is not null)
        {
            throw new TabularException(headerError);
        }

        var sampleRows = new List<TabularImportPreviewRow>(Math.Min(maxSampleRows, 64));
        var errors = new List<TabularRowError>();
        var previewRowResults = new List<TabularImportRowResult>();
        var errorsTruncated = false;

        int totalRows = 0,
            newCount = 0,
            updateCount = 0,
            skipCount = 0,
            invalidCount = 0,
            errorCount = 0;

        var pendingValid = new List<TabularImportRowMatch<TRow>>(chunkSize);
        var readerErrorsTaken = 0;
        var skippedRowErrors = new List<TabularRowError>();
        var rowErrors = new List<TabularRowError>();

        // A handler sets RawValue itself, so the preview withholds it here and not only in the reader.
        TabularRowError withheld(TabularRowError error) =>
            includeCellValues || error.RawValue is null ? error : error with { RawValue = null };

        void recordErrors(IReadOnlyList<TabularRowError> newErrors)
        {
            errorCount += newErrors.Count;
            foreach (var err in newErrors)
            {
                if (errors.Count < maxErrors)
                {
                    errors.Add(withheld(err));
                }
                else
                {
                    errorsTruncated = true;
                }
            }
        }

        void addPreviewInvalidResults(int rowNumber, IReadOnlyList<TabularRowError> invalidErrors)
        {
            for (var i = 0; i < invalidErrors.Count; i++)
            {
                var err = invalidErrors[i];
                previewRowResults.Add(
                    new TabularImportRowResult
                    {
                        RowNumber = rowNumber,
                        IssueIndex = i,
                        Outcome = TabularRowOutcome.Invalid,
                        Column = TabularRequestResolver.SanitizeOptionalColumn(err.Column),
                        Code = TabularRequestResolver.SanitizeAndTruncateText(
                            err.Code,
                            TabularImportFieldLimits.RowResultCodeMaxLength
                        ),
                    }
                );
            }
        }

        async ValueTask flushBatchAsync()
        {
            if (pendingValid.Count == 0)
            {
                return;
            }

            var outcomes = await handler.ClassifyBatchAsync(pendingValid, cancellationToken).ConfigureAwait(false);
            foreach (var match in pendingValid)
            {
                var outcome = outcomes.TryGetValue(match.MatchKey, out var found) ? found : TabularRowOutcome.New;
                switch (outcome)
                {
                    case TabularRowOutcome.New:
                        newCount++;
                        break;
                    case TabularRowOutcome.Update:
                        updateCount++;
                        break;
                    case TabularRowOutcome.Skip:
                        skipCount++;
                        break;
                    case TabularRowOutcome.Invalid:
                        invalidCount++;
                        break;
                    default:
                        newCount++;
                        break;
                }

                if (outcome is TabularRowOutcome.Skip or TabularRowOutcome.Invalid)
                {
                    previewRowResults.Add(
                        new TabularImportRowResult
                        {
                            RowNumber = match.RowNumber,
                            IssueIndex = 0,
                            Outcome = outcome,
                        }
                    );
                }

                if (sampleRows.Count < maxSampleRows)
                {
                    sampleRows.Add(
                        new TabularImportPreviewRow
                        {
                            RowNumber = match.RowNumber,
                            Key = includeCellValues ? match.MatchKey : null,
                            Outcome = outcome,
                        }
                    );
                }
            }

            pendingValid.Clear();
        }

        await foreach (var row in rowReader.ReadRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            totalRows++;
            rowErrors.Clear();
            _TakeReaderErrors(rowReader, ref readerErrorsTaken, row.RowNumber, skippedRowErrors, rowErrors);

            // A row the reader could not read in full is not handed to the handler, which would see the cell as blank.
            var validation =
                rowErrors.Count > 0
                    ? TabularImportValidationResult<TRow>.Invalid([.. rowErrors])
                    : await handler.ParseAndValidateAsync(row, culture, cancellationToken).ConfigureAwait(false);

            if (!validation.IsValid)
            {
                invalidCount++;
                recordErrors(validation.Errors);
                addPreviewInvalidResults(row.RowNumber, validation.Errors);

                if (sampleRows.Count < maxSampleRows)
                {
                    sampleRows.Add(
                        new TabularImportPreviewRow
                        {
                            RowNumber = row.RowNumber,
                            Key = null,
                            Outcome = TabularRowOutcome.Invalid,
                            Errors = [.. validation.Errors.Select(withheld)],
                        }
                    );
                }

                continue;
            }

            pendingValid.Add(
                new TabularImportRowMatch<TRow>
                {
                    RowNumber = row.RowNumber,
                    MatchKey = validation.MatchKey!,
                    Value = validation.Value!,
                }
            );

            if (pendingValid.Count >= chunkSize)
            {
                await flushBatchAsync().ConfigureAwait(false);
            }
        }

        await flushBatchAsync().ConfigureAwait(false);

        // Include any malformed rows skipped by the format reader itself (for example broken CSV quotes).
        rowErrors.Clear();
        _TakeReaderErrors(rowReader, ref readerErrorsTaken, int.MaxValue, skippedRowErrors, rowErrors);
        if (skippedRowErrors.Count > 0)
        {
            var groupedSkipped = _GroupErrorsByRow(skippedRowErrors);
            invalidCount += groupedSkipped.Count;
            totalRows += groupedSkipped.Count;
            recordErrors(skippedRowErrors);
            foreach (var (skippedRowNumber, skippedErrors) in groupedSkipped)
            {
                addPreviewInvalidResults(skippedRowNumber, skippedErrors);
            }
        }

        previewRowResults.Sort(
            static (a, b) =>
            {
                var rowCompare = a.RowNumber.CompareTo(b.RowNumber);
                return rowCompare != 0 ? rowCompare : a.IssueIndex.CompareTo(b.IssueIndex);
            }
        );

        return new TabularPreviewExecutionResult(
            totalRows,
            newCount,
            updateCount,
            skipCount,
            invalidCount,
            errorCount,
            sampleRows,
            errors,
            errorsTruncated,
            previewRowResults
        );
    }

    public async ValueTask ExecuteConfirmAsync(
        TabularImportRun run,
        long leaseGeneration,
        ITabularRowReader rowReader,
        CultureInfo culture,
        int chunkSize,
        Func<IUnitOfWork?, TabularImportCheckpoint, CancellationToken, ValueTask> commitCheckpoint,
        IServiceProvider scopedServices,
        CancellationToken cancellationToken
    )
    {
        var handler = scopedServices.GetRequiredService<THandler>();
        var headerError = await handler
            .ValidateHeadersAsync(rowReader.Headers, cancellationToken)
            .ConfigureAwait(false);
        if (headerError is not null)
        {
            throw new TabularException(headerError);
        }

        var resumeAfterRow = run.Progress.LastCommittedRow;

        var pendingValid = new List<TabularImportRowMatch<TRow>>(chunkSize);
        var chunkInvalidRows = new List<TabularImportRowResult>();
        var chunkInvalidRowCount = 0;
        var chunkRowCount = 0;
        var lastRowInChunk = resumeAfterRow;
        var readerErrorsTaken = 0;
        var skippedRowErrors = new List<TabularRowError>();
        var rowErrors = new List<TabularRowError>();

        // The reader lists a record it skipped, and the bad cells of a row it yields, only in Errors. Adds the skipped
        // rows before rowNumber and fills rowErrors with all bad cells belonging to rowNumber.
        async ValueTask<bool> takeReaderErrorsAsync(int rowNumber)
        {
            skippedRowErrors.Clear();
            rowErrors.Clear();
            _TakeReaderErrors(rowReader, ref readerErrorsTaken, rowNumber, skippedRowErrors, rowErrors);

            if (skippedRowErrors.Count > 0)
            {
                foreach (var (skippedRowNumber, errorsForRow) in _GroupErrorsByRow(skippedRowErrors))
                {
                    if (skippedRowNumber > resumeAfterRow)
                    {
                        addInvalidRow(skippedRowNumber, errorsForRow);

                        if (chunkRowCount >= chunkSize)
                        {
                            await commitCurrentChunkAsync().ConfigureAwait(false);
                        }
                    }
                }
            }

            return rowErrors.Count > 0;
        }

        void addInvalidRow(int rowNumber, IReadOnlyList<TabularRowError> errorsForRow)
        {
            for (var i = 0; i < errorsForRow.Count; i++)
            {
                var error = errorsForRow[i];
                chunkInvalidRows.Add(
                    new TabularImportRowResult
                    {
                        RowNumber = rowNumber,
                        IssueIndex = i,
                        Outcome = TabularRowOutcome.Invalid,
                        Column = TabularRequestResolver.SanitizeOptionalColumn(error.Column),
                        Code = TabularRequestResolver.SanitizeAndTruncateText(
                            error.Code,
                            TabularImportFieldLimits.RowResultCodeMaxLength
                        ),
                    }
                );
            }

            lastRowInChunk = Math.Max(lastRowInChunk, rowNumber);
            chunkInvalidRowCount++;
            chunkRowCount++;
        }

        async ValueTask commitCurrentChunkAsync()
        {
            if (chunkRowCount == 0)
            {
                return;
            }

            int deltaNew = 0,
                deltaUpdate = 0,
                deltaSkip = 0,
                deltaInvalid = chunkInvalidRowCount;
            var rowResults = new List<TabularImportRowResult>(chunkInvalidRows);

            var classified = new List<TabularImportRowMatch<TRow>>(pendingValid.Count);
            if (pendingValid.Count > 0)
            {
                var outcomes = await handler.ClassifyBatchAsync(pendingValid, cancellationToken).ConfigureAwait(false);
                foreach (var match in pendingValid)
                {
                    var outcome = outcomes.TryGetValue(match.MatchKey, out var found) ? found : TabularRowOutcome.New;
                    switch (outcome)
                    {
                        case TabularRowOutcome.New:
                            deltaNew++;
                            break;
                        case TabularRowOutcome.Update:
                            deltaUpdate++;
                            break;
                        case TabularRowOutcome.Skip:
                            deltaSkip++;
                            break;
                        case TabularRowOutcome.Invalid:
                            deltaInvalid++;
                            break;
                        default:
                            deltaNew++;
                            break;
                    }

                    if (outcome != TabularRowOutcome.Invalid)
                    {
                        classified.Add(match with { Outcome = outcome });
                    }

                    if (outcome is TabularRowOutcome.Skip or TabularRowOutcome.Invalid)
                    {
                        rowResults.Add(
                            new TabularImportRowResult
                            {
                                RowNumber = match.RowNumber,
                                IssueIndex = 0,
                                Outcome = outcome,
                            }
                        );
                    }
                }
            }

            rowResults.Sort(
                static (a, b) =>
                {
                    var rowCompare = a.RowNumber.CompareTo(b.RowNumber);
                    return rowCompare != 0 ? rowCompare : a.IssueIndex.CompareTo(b.IssueIndex);
                }
            );

            var checkpoint = new TabularImportCheckpoint
            {
                TenantId = run.TenantId,
                ImportId = run.ImportId,
                LeaseGeneration = leaseGeneration,
                LastCommittedRow = lastRowInChunk,
                DeltaNewCount = deltaNew,
                DeltaUpdateCount = deltaUpdate,
                DeltaSkipCount = deltaSkip,
                DeltaInvalidCount = deltaInvalid,
                RowResults = rowResults,
            };

            var chunk = new TabularImportChunk<TRow>(run, classified, checkpoint, (unitOfWork, cp, ct) =>
                commitCheckpoint(unitOfWork, cp, ct)
            );

            await handler.CommitChunkAsync(chunk, cancellationToken).ConfigureAwait(false);

            // If the handler did not enlist the checkpoint inside its own IUnitOfWork, persist it autonomously now
            // with CancellationToken.None because the chunk's domain writes have already committed.
            if (!chunk.IsCheckpointCommitted)
            {
                await commitCheckpoint(null, chunk.Checkpoint, CancellationToken.None).ConfigureAwait(false);
            }
            else if (chunk.HasUncommittedReports)
            {
                throw new InvalidOperationException(
                    $"The handler for import type '{ImportType}' reported a row after it committed the chunk's checkpoint, so the report was not stored. Call Report before CommitCheckpointAsync."
                );
            }

            pendingValid.Clear();
            chunkInvalidRows.Clear();
            chunkInvalidRowCount = 0;
            chunkRowCount = 0;
        }

        await foreach (var row in rowReader.ReadRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            var hasReaderErrors = await takeReaderErrorsAsync(row.RowNumber).ConfigureAwait(false);

            // Skip rows already committed in an earlier attempt before a crash.
            if (row.RowNumber <= resumeAfterRow)
            {
                continue;
            }

            if (hasReaderErrors)
            {
                addInvalidRow(row.RowNumber, rowErrors);
            }
            else
            {
                var validation = await handler
                    .ParseAndValidateAsync(row, culture, cancellationToken)
                    .ConfigureAwait(false);

                if (!validation.IsValid)
                {
                    addInvalidRow(row.RowNumber, validation.Errors);
                }
                else
                {
                    lastRowInChunk = row.RowNumber;
                    chunkRowCount++;
                    pendingValid.Add(
                        new TabularImportRowMatch<TRow>
                        {
                            RowNumber = row.RowNumber,
                            MatchKey = validation.MatchKey!,
                            Value = validation.Value!,
                        }
                    );
                }
            }

            if (chunkRowCount >= chunkSize)
            {
                await commitCurrentChunkAsync().ConfigureAwait(false);
            }
        }

        await takeReaderErrorsAsync(int.MaxValue).ConfigureAwait(false);
        await commitCurrentChunkAsync().ConfigureAwait(false);
    }

    private static List<(int RowNumber, List<TabularRowError> Errors)> _GroupErrorsByRow(List<TabularRowError> errors)
    {
        var grouped = new List<(int RowNumber, List<TabularRowError> Errors)>();
        var indexByRow = new Dictionary<int, int>();

        foreach (var error in errors)
        {
            if (indexByRow.TryGetValue(error.RowNumber, out var idx))
            {
                grouped[idx].Errors.Add(error);
            }
            else
            {
                indexByRow[error.RowNumber] = grouped.Count;
                grouped.Add((error.RowNumber, [error]));
            }
        }

        return grouped;
    }

    // Takes the errors listed up to rowNumber and leaves any later one for the row it belongs to, so a checkpoint
    // never moves past a row that is not processed yet.
    private static void _TakeReaderErrors(
        ITabularRowReader rowReader,
        ref int taken,
        int rowNumber,
        List<TabularRowError> skippedRowErrors,
        List<TabularRowError> rowErrors
    )
    {
        for (; taken < rowReader.Errors.Count && rowReader.Errors[taken].RowNumber <= rowNumber; taken++)
        {
            var error = rowReader.Errors[taken];
            (error.RowNumber == rowNumber ? rowErrors : skippedRowErrors).Add(error);
        }
    }
}
