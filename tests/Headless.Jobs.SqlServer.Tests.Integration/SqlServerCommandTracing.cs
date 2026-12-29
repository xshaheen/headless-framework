// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// Routes SqlClient's diagnostic events to a <see cref="JobsCommandInterceptor" />. The events are process-wide, so
/// each interceptor gets a connection string with an application name of its own, and only that name reaches it.
/// </summary>
internal sealed class SqlServerCommandTracing
    : IObserver<DiagnosticListener>,
        IObserver<KeyValuePair<string, object?>>,
        IDisposable
{
    private const string _EventPrefix = "Microsoft.Data.SqlClient.";

    private readonly ConcurrentDictionary<string, JobsCommandInterceptor> _interceptors = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private readonly Lock _gate = new();
    private IDisposable? _listeners;

    /// <summary>Returns a connection string whose commands and commits reach <paramref name="interceptor" />.</summary>
    public string Trace(string connectionString, JobsCommandInterceptor interceptor)
    {
        lock (_gate)
        {
            _listeners ??= DiagnosticListener.AllListeners.Subscribe(this);
        }

        var applicationName = $"jobs-tests-{Guid.NewGuid():N}";
        _interceptors[applicationName] = interceptor;

        return new SqlConnectionStringBuilder(connectionString) { ApplicationName = applicationName }.ConnectionString;
    }

    public void OnNext(DiagnosticListener value)
    {
        if (string.Equals(value.Name, "SqlClientDiagnosticListener", StringComparison.Ordinal))
        {
            _subscriptions.Add(value.Subscribe(this));
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Value is not { } payload || !value.Key.StartsWith(_EventPrefix, StringComparison.Ordinal))
        {
            return;
        }

        switch (value.Key[_EventPrefix.Length..])
        {
            case "WriteConnectionOpenBefore":
                if (_Read<DbConnection>(payload, "Connection") is { } opening)
                {
                    _Find(opening)?.ConnectionOpening(opening);
                }

                break;
            case "WriteCommandBefore":
                if (_Read<DbCommand>(payload, "Command") is { Connection: { } sending } command)
                {
                    _Find(sending)?.CommandExecuting(command);
                }

                break;
            case "WriteCommandAfter":
                if (_Read<DbCommand>(payload, "Command") is { Connection: { } sent } executed)
                {
                    _Find(sent)?.CommandExecuted(executed);
                }

                break;
            case "WriteTransactionCommitBefore":
                if (_Read<DbConnection>(payload, "Connection") is { } committing)
                {
                    _Find(committing)?.CommitStarting();
                }

                break;
            case "WriteTransactionCommitAfter":
                if (_Read<DbConnection>(payload, "Connection") is { } committed)
                {
                    _Find(committed)?.Committed();
                }

                break;
            default:
                break;
        }
    }

    public void OnCompleted() { }

    public void OnError(Exception error) { }

    public void Dispose()
    {
        _listeners?.Dispose();

        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }

    private static T? _Read<T>(object payload, string property)
        where T : class => payload.GetType().GetProperty(property)?.GetValue(payload) as T;

    private JobsCommandInterceptor? _Find(DbConnection connection)
    {
        var applicationName = new SqlConnectionStringBuilder(connection.ConnectionString).ApplicationName;

        return _interceptors.GetValueOrDefault(applicationName);
    }
}
