// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Runs test work just before the job store sends one of its own statements. Microsoft.Data.Sqlite publishes no command
/// events, so the hook wraps the connections the store opens. The work gets the statement's underlying command, so it
/// can write on the same connection and transaction.
/// </summary>
internal sealed class SqliteStatementHook
{
    private Func<string, bool>? _matches;
    private Action<DbCommand>? _work;

    public bool Fired { get; private set; }

    /// <summary>Runs <paramref name="work" /> before the next statement whose text matches, once.</summary>
    public void Arm(Func<string, bool> matches, Action<DbCommand> work)
    {
        _matches = matches;
        _work = work;
        Fired = false;
    }

    /// <summary>Wraps the connections of the store <paramref name="services" /> already registers.</summary>
    public void Register(IServiceCollection services)
    {
        var descriptor = services.Single(x => x.ServiceType == typeof(RelationalJobsStorage));
        var create = descriptor.ImplementationFactory!;

        services.Remove(descriptor);
        services.AddSingleton(provider =>
        {
            var storage = (RelationalJobsStorage)create(provider);
            var open = storage.CreateConnection;

            return storage with
            {
                CreateConnection = () => new Connection(open(), this),
            };
        });
    }

    private void _Before(DbCommand command)
    {
        if (_work is not { } work || !_matches!(command.CommandText))
        {
            return;
        }

        // Cleared first, so a statement the work itself sends through the store does not run it again.
        _work = null;
        work(command);
        Fired = true;
    }

    private sealed class Connection(DbConnection inner, SqliteStatementHook hook) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value;
        }

        public override string Database => inner.Database;

        public override string DataSource => inner.DataSource;

        public override string ServerVersion => inner.ServerVersion;

        public override ConnectionState State => inner.State;

        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);

        public override void Open() => inner.Open();

        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);

        public override void Close() => inner.Close();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            inner.BeginTransaction(isolationLevel);

        protected override DbCommand CreateDbCommand() => new Command(inner.CreateCommand(), this, hook);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }

    private sealed class Command(DbCommand inner, DbConnection connection, SqliteStatementHook hook) : DbCommand
    {
        [AllowNull]
        public override string CommandText
        {
            get => inner.CommandText;
#pragma warning disable CA2100 // Passes the store's own statement through.
            set => inner.CommandText = value;
#pragma warning restore CA2100
        }

        public override int CommandTimeout
        {
            get => inner.CommandTimeout;
            set => inner.CommandTimeout = value;
        }

        public override CommandType CommandType
        {
            get => inner.CommandType;
            set => inner.CommandType = value;
        }

        public override bool DesignTimeVisible
        {
            get => inner.DesignTimeVisible;
            set => inner.DesignTimeVisible = value;
        }

        public override UpdateRowSource UpdatedRowSource
        {
            get => inner.UpdatedRowSource;
            set => inner.UpdatedRowSource = value;
        }

        protected override DbConnection? DbConnection
        {
            get => connection;
            set => throw new NotSupportedException("A store command keeps the connection that created it.");
        }

        protected override DbParameterCollection DbParameterCollection => inner.Parameters;

        protected override DbTransaction? DbTransaction
        {
            get => inner.Transaction;
            set => inner.Transaction = value;
        }

        public override void Cancel() => inner.Cancel();

        public override void Prepare() => inner.Prepare();

        protected override DbParameter CreateDbParameter() => inner.CreateParameter();

        public override int ExecuteNonQuery()
        {
            hook._Before(inner);

            return inner.ExecuteNonQuery();
        }

        public override object? ExecuteScalar()
        {
            hook._Before(inner);

            return inner.ExecuteScalar();
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            hook._Before(inner);

            return inner.ExecuteReader(behavior);
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            hook._Before(inner);

            return inner.ExecuteNonQueryAsync(cancellationToken);
        }

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            hook._Before(inner);

            return inner.ExecuteScalarAsync(cancellationToken);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken
        )
        {
            hook._Before(inner);

            return inner.ExecuteReaderAsync(behavior, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
