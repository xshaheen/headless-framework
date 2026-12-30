// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// Counts the commands SqlClient sends in the async flow that created the counter, and the server round trips their
/// connections make from the first command on. A command batch counts once.
/// </summary>
internal sealed class SqlServerCommandCounter
    : IObserver<DiagnosticListener>,
        IObserver<KeyValuePair<string, object?>>,
        IDisposable
{
    // The events are process-wide; the flow tells this counter's commands from those of tests that run in parallel.
    private static readonly AsyncLocal<SqlServerCommandCounter?> _Current = new();

    private readonly HashSet<SqlConnection> _connections = [];
    private readonly Lock _sync = new();
    private readonly IDisposable _listeners;
    private IDisposable? _sqlClient;
    private int _commands;

    public SqlServerCommandCounter()
    {
        _Current.Value = this;
        _listeners = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public int Commands => Volatile.Read(ref _commands);

    public long RoundTrips
    {
        get
        {
            lock (_sync)
            {
                return _connections.Sum(static connection =>
                    connection.RetrieveStatistics()["ServerRoundtrips"] is long trips
                        ? trips
                        : throw new InvalidOperationException("SqlClient statistics carry no round trips.")
                );
            }
        }
    }

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name.Equals("SqlClientDiagnosticListener", StringComparison.Ordinal))
        {
            _sqlClient = value.Subscribe(this);
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (
            _Current.Value != this
            || !value.Key.Equals("Microsoft.Data.SqlClient.WriteCommandBefore", StringComparison.Ordinal)
            || value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is not SqlCommand command
        )
        {
            return;
        }

        Interlocked.Increment(ref _commands);
        lock (_sync)
        {
            if (_connections.Add(command.Connection))
            {
                command.Connection.StatisticsEnabled = true;
            }
        }
    }

    public void OnCompleted() { }

    public void OnError(Exception error) { }

    public void Dispose()
    {
        _Current.Value = null;
        _sqlClient?.Dispose();
        _listeners.Dispose();
    }
}
