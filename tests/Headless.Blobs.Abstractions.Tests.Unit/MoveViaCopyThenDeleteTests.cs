// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Pins every branch of <see cref="BlobStorageHelpers.MoveViaCopyThenDeleteAsync"/> — the single shared
/// copy-then-delete move flow used by the AWS, Azure, file-system, and SFTP providers. Each test wires pure
/// delegates with local counters (no mocking framework) and asserts exactly which delegates ran, the return
/// value or rethrown exception identity, and which token each delegate received.
/// </summary>
public sealed class MoveViaCopyThenDeleteTests : TestBase
{
    private static void _UnexpectedInvocation(string callbackName)
    {
        false.Should().BeTrue("{0} must not be invoked", callbackName);
    }

    [Fact]
    public async Task should_reject_occupied_destination_without_copying_or_deleting()
    {
        using var cts = new CancellationTokenSource();
        var harness = new MoveHarness { DestinationExists = true };

        var moved = await harness.RunAsync(cts.Token);

        moved.Should().BeFalse();
        harness.DestinationCheckToken.Should().Be(cts.Token);
        harness.CopyCalls.Should().Be(0);
        harness.DeleteCalls.Should().Be(0);
        harness.SourceCheckCalls.Should().Be(0);
        harness.RollbackCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_return_false_without_deleting_source_when_copy_fails()
    {
        using var cts = new CancellationTokenSource();
        var harness = new MoveHarness { CopySucceeds = false };

        var moved = await harness.RunAsync(cts.Token);

        moved.Should().BeFalse();
        harness.CopyToken.Should().Be(cts.Token);
        harness.DeleteCalls.Should().Be(0);
        harness.SourceCheckCalls.Should().Be(0);
        harness.RollbackCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_complete_move_when_source_delete_succeeds()
    {
        using var cts = new CancellationTokenSource();
        var harness = new MoveHarness();

        var moved = await harness.RunAsync(cts.Token);

        moved.Should().BeTrue();
        harness.DeleteToken.Should().Be(cts.Token);
        harness.SourceCheckCalls.Should().Be(0);
        harness.RollbackCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_keep_destination_and_report_success_when_source_delete_returns_false()
    {
        // A false source delete means a concurrent delete raced the move: destination already holds the data.
        var harness = new MoveHarness { DeleteResult = false, SourceExists = false };

        var moved = await harness.RunAsync(AbortToken);

        moved.Should().BeTrue();
        harness.SourceCheckCalls.Should().Be(0);
        harness.RollbackCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_roll_back_destination_and_rethrow_when_source_delete_throws_and_source_intact()
    {
        // Re-check confirms the source is intact, so rolling back cannot lose data and the original exception surfaces.
        using var cts = new CancellationTokenSource();
        var deleteException = new InvalidOperationException("delete failed");
        var harness = new MoveHarness { DeleteException = deleteException, SourceExists = true };

        var act = () => harness.RunAsync(cts.Token).AsTask();

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(deleteException);
        harness.RollbackCalls.Should().Be(1);
        harness.RollbackException.Should().BeSameAs(deleteException);
        harness.SourceCheckToken.Should().Be(CancellationToken.None);
    }

    [Fact]
    public async Task should_keep_destination_and_report_success_when_source_delete_throws_and_source_gone()
    {
        // Delete faulted after removing the source: destination is the sole copy, so keep it and return true.
        var deleteException = new InvalidOperationException("delete failed");
        var harness = new MoveHarness
        {
            DeleteException = deleteException,
            SourceExists = false,
            AllowKeptLog = true,
        };

        var moved = await harness.RunAsync(AbortToken);

        moved.Should().BeTrue();
        harness.RollbackCalls.Should().Be(0);
        harness.KeptLogCalls.Should().Be(1);
        harness.KeptLogException.Should().BeSameAs(deleteException);
        harness.SourceCheckToken.Should().Be(CancellationToken.None);
    }

    [Fact]
    public async Task should_skip_rollback_and_rethrow_delete_exception_when_source_check_fails()
    {
        // Re-check failed so source state is unknown: skip rollback and propagate the original delete exception.
        var deleteException = new InvalidOperationException("delete failed");
        var checkException = new TimeoutException("source check failed");
        var harness = new MoveHarness
        {
            DeleteException = deleteException,
            SourceCheckException = checkException,
            AllowCheckFailedLog = true,
        };

        var act = () => harness.RunAsync(AbortToken).AsTask();

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(deleteException);
        harness.RollbackCalls.Should().Be(0);
        harness.CheckFailedLogCalls.Should().Be(1);
        harness.CheckFailedLogException.Should().BeSameAs(checkException);
        harness.SourceCheckToken.Should().Be(CancellationToken.None);
    }

    private sealed class MoveHarness
    {
        public bool DestinationExists { get; init; }
        public bool CopySucceeds { get; init; } = true;
        public bool DeleteResult { get; init; } = true;
        public Exception? DeleteException { get; init; }
        public bool SourceExists { get; init; } = true;
        public Exception? SourceCheckException { get; init; }
        public bool AllowKeptLog { get; init; }
        public bool AllowCheckFailedLog { get; init; }

        public CancellationToken? DestinationCheckToken { get; private set; }
        public CancellationToken? CopyToken { get; private set; }
        public CancellationToken? DeleteToken { get; private set; }
        public CancellationToken? SourceCheckToken { get; private set; }
        public int CopyCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public int SourceCheckCalls { get; private set; }
        public int RollbackCalls { get; private set; }
        public Exception? RollbackException { get; private set; }
        public int KeptLogCalls { get; private set; }
        public Exception? KeptLogException { get; private set; }
        public int CheckFailedLogCalls { get; private set; }
        public Exception? CheckFailedLogException { get; private set; }

        public ValueTask<bool> RunAsync(CancellationToken cancellationToken)
        {
            return BlobStorageHelpers.MoveViaCopyThenDeleteAsync(
                destinationExistsAsync: ct =>
                {
                    DestinationCheckToken = ct;
                    return ValueTask.FromResult(DestinationExists);
                },
                copyAsync: ct =>
                {
                    CopyCalls++;
                    CopyToken = ct;
                    return ValueTask.FromResult(CopySucceeds);
                },
                deleteSourceAsync: ct =>
                {
                    DeleteCalls++;
                    DeleteToken = ct;
                    return DeleteException is not null
                        ? ValueTask.FromException<bool>(DeleteException)
                        : ValueTask.FromResult(DeleteResult);
                },
                sourceExistsAsync: ct =>
                {
                    SourceCheckCalls++;
                    SourceCheckToken = ct;
                    return SourceCheckException is not null
                        ? ValueTask.FromException<bool>(SourceCheckException)
                        : ValueTask.FromResult(SourceExists);
                },
                rollbackDestinationAsync: e =>
                {
                    RollbackCalls++;
                    RollbackException = e;
                    return ValueTask.CompletedTask;
                },
                logDestinationKeptSourceGone: e =>
                {
                    if (!AllowKeptLog)
                    {
                        _UnexpectedInvocation("logDestinationKeptSourceGone");
                    }

                    KeptLogCalls++;
                    KeptLogException = e;
                },
                logSourceCheckFailed: e =>
                {
                    if (!AllowCheckFailedLog)
                    {
                        _UnexpectedInvocation("logSourceCheckFailed");
                    }

                    CheckFailedLogCalls++;
                    CheckFailedLogException = e;
                },
                cancellationToken: cancellationToken
            );
        }
    }
}
