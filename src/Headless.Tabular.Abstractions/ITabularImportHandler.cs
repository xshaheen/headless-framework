// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Tabular;

/// <summary>Non-generic base contract for registered tabular import handlers.</summary>
[PublicAPI]
public interface ITabularImportHandler
{
    /// <summary>Unique logical name identifying this import type (for example, <c>"catalog.products"</c>).</summary>
    string ImportType { get; }
}

/// <summary>Result of parsing and validating one raw tabular row into a typed record.</summary>
/// <typeparam name="TRow">The domain import row record type.</typeparam>
[PublicAPI]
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
[PublicAPI]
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
[PublicAPI]
public sealed class TabularImportChunk<TRow>
{
    private readonly Func<IUnitOfWork, TabularImportCheckpoint, CancellationToken, ValueTask> _commitCheckpoint;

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
        Checkpoint = checkpoint;
        _commitCheckpoint = commitCheckpoint;
    }

    /// <summary>Gets the import run snapshot.</summary>
    public TabularImportRun Run { get; }

    /// <summary>Gets the classified valid rows in this chunk (in ascending <see cref="TabularImportRowMatch{TRow}.RowNumber" /> order).</summary>
    public IReadOnlyList<TabularImportRowMatch<TRow>> Rows { get; }

    /// <summary>Gets the checkpoint metadata for this chunk.</summary>
    public TabularImportCheckpoint Checkpoint { get; }

    /// <summary>Gets whether <see cref="CommitCheckpointAsync" /> was already called inside the handler's unit of work.</summary>
    public bool IsCheckpointCommitted { get; private set; }

    /// <summary>
    /// Enlists this chunk's checkpoint, outcome counts, and lease renewal in <paramref name="unitOfWork" /> so the
    /// business writes and import checkpoint commit or roll back atomically.
    /// </summary>
    public async ValueTask CommitCheckpointAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(unitOfWork);

        await _commitCheckpoint(unitOfWork, Checkpoint, cancellationToken).ConfigureAwait(false);
        IsCheckpointCommitted = true;
    }
}

/// <summary>
/// Domain handler implementing validate-only parsing, key-based classification, and chunked commits for one
/// <see cref="ITabularImportHandler.ImportType" />.
/// </summary>
/// <typeparam name="TRow">The domain import row record type.</typeparam>
[PublicAPI]
public interface ITabularImportHandler<TRow> : ITabularImportHandler
{
    /// <summary>Parses and validates one row using the run's explicit <paramref name="culture" />, without mutating domain state.</summary>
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
    /// called, the pipeline commits the checkpoint autonomously after this method returns.
    /// </summary>
    ValueTask CommitChunkAsync(TabularImportChunk<TRow> chunk, CancellationToken cancellationToken);
}
