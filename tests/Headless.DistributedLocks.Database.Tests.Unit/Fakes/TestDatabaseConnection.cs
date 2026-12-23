// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;

namespace Tests.Fakes;

/// <summary>
/// Concrete <see cref="DatabaseConnection"/> over a <see cref="FakeDbConnection"/> for exercising
/// <c>ConnectionMonitor</c> in isolation. The monitor's probe query runs on the fake connection, and
/// <see cref="WaitWhileIdleHandler"/> stands in for the wait between probes.
/// </summary>
internal sealed class TestDatabaseConnection(
    FakeDbConnection connection,
    TimeProvider timeProvider,
    int monitoringCommandTimeoutSeconds
) : DatabaseConnection(connection, isExternallyOwned: false, timeProvider, monitoringCommandTimeoutSeconds)
{
    public FakeDbConnection Fake { get; } = connection;

    public override bool ShouldPrepareCommands => false;

    protected override void ClearPool() { }

    public override bool IsCommandCancellationException(Exception exception)
    {
        return exception is OperationCanceledException;
    }

    /// <summary>
    /// The monitor's idle wait. Returns at once by default, so the monitor goes straight to its probe query; a test sets
    /// it to hold the wait open.
    /// </summary>
    public Func<CancellationToken, Task>? WaitWhileIdleHandler { get; set; }

    public override Task WaitWhileIdleAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        return WaitWhileIdleHandler?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }
}
