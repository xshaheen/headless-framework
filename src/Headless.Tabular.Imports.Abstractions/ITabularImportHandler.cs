// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Primitives;
using Headless.UnitOfWork;

namespace Headless.Tabular;

/// <summary>Non-generic base contract for registered tabular import handlers.</summary>
public interface ITabularImportHandler
{
    /// <summary>Unique logical name identifying this import type (for example, <c>"catalog.products"</c>).</summary>
    string ImportType { get; }
}

/// <summary>Result of parsing and validating one raw tabular row into a typed record.</summary>
/// <typeparam name="TRow">The domain import row record type.</typeparam>
public sealed class TabularImportValidationResult<TRow>
{
    private TabularImportValidationResult(
        bool isValid,
        TRow? value,
        string? matchKey,
        IReadOnlyList<TabularRowError> errors
    )
    {
        IsValid = isValid;
        Value = value;
        MatchKey = matchKey;
        Errors = errors;
    }

    public bool IsValid { get; }

    public TRow? Value { get; }

    /// <summary>Declared matching key used to classify the row as <c>New</c>, <c>Update</c>, or <c>Skip</c>.</summary>
    public string? MatchKey { get; }

    public IReadOnlyList<TabularRowError> Errors { get; }

#pragma warning disable CA1000 // Fix would make the API worse: static factories on the generic result type keep the constructor private and match Result<T> ergonomics.
    /// <summary>Creates a valid parsed row with its declared match key.</summary>
    public static TabularImportValidationResult<TRow> Valid(TRow value, string matchKey)
    {
        Argument.IsNotNullOrWhiteSpace(matchKey);

        return new(isValid: true, value, matchKey, []);
    }

    /// <summary>Creates an invalid row carrying one or more column/row errors.</summary>
    public static TabularImportValidationResult<TRow> Invalid(IReadOnlyList<TabularRowError> errors)
    {
        Argument.IsNotNullOrEmpty(errors);

        return new(isValid: false, value: default, matchKey: null, errors);
    }

    /// <summary>Creates an invalid row carrying a single column/row error.</summary>
    public static TabularImportValidationResult<TRow> Invalid(TabularRowError error)
    {
        Argument.IsNotNull(error);

        return new(isValid: false, value: default, matchKey: null, [error]);
    }
#pragma warning restore CA1000
}

/// <summary>A validated row paired with its 1-based row number and declared match key for batch classification or commit.</summary>
/// <typeparam name="TRow">The domain import row record type.</typeparam>
public sealed record TabularImportRowMatch<TRow>
{
    public required int RowNumber { get; init; }

    public required string MatchKey { get; init; }

    public required TRow Value { get; init; }

    /// <summary>Assigned during classification before chunk commit.</summary>
    public TabularRowOutcome Outcome { get; init; }
}

/// <summary>One chunk of classified rows passed to <see cref="ITabularImportHandler{TRow}.CommitChunkAsync" />.</summary>
/// <typeparam name="TRow">The domain import row record type.</typeparam>
public sealed class TabularImportChunk<TRow>
{
    private readonly Func<IUnitOfWork, TabularImportCheckpoint, CancellationToken, ValueTask> _commitCheckpoint;
    private readonly TabularImportCheckpoint _classifiedCheckpoint;
    private readonly Dictionary<int, ReportedRowState> _reports = [];
    private HashSet<int>? _rowNumbers;
    private bool _reportsClosed;

    public TabularImportChunk(
        TabularImportRun run,
        IReadOnlyList<TabularImportRowMatch<TRow>> rows,
        TabularImportCheckpoint checkpoint,
        Func<IUnitOfWork, TabularImportCheckpoint, CancellationToken, ValueTask> commitCheckpoint
    )
    {
        Argument.IsNotNull(run);
        Argument.IsNotNull(rows);
        Argument.IsNotNull(checkpoint);
        Argument.IsNotNull(commitCheckpoint);

        Run = run;
        Rows = rows;
        _classifiedCheckpoint = checkpoint with { Recorded = _MarkRecorded };
        _commitCheckpoint = commitCheckpoint;
    }

    /// <summary>Gets the import run snapshot.</summary>
    public TabularImportRun Run { get; }

    /// <summary>Gets the classified valid rows in this chunk (in ascending <see cref="TabularImportRowMatch{TRow}.RowNumber" /> order).</summary>
    public IReadOnlyList<TabularImportRowMatch<TRow>> Rows { get; }

    /// <summary>
    /// Gets the checkpoint for this chunk: the classified counts and row results, with every
    /// <see cref="Report(int, TabularRowOutcome, string?)" /> made so far applied.
    /// </summary>
    public TabularImportCheckpoint Checkpoint => _reports.Count == 0 ? _classifiedCheckpoint : _ApplyReports();

    /// <summary>
    /// Gets whether the handler already recorded this chunk's checkpoint in a unit of work, through
    /// <see cref="CommitCheckpointAsync" /> or <c>unit.Tabular</c>.
    /// </summary>
    public bool IsCheckpointCommitted { get; private set; }

    /// <summary>Whether a report was made after the last checkpoint commit, so nothing has stored it.</summary>
    internal bool HasUncommittedReports { get; private set; }

    /// <summary>
    /// Records what happened to one of <see cref="Rows" /> when it differs from its classified outcome, for example a
    /// row a unique index refused. The import's counts and stored row results follow the report.
    /// </summary>
    /// <remarks>
    /// Call it before <see cref="CommitCheckpointAsync" />. Repeated calls with the same
    /// <see cref="TabularRowOutcome.Skip" /> or <see cref="TabularRowOutcome.Invalid" /> outcome append additional
    /// issues for that row while counting the row once; changing the row's outcome replaces previous reports for that
    /// row. In a unit of work that can replay, call <see cref="ClearReports" /> first in the block, so a replay does
    /// not keep the failed attempt's reports.
    /// </remarks>
    /// <param name="rowNumber">The <see cref="TabularImportRowMatch{TRow}.RowNumber" /> of a row in <see cref="Rows" />.</param>
    /// <param name="outcome">What the commit did with the row.</param>
    /// <param name="code">A stable reason code. Never pass a value from the file.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="rowNumber" /> is not in <see cref="Rows" />, or <paramref name="code" /> is blank, longer than
    /// <see cref="TabularImportFieldLimits.RowResultCodeMaxLength" />, or contains a NUL character or unpaired UTF-16
    /// surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The checkpoint was already recorded, so the report would be lost. A replay that did not call
    /// <see cref="ClearReports" /> first gets this too.
    /// </exception>
    public void Report(int rowNumber, TabularRowOutcome outcome, string? code = null) =>
        Report(rowNumber, outcome, code, column: null);

    /// <summary>
    /// Records an outcome or column-attributed issue for one of <see cref="Rows" />. Repeated calls for the same row
    /// with the same <see cref="TabularRowOutcome.Skip" /> or <see cref="TabularRowOutcome.Invalid" /> outcome append
    /// additional issues ordered by <see cref="TabularImportRowResult.IssueIndex" /> while counting the row once;
    /// changing the row's outcome replaces earlier reports for that row.
    /// </summary>
    /// <param name="rowNumber">The <see cref="TabularImportRowMatch{TRow}.RowNumber" /> of a row in <see cref="Rows" />.</param>
    /// <param name="outcome">What the commit did with the row.</param>
    /// <param name="code">A stable reason code. Never pass a value from the file.</param>
    /// <param name="column">Optional column header or logical field name associated with the issue.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="rowNumber" /> is not in <see cref="Rows" />, or <paramref name="code" /> /
    /// <paramref name="column" /> is blank, exceeds its maximum length, or contains a NUL character or unpaired UTF-16
    /// surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The checkpoint was already recorded, so the report would be lost. A replay that did not call
    /// <see cref="ClearReports" /> first gets this too.
    /// </exception>
    public void Report(int rowNumber, TabularRowOutcome outcome, string? code, string? column)
    {
        Argument.IsInEnum(outcome);

        if (code is not null)
        {
            Argument.IsNotNullOrWhiteSpace(code);
            Argument.HasMaxLength(code, TabularImportFieldLimits.RowResultCodeMaxLength);
            _ValidatePortableText(code, nameof(code), "Reason code");
        }

        if (column is not null)
        {
            Argument.IsNotNullOrWhiteSpace(column);
            Argument.HasMaxLength(column, TabularImportFieldLimits.RowResultColumnMaxLength);
            _ValidatePortableText(column, nameof(column), "Column name");
        }

        _rowNumbers ??= [.. Rows.Select(static row => row.RowNumber)];
        if (!_rowNumbers.Contains(rowNumber))
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"Row {rowNumber} is not in this chunk."),
                nameof(rowNumber)
            );
        }

        if (_reportsClosed)
        {
            throw new InvalidOperationException(
                $"Row {rowNumber.ToString(CultureInfo.InvariantCulture)} was reported after the chunk's checkpoint was recorded, so the report would be lost. Call Report before CommitCheckpointAsync, and call ClearReports first in a unit of work that can replay."
            );
        }

        if (outcome is TabularRowOutcome.Skip or TabularRowOutcome.Invalid)
        {
            if (!_reports.TryGetValue(rowNumber, out var existing) || existing.Outcome != outcome)
            {
                _reports[rowNumber] = new ReportedRowState(
                    outcome,
                    [
                        new TabularImportRowResult
                        {
                            RowNumber = rowNumber,
                            IssueIndex = 0,
                            Outcome = outcome,
                            Column = column,
                            Code = code,
                        },
                    ]
                );
            }
            else
            {
                existing.Results.Add(
                    new TabularImportRowResult
                    {
                        RowNumber = rowNumber,
                        IssueIndex = existing.Results.Count,
                        Outcome = outcome,
                        Column = column,
                        Code = code,
                    }
                );
            }
        }
        else
        {
            _reports[rowNumber] = new ReportedRowState(outcome, []);
        }

        HasUncommittedReports = true;
    }

    /// <summary>Discards every <see cref="Report(int, TabularRowOutcome, string?)" /> made so far, so <see cref="Checkpoint" /> is the classified one again.</summary>
    public void ClearReports()
    {
        _reports.Clear();
        HasUncommittedReports = false;
        _reportsClosed = false;
    }

    /// <summary>
    /// Enlists this chunk's checkpoint, outcome counts, and lease renewal in <paramref name="unitOfWork" /> so the
    /// business writes and import checkpoint commit or roll back atomically.
    /// </summary>
    public async ValueTask CommitCheckpointAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(unitOfWork);

        await _commitCheckpoint(unitOfWork, Checkpoint, cancellationToken).ConfigureAwait(false);
        _MarkRecorded();
    }

    private void _MarkRecorded()
    {
        IsCheckpointCommitted = true;
        HasUncommittedReports = false;
        _reportsClosed = true;
    }

    private TabularImportCheckpoint _ApplyReports()
    {
        var counts = new Dictionary<TabularRowOutcome, int>();
        var resultsByRow = new Dictionary<int, List<TabularImportRowResult>>();
        foreach (var existing in _classifiedCheckpoint.RowResults)
        {
            if (!resultsByRow.TryGetValue(existing.RowNumber, out var list))
            {
                list = [];
                resultsByRow[existing.RowNumber] = list;
            }

            list.Add(existing);
        }

        foreach (var row in Rows)
        {
            if (!_reports.TryGetValue(row.RowNumber, out var report))
            {
                continue;
            }

            counts[row.Outcome] = counts.GetValueOrDefault(row.Outcome) - 1;
            counts[report.Outcome] = counts.GetValueOrDefault(report.Outcome) + 1;

            if (report.Outcome is TabularRowOutcome.Skip or TabularRowOutcome.Invalid)
            {
                resultsByRow[row.RowNumber] = report.Results;
            }
            else
            {
                resultsByRow.Remove(row.RowNumber);
            }
        }

        return _classifiedCheckpoint with
        {
            DeltaNewCount = _classifiedCheckpoint.DeltaNewCount + counts.GetValueOrDefault(TabularRowOutcome.New),
            DeltaUpdateCount =
                _classifiedCheckpoint.DeltaUpdateCount + counts.GetValueOrDefault(TabularRowOutcome.Update),
            DeltaSkipCount = _classifiedCheckpoint.DeltaSkipCount + counts.GetValueOrDefault(TabularRowOutcome.Skip),
            DeltaInvalidCount =
                _classifiedCheckpoint.DeltaInvalidCount + counts.GetValueOrDefault(TabularRowOutcome.Invalid),
            RowResults =
            [
                .. resultsByRow
                    .Values.SelectMany(static list => list)
                    .OrderBy(static result => result.RowNumber)
                    .ThenBy(static result => result.IssueIndex),
            ],
        };
    }

    private static void _ValidatePortableText(string value, string paramName, string label)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\0')
            {
                throw new ArgumentException($"{label} must not contain NUL characters.", paramName);
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw new ArgumentException($"{label} must not contain unpaired surrogates.", paramName);
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw new ArgumentException($"{label} must not contain unpaired surrogates.", paramName);
            }
        }
    }

    private readonly record struct ReportedRowState(TabularRowOutcome Outcome, List<TabularImportRowResult> Results);
}

/// <summary>
/// Domain handler implementing validate-only parsing, key-based classification, and chunked commits for one
/// <see cref="ITabularImportHandler.ImportType" />.
/// </summary>
/// <typeparam name="TRow">The domain import row record type.</typeparam>
public interface ITabularImportHandler<TRow> : ITabularImportHandler
{
    /// <summary>
    /// Validates the parsed file headers before any data row is read, including for zero-row files.
    /// </summary>
    /// <remarks>
    /// Return <see langword="null" /> when the headers are valid, or an <see cref="Error" /> (such as
    /// <see cref="TabularImportsErrors.TabularImportInvalidHeaders" /> or a domain-specific
    /// <see cref="InvalidRequestError" />) to reject the file. During <see cref="ITabularImportPipeline.PreviewAsync" />,
    /// a returned error throws <see cref="TabularException" /> without marking the run as
    /// <see cref="TabularImportStatus.Previewed" />. During <see cref="ITabularImportPipeline.ExecuteConfirmAsync" />,
    /// it settles the run as <see cref="TabularImportStatus.Failed" />. The default implementation accepts any headers.
    /// </remarks>
    ValueTask<Error?> ValidateHeadersAsync(IReadOnlyList<string> headers, CancellationToken cancellationToken) =>
        ValueTask.FromResult<Error?>(null);

    /// <summary>Parses and validates one row using the run's explicit <paramref name="culture" />, without mutating domain state.</summary>
    /// <remarks>
    /// Not called for a row the reader reported an error for, such as an <c>.xlsx</c> formula error cell: the import
    /// counts that row as invalid by itself.
    /// </remarks>
    ValueTask<TabularImportValidationResult<TRow>> ParseAndValidateAsync(
        TabularRow row,
        CultureInfo culture,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Classifies a batch of validated rows against existing domain records into <see cref="TabularRowOutcome.New" />,
    /// <see cref="TabularRowOutcome.Update" />, or <see cref="TabularRowOutcome.Skip" /> without writing domain state.
    /// </summary>
    ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
        IReadOnlyList<TabularImportRowMatch<TRow>> rows,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Commits one chunk of classified rows. Call <see cref="TabularImportChunk{TRow}.CommitCheckpointAsync" /> inside
    /// your <see cref="IUnitOfWork" /> to commit business writes and the import checkpoint in one transaction; if not
    /// called, the pipeline commits the checkpoint autonomously after this method returns. Call
    /// <see cref="TabularImportChunk{TRow}.Report(int, TabularRowOutcome, string?, string?)" /> for a row the commit
    /// refused or skipped.
    /// </summary>
    ValueTask CommitChunkAsync(TabularImportChunk<TRow> chunk, CancellationToken cancellationToken);
}
