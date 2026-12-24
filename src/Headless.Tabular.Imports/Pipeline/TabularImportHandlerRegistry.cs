// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Tabular.Pipeline;

internal sealed class TabularImportHandlerRegistry(IEnumerable<ITabularImportHandlerAdapter> adapters)
{
    private readonly Dictionary<string, ITabularImportHandlerAdapter> _byType = _Build(adapters);

    public ITabularImportHandlerAdapter GetRequired(string importType)
    {
        if (_byType.TryGetValue(importType, out var adapter))
        {
            return adapter;
        }

        throw new TabularException(TabularImportsErrors.TabularImportHandlerNotFound(importType));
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

    ValueTask<TabularPreviewExecutionResult> PreviewAsync(
        ITabularRowReader rowReader,
        CultureInfo culture,
        int chunkSize,
        int maxErrors,
        int maxSampleRows,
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
    bool ErrorsTruncated
);

internal sealed class TabularImportHandlerAdapter<THandler, TRow>(string importType) : ITabularImportHandlerAdapter
    where THandler : class, ITabularImportHandler<TRow>
{
    public string ImportType { get; } = importType;

    public async ValueTask<TabularPreviewExecutionResult> PreviewAsync(
        ITabularRowReader rowReader,
        CultureInfo culture,
        int chunkSize,
        int maxErrors,
        int maxSampleRows,
        IServiceProvider scopedServices,
        CancellationToken cancellationToken
    )
    {
        var handler = scopedServices.GetRequiredService<THandler>();
        var sampleRows = new List<TabularImportPreviewRow>(Math.Min(maxSampleRows, 64));
        var errors = new List<TabularRowError>();
        var errorsTruncated = false;

        int totalRows = 0,
            newCount = 0,
            updateCount = 0,
            skipCount = 0,
            invalidCount = 0,
            errorCount = 0;

        var pendingValid = new List<TabularImportRowMatch<TRow>>(chunkSize);

        void recordErrors(IReadOnlyList<TabularRowError> rowErrors)
        {
            errorCount += rowErrors.Count;
            foreach (var err in rowErrors)
            {
                if (errors.Count < maxErrors)
                {
                    errors.Add(err);
                }
                else
                {
                    errorsTruncated = true;
                }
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

                if (sampleRows.Count < maxSampleRows)
                {
                    sampleRows.Add(
                        new TabularImportPreviewRow
                        {
                            RowNumber = match.RowNumber,
                            Key = match.MatchKey,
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
            var validation = await handler.ParseAndValidateAsync(row, culture, cancellationToken).ConfigureAwait(false);

            if (!validation.IsValid)
            {
                invalidCount++;
                recordErrors(validation.Errors);

                if (sampleRows.Count < maxSampleRows)
                {
                    sampleRows.Add(
                        new TabularImportPreviewRow
                        {
                            RowNumber = row.RowNumber,
                            Key = null,
                            Outcome = TabularRowOutcome.Invalid,
                            Errors = validation.Errors,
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
        if (rowReader.Errors.Count > 0)
        {
            invalidCount += rowReader.Errors.Count;
            totalRows += rowReader.Errors.Count;
            recordErrors(rowReader.Errors);
        }

        return new TabularPreviewExecutionResult(
            totalRows,
            newCount,
            updateCount,
            skipCount,
            invalidCount,
            errorCount,
            sampleRows,
            errors,
            errorsTruncated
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
        var resumeAfterRow = run.Progress.LastCommittedRow;

        var pendingValid = new List<TabularImportRowMatch<TRow>>(chunkSize);
        var chunkInvalidCount = 0;
        var chunkRowCount = 0;
        var lastRowInChunk = resumeAfterRow;

        async ValueTask commitCurrentChunkAsync()
        {
            if (chunkRowCount == 0)
            {
                return;
            }

            int deltaNew = 0,
                deltaUpdate = 0,
                deltaSkip = 0,
                deltaInvalid = chunkInvalidCount;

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

                    classified.Add(match with { Outcome = outcome });
                }
            }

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
            };

            var chunk = new TabularImportChunk<TRow>(run, classified, checkpoint, (unitOfWork, cp, ct) =>
                commitCheckpoint(unitOfWork, cp, ct)
            );

            await handler.CommitChunkAsync(chunk, cancellationToken).ConfigureAwait(false);

            // If the handler did not enlist the checkpoint inside its own IUnitOfWork, persist it autonomously now.
            if (!chunk.IsCheckpointCommitted)
            {
                await commitCheckpoint(null, checkpoint, cancellationToken).ConfigureAwait(false);
            }

            pendingValid.Clear();
            chunkInvalidCount = 0;
            chunkRowCount = 0;
        }

        await foreach (var row in rowReader.ReadRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            // Skip rows already committed in an earlier attempt before a crash.
            if (row.RowNumber <= resumeAfterRow)
            {
                continue;
            }

            lastRowInChunk = row.RowNumber;
            chunkRowCount++;

            var validation = await handler.ParseAndValidateAsync(row, culture, cancellationToken).ConfigureAwait(false);

            if (!validation.IsValid)
            {
                chunkInvalidCount++;
            }
            else
            {
                pendingValid.Add(
                    new TabularImportRowMatch<TRow>
                    {
                        RowNumber = row.RowNumber,
                        MatchKey = validation.MatchKey!,
                        Value = validation.Value!,
                    }
                );
            }

            if (chunkRowCount >= chunkSize)
            {
                await commitCurrentChunkAsync().ConfigureAwait(false);
            }
        }

        await commitCurrentChunkAsync().ConfigureAwait(false);
    }
}
