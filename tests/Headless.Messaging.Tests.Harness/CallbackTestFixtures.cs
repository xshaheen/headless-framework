// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Primitives;

namespace Tests;

public sealed class MessageCollector<TMessage> : IConsume<TMessage>
    where TMessage : class
{
    private readonly ConcurrentQueue<ConsumeContext<TMessage>> _receivedContexts = new();
    private readonly Lock _lock = new();
    private TaskCompletionSource<bool> _arrivedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyCollection<ConsumeContext<TMessage>> ReceivedContexts => _receivedContexts;

    public IReadOnlyCollection<TMessage> ReceivedMessages =>
        _receivedContexts.Select(context => context.Message).ToArray();

    public ValueTask<Result> ConsumeAsync(ConsumeContext<TMessage> context, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _receivedContexts.Enqueue(context);
            _arrivedTcs.TrySetResult(true);
            _arrivedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return ValueTask.FromResult(Result.Success);
    }

    public async Task<bool> WaitForCountAsync(
        int count,
        TimeSpan timeout,
        CancellationToken cancellationToken = default
    )
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            while (true)
            {
                Task waitTask;

                lock (_lock)
                {
                    if (_receivedContexts.Count >= count)
                    {
                        return true;
                    }

                    waitTask = _arrivedTcs.Task;
                }

                await waitTask.WaitAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _receivedContexts.Clear();
            _arrivedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}

public sealed record CallbackRequestMessage(string Id, CallbackRequestMode Mode)
{
    public static readonly SignalTopic<CallbackRequestMessage> Topic = new("callback-request");
}

public enum CallbackRequestMode
{
    Normal,
    Rewrite,
    Remove,
    TypedNull,
    HeadersOnly,
}

public sealed record CallbackQueueRequestMessage(string Id, bool ReturnDeclaredContract = false)
{
    public static readonly SignalTopic<CallbackQueueRequestMessage> Topic = new("callback-queue-request");
}

public sealed record CallbackFailureRequestMessage(string Id)
{
    public static readonly SignalTopic<CallbackFailureRequestMessage> Topic = new("callback-failure-request");
}

public sealed record FanOutRequestMessage(string Id)
{
    public static readonly SignalTopic<FanOutRequestMessage> Topic = new("fanout-request");
}

public sealed record IsolationRequestMessage(string Id)
{
    public static readonly SignalTopic<IsolationRequestMessage> Topic = new("isolation-request");
}

public sealed record ChainRequestMessage(string Id)
{
    public static readonly SignalTopic<ChainRequestMessage> Topic = new("chain-request");
}

public sealed record CallbackResponse(string RequestId, string SourceIntent)
{
    public static readonly SignalTopic<CallbackResponse> Topic = new("callback-response");
}

public interface ICallbackResponseContract
{
    string RequestId { get; }

    string SourceIntent { get; }
}

public sealed record ConcreteCallbackResponse(string RequestId, string SourceIntent) : ICallbackResponseContract
{
    public static readonly SignalTopic<ConcreteCallbackResponse> Topic = new("callback-contract-response");
}

public sealed record RewrittenCallbackResponse(string RequestId)
{
    public static readonly SignalTopic<RewrittenCallbackResponse> Topic = new("rewritten-callback-response");
}

public sealed record FanOutResponse(string RequestId, string Consumer)
{
    public static readonly SignalTopic<FanOutResponse> Topic = new("fanout-response");
}

public sealed record IsolationKeepResponse(string RequestId)
{
    public static readonly SignalTopic<IsolationKeepResponse> Topic = new("isolation-callback");
}

public sealed record IsolationRewriteResponse(string RequestId)
{
    public static readonly SignalTopic<IsolationRewriteResponse> Topic = new("isolation-rewritten-callback");
}

public sealed record ChainIntermediateResponse(string RequestId)
{
    public static readonly SignalTopic<ChainIntermediateResponse> Topic = new("chain-intermediate-callback");
}

public sealed record ChainFinalResponse(string RequestId)
{
    public static readonly SignalTopic<ChainFinalResponse> Topic = new("chain-final-callback");
}

public sealed class CallbackRequestConsumer : IConsume<CallbackRequestMessage>
{
    private readonly Lock _lock = new();
    private bool _attempted;
    private TaskCompletionSource<bool> _attemptTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<CallbackRequestMessage> context,
        CancellationToken cancellationToken
    )
    {
        switch (context.Message.Mode)
        {
            case CallbackRequestMode.Rewrite:
                context.SetResponseDestination("rewritten-callback-response");
                context.SetResponse(new RewrittenCallbackResponse(context.Message.Id));
                break;
            case CallbackRequestMode.Remove:
                context.SuppressResponse();
                context.SetResponse(new CallbackResponse(context.Message.Id, context.Lane.ToString()));
                break;
            case CallbackRequestMode.TypedNull:
                context.SetResponse<CallbackResponse>(null!);
                break;
            case CallbackRequestMode.HeadersOnly:
                break;
            default:
                context.SetResponse(new CallbackResponse(context.Message.Id, context.Lane.ToString()));
                break;
        }

        lock (_lock)
        {
            _attempted = true;
            _attemptTcs.TrySetResult(true);
            _attemptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return ValueTask.FromResult(Result.Success);
    }

    public async Task<bool> WaitForAttemptAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            Task waitTask;

            lock (_lock)
            {
                // Observe-before-subscribe guard: if the attempt already fired (and swapped the TCS) before
                // the caller entered, return immediately instead of awaiting the fresh, never-signaled TCS.
                if (_attempted)
                {
                    return true;
                }

                waitTask = _attemptTcs.Task;
            }

            await waitTask.WaitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _attempted = false;
            _attemptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}

public sealed class CallbackQueueRequestConsumer : IConsume<CallbackQueueRequestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<CallbackQueueRequestMessage> context,
        CancellationToken cancellationToken
    )
    {
        if (context.Message.ReturnDeclaredContract)
        {
            context.SetResponse<ICallbackResponseContract>(
                new ConcreteCallbackResponse(context.Message.Id, context.Lane.ToString())
            );
        }
        else
        {
            context.SetResponse(new CallbackResponse(context.Message.Id, context.Lane.ToString()));
        }

        return ValueTask.FromResult(Result.Success);
    }
}

public sealed record CallbackPublishSnapshot<TMessage>(
    Type DeclaredMessageType,
    Type ConcreteMessageType,
    TMessage? Content,
    MessageLane Lane
);

public sealed class CallbackPublishRecorder<TMessage>
    where TMessage : class
{
    private readonly ConcurrentQueue<CallbackPublishSnapshot<TMessage>> _snapshots = new();

    public IReadOnlyCollection<CallbackPublishSnapshot<TMessage>> Snapshots => _snapshots;

    public void Record(PublishContext<TMessage> context)
    {
        _snapshots.Enqueue(
            new CallbackPublishSnapshot<TMessage>(
                context.MessageType,
                context.ConcreteMessageType,
                context.Content,
                context.Lane
            )
        );
    }

    public void Clear()
    {
        _snapshots.Clear();
    }
}

public sealed class CallbackPublishMiddleware<TMessage>(CallbackPublishRecorder<TMessage> recorder)
    : IPublishMiddleware<PublishContext<TMessage>>
    where TMessage : class
{
    public ValueTask InvokeAsync(
        PublishContext<TMessage> context,
        PublishNext next,
        CancellationToken cancellationToken
    )
    {
        recorder.Record(context);
        return next(cancellationToken);
    }
}

public sealed class CallbackFailureRequestConsumer : IConsume<CallbackFailureRequestMessage>
{
    private readonly Lock _lock = new();
    private bool _attempted;
    private TaskCompletionSource<bool> _attemptTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<CallbackFailureRequestMessage> context,
        CancellationToken cancellationToken
    )
    {
        lock (_lock)
        {
            _attempted = true;
            _attemptTcs.TrySetResult(true);
            _attemptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        context.SetResponse(new UnserializableCallbackResponse(context.Message.Id));
        return ValueTask.FromResult(Result.Success);
    }

    public async Task<bool> WaitForAttemptAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            Task waitTask;

            lock (_lock)
            {
                // Observe-before-subscribe guard: if the attempt already fired (and swapped the TCS) before
                // the caller entered, return immediately instead of awaiting the fresh, never-signaled TCS.
                if (_attempted)
                {
                    return true;
                }

                waitTask = _attemptTcs.Task;
            }

            await waitTask.WaitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _attempted = false;
            _attemptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}

public sealed class FanOutConsumerA : IConsume<FanOutRequestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<FanOutRequestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponse(new FanOutResponse(context.Message.Id, "A"));
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class FanOutConsumerB : IConsume<FanOutRequestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<FanOutRequestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponse(new FanOutResponse(context.Message.Id, "B"));
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class IsolationKeepConsumer : IConsume<IsolationRequestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<IsolationRequestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponse(new IsolationKeepResponse(context.Message.Id));
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class IsolationRewriteConsumer : IConsume<IsolationRequestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<IsolationRequestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponseDestination("isolation-rewritten-callback");
        context.SetResponse(new IsolationRewriteResponse(context.Message.Id));
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class ChainRequestConsumer : IConsume<ChainRequestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<ChainRequestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponseCallbackName("chain-final-callback");
        context.SetResponse(new ChainIntermediateResponse(context.Message.Id));
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class ChainIntermediateConsumer : IConsume<ChainIntermediateResponse>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<ChainIntermediateResponse> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponse(new ChainFinalResponse(context.Message.RequestId));
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed record UnserializableCallbackResponse(string RequestId)
{
    public string ThrowingValue => throw new InvalidOperationException("Callback response cannot serialize.");
}
