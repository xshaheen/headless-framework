// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.DistributedLocks;

namespace Tests.Fakes;

/// <summary>
/// A <see cref="DatabaseConnection"/> double whose only job is to be opened/closed/disposed by the multiplexing engine
/// and identified by the fake strategy. Lifecycle is observed through the underlying <see cref="FakeDbConnection"/>
/// (open/close counters and current state) so a test can assert share-vs-dedicate decisions — for example "only one
/// connection was opened" or "the connection stays open while it still holds locks".
/// </summary>
internal sealed class RecordingDatabaseConnection : DatabaseConnection
{
    private readonly FakeDbConnection _fake;

    private RecordingDatabaseConnection(FakeDbConnection fake, TimeProvider timeProvider)
        : base(fake, isExternallyOwned: false, timeProvider, monitoringCommandTimeoutSeconds: 5)
    {
        _fake = fake;
        Id = Guid.NewGuid();
    }

    /// <summary>
    /// Creates an internally-owned connection that starts <em>closed</em> — matching a real provider's
    /// <c>NpgsqlDataSource.CreateConnection()</c>, so the connection monitor begins in the stopped state and
    /// <c>OpenAsync</c> starts it.
    /// </summary>
    public static RecordingDatabaseConnection CreateClosed(TimeProvider timeProvider)
    {
        var fake = new FakeDbConnection();
        fake.SetState(ConnectionState.Closed);

        return new RecordingDatabaseConnection(fake, timeProvider);
    }

    /// <summary>Stable identity used by the fake strategy to track which connection holds which lock.</summary>
    public Guid Id { get; }

    public int OpenCount => _fake.OpenCount;

    public int CloseCount => _fake.CloseCount;

    public int DisposeCount => _fake.DisposeCount;

    /// <summary>Number of times the engine asked the driver to clear this connection's pool before destroying it.</summary>
    public int PoolClearCount { get; private set; }

    public bool IsOpen => _fake.State == ConnectionState.Open;

    public Func<CancellationToken, Task>? OpenAsyncHandler
    {
        get => _fake.OpenAsyncHandler;
        set => _fake.OpenAsyncHandler = value;
    }

    public Action? CloseHandler
    {
        get => _fake.CloseHandler;
        set => _fake.CloseHandler = value;
    }

    /// <summary>Moves the underlying connection to <see cref="ConnectionState.Broken"/>, as a dropped session does.</summary>
    public void Break()
    {
        _fake.SetState(ConnectionState.Broken);
    }

    public override bool ShouldPrepareCommands => false;

    protected override void ClearPool()
    {
        PoolClearCount++;
    }

    public override bool IsCommandCancellationException(Exception exception)
    {
        return exception is OperationCanceledException;
    }

    public override Task WaitWhileIdleAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
