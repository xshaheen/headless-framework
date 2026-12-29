// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

/// <summary>
/// A SQLite file in rollback-journal mode that another connection is reading. In that mode SQLite commits nothing until
/// the read ends, so the read ends right before the context under test commits a transaction, and starts again right
/// after. A write outside a transaction meets the read.
/// </summary>
/// <remarks>
/// Pass it to <c>AddInterceptors</c> of the context under test. To use this class, link it:
/// <c>&lt;Compile Include="..\SqliteFileBeingRead.cs" Link="SqliteFileBeingRead.cs" /&gt;</c>.
/// </remarks>
internal sealed class SqliteFileBeingRead : DbTransactionInterceptor, IAsyncDisposable
{
    private readonly string? _ownPath;
    private SqliteConnection? _reader;
    private SqliteTransaction? _read;

    /// <summary>Uses a file of its own, and deletes it on dispose.</summary>
    public SqliteFileBeingRead()
    {
        _ownPath = Path.Combine(Path.GetTempPath(), $"headless-sqlite-read-{Guid.NewGuid():N}.db");
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _ownPath,
            Pooling = false,
        }.ConnectionString;
    }

    /// <summary>Uses the caller's file, and leaves it in place on dispose.</summary>
    public SqliteFileBeingRead(string connectionString)
    {
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }

    /// <summary>Starts the read. Create the schema and the rows the test needs first.</summary>
    public async Task StartReadAsync(CancellationToken cancellationToken)
    {
        _reader = new SqliteConnection(ConnectionString);
        await _reader.OpenAsync(cancellationToken);
        await using var command = _reader.CreateCommand();
        // EF Core creates the file in WAL mode, where a read never holds up a commit.
        command.CommandText = "PRAGMA journal_mode = DELETE";
        (await command.ExecuteScalarAsync(cancellationToken)).Should().Be("delete");
        await _BeginReadAsync(_reader, cancellationToken);
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        await _EndReadAsync();

        return result;
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        if (_reader is not null)
        {
            await _BeginReadAsync(_reader, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _EndReadAsync();

        if (_reader is not null)
        {
            await _reader.DisposeAsync();
            _reader = null;
        }

        if (_ownPath is not null)
        {
            File.Delete(_ownPath);
        }
    }

    private async Task _BeginReadAsync(SqliteConnection reader, CancellationToken cancellationToken)
    {
        _read = reader.BeginTransaction(deferred: true);
        await using var command = reader.CreateCommand();
        command.Transaction = _read;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master";
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private async ValueTask _EndReadAsync()
    {
        if (_read is not null)
        {
            await _read.DisposeAsync();
            _read = null;
        }
    }
}
