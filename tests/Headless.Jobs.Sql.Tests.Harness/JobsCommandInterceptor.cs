// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Net.Sockets;

namespace Tests;

/// <summary>
/// Observes, and can fail, what one host's job store sends on its own connections. A fixture wires it to the events its
/// driver publishes, so it sees every statement the store runs. The hooks run synchronously on the calling flow.
/// </summary>
/// <remarks>
/// Throwing from <see cref="CommandExecuting" /> stops the statement from being sent. <see cref="CommandExecuted" />
/// must not throw: SqlClient never completes a call whose after-command event threw.
/// </remarks>
public class JobsCommandInterceptor
{
    /// <summary>A connection is about to open. Only SqlClient publishes it.</summary>
    public virtual void ConnectionOpening(DbConnection connection) { }

    public virtual void CommandExecuting(DbCommand command) { }

    public virtual void CommandExecuted(DbCommand command) { }

    /// <summary>A commit is about to be sent. Only SqlClient publishes it; throwing leaves the transaction uncommitted.</summary>
    public virtual void CommitStarting() { }

    /// <summary>The server confirmed a commit; throwing loses that answer.</summary>
    public virtual void Committed() { }

    /// <summary>Runs test work from a hook, holding the store's statement until the work ends.</summary>
    protected static void Hold(Func<Task> work)
    {
#pragma warning disable VSTHRD002, MA0045 // The drivers call back synchronously, and the point is to hold them until the work ends.
        Task.Run(work).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, MA0045
    }
}

/// <summary>Forwards every hook to several interceptors, in order.</summary>
public sealed class JobsCommandInterceptors(params JobsCommandInterceptor[] interceptors) : JobsCommandInterceptor
{
    public override void ConnectionOpening(DbConnection connection)
    {
        foreach (var interceptor in interceptors)
        {
            interceptor.ConnectionOpening(connection);
        }
    }

    public override void CommandExecuting(DbCommand command)
    {
        foreach (var interceptor in interceptors)
        {
            interceptor.CommandExecuting(command);
        }
    }

    public override void CommandExecuted(DbCommand command)
    {
        foreach (var interceptor in interceptors)
        {
            interceptor.CommandExecuted(command);
        }
    }

    public override void CommitStarting()
    {
        foreach (var interceptor in interceptors)
        {
            interceptor.CommitStarting();
        }
    }

    public override void Committed()
    {
        foreach (var interceptor in interceptors)
        {
            interceptor.Committed();
        }
    }
}

/// <summary>Records the text of every statement the store runs.</summary>
public sealed class JobsCommandRecorder : JobsCommandInterceptor
{
    private readonly ConcurrentQueue<string> _statements = new();

    public IReadOnlyList<string> Statements => [.. _statements];

    public void Clear() => _statements.Clear();

    public override void CommandExecuting(DbCommand command) => _statements.Enqueue(command.CommandText);
}

/// <summary>
/// A lost connection, as a driver reports it: transient before a commit, and of unknown outcome once a commit was sent.
/// </summary>
public sealed class JobsInjectedFault : DbException
{
    public JobsInjectedFault()
        : base("The injected connection fault.", new SocketException((int)SocketError.ConnectionReset)) { }

    private JobsInjectedFault(string sqlState)
        : base("The injected serialization failure.")
    {
        SqlState = sqlState;
    }

    public override string? SqlState { get; }

    public override bool IsTransient => true;

    /// <summary>A commit the server answered with a serialization failure, so it did not commit.</summary>
    public static JobsInjectedFault Refused() => new("40001");
}

/// <summary>
/// Fails the commits of the armed window, either before the server commits or after it did.
/// <see cref="IJobsCoordinationFixture.ArmCommitFaultAsync" /> arms it, because a driver that publishes no
/// before-commit event needs the server to refuse the commit instead.
/// </summary>
public sealed class JobsCommitFault(bool afterCommit, bool lostReply = false) : JobsCommandInterceptor
{
    private int _attempts;

    public bool AfterCommit { get; } = afterCommit;

    /// <summary>
    /// Whether the client loses the server's answer, so it cannot tell the outcome. A commit that failed before the
    /// server applied it is otherwise answered with a refusal.
    /// </summary>
    public bool LosesReply { get; } = afterCommit || lostReply;

    public bool Armed { get; set; }

    /// <summary>Commits this client failed. A refusal by the server is counted by the fixture.</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    public override void CommitStarting()
    {
        if (Armed && !AfterCommit)
        {
            Interlocked.Increment(ref _attempts);

            throw LosesReply ? new JobsInjectedFault() : JobsInjectedFault.Refused();
        }
    }

    public override void Committed()
    {
        if (Armed && AfterCommit)
        {
            Interlocked.Increment(ref _attempts);

            throw new JobsInjectedFault();
        }
    }
}

/// <summary>
/// Fails the first statement that follows a write in the armed window, once. The write has then run inside a
/// transaction that has not committed, so the store must undo it and run the whole operation again.
/// </summary>
public sealed class JobsTransientFaultAfterWrite : JobsCommandInterceptor
{
    private readonly HashSet<DbConnection> _writers = [with(ReferenceEqualityComparer.Instance)];
    private bool _written;
    private bool _failed;

    public bool Armed { get; set; }

    /// <summary>How many times the fault was raised.</summary>
    public int Failures => _failed ? 1 : 0;

    /// <summary>The connections that ran a write while armed; each attempt of an operation opens its own.</summary>
    public int Attempts
    {
        get
        {
            lock (_writers)
            {
                return _writers.Count;
            }
        }
    }

    /// <summary>Runs as the fault is raised, so a test can change what a retry must not carry over.</summary>
    public Action? OnFault { get; set; }

    public override void CommandExecuting(DbCommand command)
    {
        if (!Armed)
        {
            return;
        }

        lock (_writers)
        {
            if (_written && !_failed)
            {
                _failed = true;
                OnFault?.Invoke();

                throw new JobsInjectedFault();
            }

            if (SqlStatementKind.IsWrite(command.CommandText))
            {
                _written = true;
                _writers.Add(command.Connection!);
            }
        }
    }
}

/// <summary>Fails the first statement that matches, once armed, before it is sent.</summary>
public sealed class JobsCommandFault(Func<DbCommand, bool> matches, Func<Exception> createFailure)
    : JobsCommandInterceptor
{
    private int _state;

    public bool Fired => Volatile.Read(ref _state) == 2;

    public void Arm() => Volatile.Write(ref _state, 1);

    public override void CommandExecuting(DbCommand command)
    {
        if (Volatile.Read(ref _state) == 1 && matches(command) && Interlocked.CompareExchange(ref _state, 2, 1) == 1)
        {
            throw createFailure();
        }
    }
}

/// <summary>Holds the next statement that matches, once armed, while other work runs to completion.</summary>
/// <remarks>The work runs without the caller's execution context, so it takes on none of its ambient state.</remarks>
public sealed class JobsCommandRace(Func<DbCommand, bool> matches) : JobsCommandInterceptor
{
    private Func<CancellationToken, Task>? _work;
    private int _fired;

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public void Arm(Func<CancellationToken, Task> work)
    {
        Volatile.Write(ref _fired, 0);
        Volatile.Write(ref _work, work);
    }

    public override void CommandExecuting(DbCommand command)
    {
        if (
            Volatile.Read(ref _work) is { } work
            && matches(command)
            && Interlocked.CompareExchange(ref _work, null, work) == work
        )
        {
            Volatile.Write(ref _fired, 1);

            using (ExecutionContext.SuppressFlow())
            {
                Hold(() => work(CancellationToken.None));
            }
        }
    }
}

internal static class JobsCommandExtensions
{
    /// <summary>
    /// Whether a parameter carries <paramref name="id" />, alone or inside an id list, which PostgreSQL binds as an
    /// array and SQL Server as JSON text.
    /// </summary>
    public static bool Binds(this DbCommand command, Guid id)
    {
        return command
            .Parameters.Cast<DbParameter>()
            .Any(parameter =>
                parameter.Value switch
                {
                    Guid value => value == id,
                    IEnumerable<Guid> values => values.Contains(id),
                    string text => text.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase),
                    _ => false,
                }
            );
    }
}
