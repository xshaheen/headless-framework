// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Primitives;

// The handler is passed by name, and that name also has a form that takes only the event. Adding the token or sender
// form to such a name has to select it, or the handler loses the token without a warning.
public sealed class AsyncEventHandlerPassedByNameTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_token_form_when_the_name_also_returns_a_value_task(bool throughInterface)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.ValueTaskOrToken)
            : asyncEvent.AddHandler(handler.ValueTaskOrToken);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((null, args, raised.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_sender_form_when_the_name_also_returns_a_value_task(bool throughInterface)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.ValueTaskOrSender)
            : asyncEvent.AddHandler(handler.ValueTaskOrSender);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((this, args, raised.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_token_form_when_the_name_also_returns_a_value_task_with_result(
        bool throughInterface
    )
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.ValueTaskWithResultOrToken)
            : asyncEvent.AddHandler(handler.ValueTaskWithResultOrToken);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((null, args, raised.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_sender_form_when_the_name_also_returns_a_value_task_with_result(
        bool throughInterface
    )
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.ValueTaskWithResultOrSender)
            : asyncEvent.AddHandler(handler.ValueTaskWithResultOrSender);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((this, args, raised.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_token_form_when_the_name_also_returns_nothing(bool throughInterface)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.VoidOrToken)
            : asyncEvent.AddHandler(handler.VoidOrToken);

        // when
        await asyncEvent.InvokeAsync(this, args, raised.Token);

        // then
        handler.Calls.Should().Equal((null, args, raised.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_sender_form_when_the_name_also_returns_nothing(bool throughInterface)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        IAsyncEvent<TestEventArgs> contract = asyncEvent;
        var handler = new Handler();
        var args = new TestEventArgs();
        using var raised = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = throughInterface
            ? contract.AddHandler(handler.VoidOrSender)
            : asyncEvent.AddHandler(handler.VoidOrSender);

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

        public ValueTask ValueTaskOrToken(TestEventArgs args)
        {
            _Record(sender: null, args, cancellationToken: null);
            return default;
        }

        public ValueTask ValueTaskOrToken(TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender: null, args, cancellationToken);
            return default;
        }

        public ValueTask ValueTaskOrSender(TestEventArgs args)
        {
            _Record(sender: null, args, cancellationToken: null);
            return default;
        }

        public ValueTask ValueTaskOrSender(object sender, TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender, args, cancellationToken);
            return default;
        }

        public ValueTask<bool> ValueTaskWithResultOrToken(TestEventArgs args)
        {
            _Record(sender: null, args, cancellationToken: null);
            return new(true);
        }

        public ValueTask ValueTaskWithResultOrToken(TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender: null, args, cancellationToken);
            return default;
        }

        public ValueTask<bool> ValueTaskWithResultOrSender(TestEventArgs args)
        {
            _Record(sender: null, args, cancellationToken: null);
            return new(true);
        }

        public ValueTask ValueTaskWithResultOrSender(
            object sender,
            TestEventArgs args,
            CancellationToken cancellationToken
        )
        {
            _Record(sender, args, cancellationToken);
            return default;
        }

        public void VoidOrToken(TestEventArgs args) => _Record(sender: null, args, cancellationToken: null);

        public ValueTask VoidOrToken(TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender: null, args, cancellationToken);
            return default;
        }

        public void VoidOrSender(TestEventArgs args) => _Record(sender: null, args, cancellationToken: null);

        public ValueTask VoidOrSender(object sender, TestEventArgs args, CancellationToken cancellationToken)
        {
            _Record(sender, args, cancellationToken);
            return default;
        }

        private void _Record(object? sender, TestEventArgs args, CancellationToken? cancellationToken) =>
            Calls.Add((sender, args, cancellationToken));
    }
}
