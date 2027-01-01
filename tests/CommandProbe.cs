// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Diagnostics;

namespace Tests;

/// <summary>
/// Runs an action right after the first <c>SELECT</c> that completes on Npgsql or Microsoft.Data.SqlClient, before the
/// code that sent it continues. It listens to the events both drivers publish, so it reaches a store that opens its own
/// connection. A test uses it to commit a rival write between two statements of one operation.
/// </summary>
/// <remarks>
/// It sees every command of the process, so use it only where no other test runs at the same time. To use this class,
/// link it: <c>&lt;Compile Include="..\CommandProbe.cs" Link="CommandProbe.cs" /&gt;</c>.
/// </remarks>
internal sealed class CommandProbe
    : IObserver<DiagnosticListener>,
        IObserver<KeyValuePair<string, object?>>,
        IDisposable
{
    private readonly Func<Task> _action;
    private readonly ActivityListener _npgsql;
    private readonly IDisposable _listeners;
    private IDisposable? _sqlClient;
    private int _fired;
    private string? _commandText;

    public CommandProbe(Func<Task> action)
    {
        _action = action;
        _npgsql = new ActivityListener
        {
            ShouldListenTo = source => source.Name.Equals("Npgsql", StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
                _RunOnce((activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) as string),
        };
        ActivitySource.AddActivityListener(_npgsql);
        _listeners = DiagnosticListener.AllListeners.Subscribe(this);
    }

    /// <summary>Whether the action ran, so a test can tell a passing store from a probe that saw nothing.</summary>
    public bool Fired => Volatile.Read(ref _fired) == 1;

    /// <summary>The text of the command that ran the action, as the store sent it.</summary>
    public string? CommandText => Volatile.Read(ref _commandText);

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name.Equals("SqlClientDiagnosticListener", StringComparison.Ordinal))
        {
            _sqlClient = value.Subscribe(this);
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Key.Equals("Microsoft.Data.SqlClient.WriteCommandAfter", StringComparison.Ordinal))
        {
            var command = value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) as IDbCommand;
            _RunOnce(command?.CommandText);
        }
    }

    public void OnCompleted() { }

    public void OnError(Exception error) { }

    public void Dispose()
    {
        _sqlClient?.Dispose();
        _listeners.Dispose();
        _npgsql.Dispose();
    }

    private void _RunOnce(string? commandText)
    {
        if (
            commandText?.Contains("SELECT", StringComparison.OrdinalIgnoreCase) == true
            && Interlocked.Exchange(ref _fired, 1) == 0
        )
        {
            Volatile.Write(ref _commandText, commandText);
#pragma warning disable VSTHRD002, MA0045 // The drivers call back synchronously, and the point is to hold them until the action ends.
            Task.Run(_action).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, MA0045
        }
    }
}
