// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;

namespace Tests;

public sealed class HeadlessTestServerReadinessCheckTests : TestBase
{
    private HeadlessTestServer<Program>? _server;

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_cancel_cancellable_readiness_check_when_timeout_elapses()
    {
        var tokenObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _server = new HeadlessTestServer<Program>();
        _server.AddReadinessCheck(
            async (_, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    tokenObserved.TrySetResult(cancellationToken.IsCancellationRequested);
                    throw;
                }
            },
            timeout: TimeSpan.FromMilliseconds(50)
        );

        var act = async () => await _server.InitializeAsync().Bounded();

        await act.Should().ThrowExactlyAsync<TimeoutException>().WithMessage("Readiness check timed out after*");
        (await tokenObserved.Task.Bounded()).Should().BeTrue();
    }
}
