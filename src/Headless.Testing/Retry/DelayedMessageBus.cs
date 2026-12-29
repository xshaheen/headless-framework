// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Xunit.Sdk;
using Xunit.v3;

namespace Headless.Testing.Retry;

/// <summary>
/// Buffers xUnit messages in memory instead of forwarding them immediately. All buffered
/// messages are flushed to the inner bus when <see cref="Dispose"/> is called. Used by
/// <see cref="RetryTestCaseRunner"/> to suppress intermediate failure messages for retried
/// tests — only the final attempt's messages are forwarded.
/// </summary>
/// <param name="innerBus">The real message bus to flush buffered messages to on disposal.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DelayedMessageBus(IMessageBus innerBus) : IMessageBus
{
    private readonly CancellationTokenSource? _cancellationTokenSource;
    private readonly List<IMessageSinkMessage> _messages = [];
    private bool _disposed;
    private bool _shouldContinue = true;

    internal DelayedMessageBus(IMessageBus innerBus, CancellationTokenSource? cancellationTokenSource)
        : this(innerBus)
    {
        _cancellationTokenSource = cancellationTokenSource;
    }

    /// <summary>
    /// Buffers <paramref name="message"/> for later forwarding. Returns <see langword="false"/> once the bus has been
    /// disposed or the inner bus requested cancellation.
    /// </summary>
    /// <param name="message">The message to buffer.</param>
    /// <returns><see langword="true"/> to continue execution; <see langword="false"/> if disposed or cancelled.</returns>
    public bool QueueMessage(IMessageSinkMessage message)
    {
        lock (_messages)
        {
            if (_disposed)
            {
                return false;
            }

            _messages.Add(message);
        }

        return Volatile.Read(ref _shouldContinue);
    }

    /// <summary>
    /// Flushes all buffered messages to the inner bus once in arrival order. Subsequent calls are no-ops. If the inner
    /// bus returns <see langword="false"/>, the associated cancellation token source is cancelled.
    /// </summary>
    public void Dispose()
    {
        List<IMessageSinkMessage> snapshot;

        lock (_messages)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            snapshot = [.. _messages];
            _messages.Clear();
        }

        foreach (var message in snapshot)
        {
            if (!innerBus.QueueMessage(message))
            {
                Volatile.Write(ref _shouldContinue, false);
                _cancellationTokenSource?.Cancel();
            }
        }
    }
}
