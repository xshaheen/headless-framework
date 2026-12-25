// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Messaging;
using Headless.UnitOfWork;

namespace Tests.Stack;

/// <summary>
/// The side effects of a run's work messages, as rows the handler writes inside its inbox transaction. The table has no
/// unique key, so a message applied twice leaves two rows, and it lives in the database under test, so it holds exactly
/// what that database committed. The in-memory ledger cannot tell that: it records a run as complete before the
/// transaction commits, and a server crash can still undo it.
/// </summary>
public sealed class WorkEffects(ChaosStackFixture stack, string run)
{
    private static readonly TimeSpan _PollInterval = TimeSpan.FromMilliseconds(500);
    private int _open;

    /// <summary>Gets how many handlers have written their row in a transaction that has not ended.</summary>
    public int Open => Volatile.Read(ref _open);

    /// <summary>Creates the table; runs on one database share it and keep to their own rows.</summary>
    public async Task CreateTableAsync(CancellationToken cancellationToken)
    {
        await using var connection = stack.CreateStorageConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // False positive: the statement is a constant of the fixture.
        command.CommandText = stack.CreateEffectsTableSql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the message's row in its inbox transaction, then runs <paramref name="work"/> with that transaction open.
    /// </summary>
    public async Task ApplyAsync(
        ConsumeContext<ChaosWork> context,
        Func<Task> work,
        CancellationToken cancellationToken
    )
    {
        var transaction = UnitOfWorkTransactions.RequireTransaction<DbTransaction>(
            context.GetRequiredUnitOfWork(),
            "chaos side effect"
        );
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The inbox transaction has already ended.");

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO chaos_effects (run_id, message_key) VALUES (@run, @key)";
            _AddParameter(command, "@run", run);
            _AddParameter(command, "@key", context.Message.Key);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        Interlocked.Increment(ref _open);

        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    /// <summary>Polls the table until every key of <paramref name="accepted"/> has a row or the time is up.</summary>
    public async Task<WorkEffectCounts> WaitForAsync(
        IReadOnlyCollection<string> accepted,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        // wall-clock: the deadline bounds a real recovery, so it is measured on the monotonic clock
        var started = TimeProvider.System.GetTimestamp();

        while (true)
        {
            var counts = await CountAsync(cancellationToken).ConfigureAwait(false);

            if (accepted.All(counts.ByKey.ContainsKey) || TimeProvider.System.GetElapsedTime(started) >= timeout)
            {
                return counts;
            }

            // real-wait: the rows appear as real hosts retry against the restarted database, which signals nothing
            await Task.Delay(_PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Counts the committed rows of each message of this run.</summary>
    public async Task<WorkEffectCounts> CountAsync(CancellationToken cancellationToken)
    {
        await using var connection = stack.CreateStorageConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT message_key, COUNT(*) FROM chaos_effects WHERE run_id = @run GROUP BY message_key";
        _AddParameter(command, "@run", run);

        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            byKey[reader.GetString(0)] = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
        }

        return new WorkEffectCounts(byKey);
    }

    private static void _AddParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

/// <summary>How many side-effect rows the database committed for each message.</summary>
public sealed record WorkEffectCounts(IReadOnlyDictionary<string, int> ByKey)
{
    private const int _SampleSize = 10;

    /// <summary>Gets the messages applied more than once.</summary>
    public IReadOnlyList<string> Repeated { get; } =
    [.. ByKey.Where(pair => pair.Value > 1).Select(pair => pair.Key).Order(StringComparer.Ordinal)];

    /// <summary>Returns the messages of <paramref name="accepted"/> that were never applied.</summary>
    public IReadOnlyList<string> Missing(IEnumerable<string> accepted) =>
        [.. accepted.Where(key => !ByKey.ContainsKey(key)).Order(StringComparer.Ordinal)];

    /// <summary>The failures of an exactly-once side effect: every accepted message left one row, and none left two.</summary>
    public IEnumerable<string> Violations(IEnumerable<string> accepted)
    {
        if (Missing(accepted) is { Count: > 0 } missing)
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"{missing.Count} accepted message(s) left no committed side effect: {_Sample(missing)}"
            );
        }

        if (Repeated.Count > 0)
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"{Repeated.Count} message(s) committed their side effect more than once: {_Sample(Repeated)}"
            );
        }
    }

    public string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"side effects {ByKey.Count}, repeated {Repeated.Count}");

    private static string _Sample(IReadOnlyList<string> keys) =>
        string.Join(", ", keys.Take(_SampleSize)) + (keys.Count > _SampleSize ? ", ..." : string.Empty);
}
