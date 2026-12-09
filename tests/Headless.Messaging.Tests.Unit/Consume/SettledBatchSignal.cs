// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Processor;
using Headless.Messaging.Retry;

namespace Tests.Consume;

/// <summary>
/// Runs the real batch executor and signals each batch or retry it finished, rows settled and circuit told, so a test
/// asserts the outcome instead of waiting on time.
/// </summary>
internal sealed class SettledBatchSignal(BatchSubscribeExecutor inner) : IConsumeBatchExecutor
{
    private readonly Lock _gate = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];
    private int _finished;

    public Task WhenFinishedAsync(int count)
    {
        lock (_gate)
        {
            if (_finished >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, signal));
            return signal.Task;
        }
    }

    public async ValueTask ExecuteAsync(ClosedConsumeBatch batch, CancellationToken cancellationToken)
    {
        try
        {
            await inner.ExecuteAsync(batch, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _Finished();
        }
    }

    public async ValueTask ExecuteRetryAsync(
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        IServiceProvider dispatchServices,
        RetryExecutionState executionState,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await inner
                .ExecuteRetryAsync(message, descriptor, dispatchServices, executionState, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _Finished();
        }
    }

    private void _Finished()
    {
        lock (_gate)
        {
            _finished++;
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_finished >= _waiters[i].Count)
                {
                    _waiters[i].Signal.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }
        }
    }
}
