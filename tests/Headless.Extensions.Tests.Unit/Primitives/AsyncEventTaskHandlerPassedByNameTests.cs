// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Primitives;

// Without a higher priority on the token and sender overloads these calls do not compile (CS0121), so they live apart
// from the cases that fail at run time.
public sealed class AsyncEventTaskHandlerPassedByNameTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_token_form_when_the_name_also_returns_a_task(bool throughInterface)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.TaskOrToken)
            : asyncEvent.AddHandler(handler.TaskOrToken);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((null, args, raised.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_sender_form_when_the_name_also_returns_a_task(bool throughInterface)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.TaskOrSender)
            : asyncEvent.AddHandler(handler.TaskOrSender);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((this, args, raised.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_token_form_when_the_name_also_returns_a_task_with_result(bool throughInterface)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.TaskWithResultOrToken)
            : asyncEvent.AddHandler(handler.TaskWithResultOrToken);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((null, args, raised.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_sender_form_when_the_name_also_returns_a_task_with_result(bool throughInterface)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.TaskWithResultOrSender)
            : asyncEvent.AddHandler(handler.TaskWithResultOrSender);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((this, args, raised.Token));
    }

    private sealed class TestEventArgs : EventArgs;

    private sealed class Handler
    {
        // The form that takes only the event records no token.
        public List<(object? Sender, TestEventArgs Args, CancellationToken? Token)> Calls { get; } = [];

        public Task TaskOrToken(TestEventArgs args)
        {
            _Record(sender: null, args, cancellationToken: null);
            return Task.CompletedTask;
        }

        public ValueTask TaskOrToken(TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender: null, args, cancellationToken);
            return default;
        }

        public Task TaskOrSender(TestEventArgs args)
        {
            _Record(sender: null, args, cancellationToken: null);
            return Task.CompletedTask;
        }

        public ValueTask TaskOrSender(object sender, TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender, args, cancellationToken);
            return default;
        }

        public Task<bool> TaskWithResultOrToken(TestEventArgs args)
        {
            _Record(sender: null, args, cancellationToken: null);
            return Task.FromResult(true);
        }

        public ValueTask TaskWithResultOrToken(TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender: null, args, cancellationToken);
            return default;
        }

        public Task<bool> TaskWithResultOrSender(TestEventArgs args)
        {
            _Record(sender: null, args, cancellationToken: null);
            return Task.FromResult(true);
        }

        public ValueTask TaskWithResultOrSender(object sender, TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender, args, cancellationToken);
            return default;
        }

        private void _Record(object? sender, TestEventArgs args, CancellationToken? cancellationToken) =>
            Calls.Add((sender, args, cancellationToken));
    }
}
