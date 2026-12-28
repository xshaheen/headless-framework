// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Primitives;

public sealed class AsyncEventTests : TestBase
{
    internal sealed class TestEventArgs : EventArgs;

    [Fact]
    public async Task should_run_all_handlers_even_when_parallel_invoke_one_throws_synchronously()
    {
        // given - a parallel async event where the middle handler throws synchronously (before any await), surrounded
        // by handlers that record that they ran
        var asyncEvent = new AsyncEvent<TestEventArgs>(parallelInvoke: true);
        var firstRan = false;
        var lastRan = false;

        using var _1 = asyncEvent.AddHandler(
            (_, _, _) =>
            {
                firstRan = true;
                return default;
            }
        );
        using var _2 = asyncEvent.AddHandler((_, _, _) => throw new InvalidOperationException("boom"));
        using var _3 = asyncEvent.AddHandler(
            (_, _, _) =>
            {
                lastRan = true;
                return default;
            }
        );

        // when
        var exception = await Record.ExceptionAsync(() =>
            asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask()
        );

        // then - the fault still surfaces, but every handler was invoked (no orphaned or skipped handlers)
        exception.Should().BeOfType<InvalidOperationException>();
        firstRan.Should().BeTrue();
        lastRan.Should().BeTrue();
    }

    [Fact]
    public async Task should_aggregate_multiple_synchronous_faults_when_parallel_invoke()
    {
        // given - two handlers that both throw synchronously
        var asyncEvent = new AsyncEvent<TestEventArgs>(parallelInvoke: true);

        using var _1 = asyncEvent.AddHandler((_, _, _) => throw new InvalidOperationException("one"));
        using var _2 = asyncEvent.AddHandler((_, _, _) => throw new InvalidOperationException("two"));

        // when
        var exception = await Record.ExceptionAsync(() =>
            asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask()
        );

        // then - both faults surface together (flattened), not just the first
        exception.Should().BeOfType<AggregateException>();
        ((AggregateException)exception!).InnerExceptions.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_stop_on_first_fault_when_sequential_invoke()
    {
        // given - a sequential event where the first handler throws
        var asyncEvent = new AsyncEvent<TestEventArgs>(parallelInvoke: false);
        var secondRan = false;
        using var _1 = asyncEvent.AddHandler((_, _, _) => throw new InvalidOperationException("boom"));
        using var _2 = asyncEvent.AddHandler(
            (_, _, _) =>
            {
                secondRan = true;
                return default;
            }
        );

        // when
        var act = async () => await asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken);

        // then - the fault propagates and the later handler never runs
        await act.Should().ThrowAsync<InvalidOperationException>();
        secondRan.Should().BeFalse();
    }

    [Fact]
    public async Task should_run_all_handlers_and_isolate_faults_when_safe_invoke()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var firstRan = false;
        var lastRan = false;
        var errors = new List<Exception>();
        using var _1 = asyncEvent.AddHandler(
            (_, _, _) =>
            {
                firstRan = true;
                return default;
            }
        );
        using var _2 = asyncEvent.AddHandler((_, _, _) => throw new InvalidOperationException("boom"));
        using var _3 = asyncEvent.AddHandler(
            (_, _, _) =>
            {
                lastRan = true;
                return default;
            }
        );

        // when
        await asyncEvent.SafeInvokeAsync(this, new TestEventArgs(), errors.Add, AbortToken);

        // then - every handler ran, the fault was isolated and reported, nothing propagated
        firstRan.Should().BeTrue();
        lastRan.Should().BeTrue();
        errors.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task should_invoke_a_synchronous_handler()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var ran = false;
        using var _1 = asyncEvent.AddHandler(_ => ran = true);

        // when
        await asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken);

        // then
        ran.Should().BeTrue();
    }

    [Fact]
    public async Task should_remove_only_the_disposed_registration_of_a_duplicated_handler()
    {
        // given - the SAME delegate added twice; disposal must be by registration identity, not delegate equality
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var count = 0;
        AsyncEventHandler<TestEventArgs> handler = (_, _, _) =>
        {
            count++;
            return default;
        };
        var first = asyncEvent.AddHandler(handler);
        using var _2 = asyncEvent.AddHandler(handler);

        // when - dispose one of the two registrations
        first.Dispose();
        await asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken);

        // then - the surviving registration still fires exactly once
        count.Should().Be(1);
        asyncEvent.HasHandlers.Should().BeTrue();
    }

    [Fact]
    public void should_report_has_handlers_and_clear()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        asyncEvent.HasHandlers.Should().BeFalse();

        var registration = asyncEvent.AddHandler(_ => { });
        asyncEvent.HasHandlers.Should().BeTrue();

        // when
        registration.Dispose();

        // then
        asyncEvent.HasHandlers.Should().BeFalse();

        // and clear on a re-populated event
        asyncEvent.AddHandler(_ => { });
        asyncEvent.ClearHandlers();
        asyncEvent.HasHandlers.Should().BeFalse();
    }

    [Fact]
    public async Task should_be_a_no_op_when_no_handlers()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var errors = new List<Exception>();

        // when / then - both invoke paths complete without work or error
        await asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken);
        await asyncEvent.SafeInvokeAsync(this, new TestEventArgs(), errors.Add, AbortToken);
        errors.Should().BeEmpty();
    }

    [Fact]
    public async Task should_finish_async_lambda_before_raise_completes()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        using var _ = asyncEvent.AddHandler(async _ =>
        {
            await gate.Task;
            finished = true;
        });

        // when
        var raise = asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask();
        var waitedForHandler = !raise.IsCompleted;
        gate.SetResult();
        await raise.WaitAsync(AbortToken);

        // then
        waitedForHandler.Should().BeTrue();
        finished.Should().BeTrue();
    }

    [Fact]
    public async Task should_await_handler_that_returns_task()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = asyncEvent.AddHandler(_ => gate.Task.WaitAsync(AbortToken));

        // when
        var raise = asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask();
        var waitedForHandler = !raise.IsCompleted;
        gate.SetResult();
        await raise.WaitAsync(AbortToken);

        // then
        waitedForHandler.Should().BeTrue();
    }

    [Fact]
    public async Task should_await_handler_that_returns_value_task()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = asyncEvent.AddHandler(_ => new ValueTask(gate.Task));

        // when
        var raise = asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask();
        var waitedForHandler = !raise.IsCompleted;
        gate.SetResult();
        await raise.WaitAsync(AbortToken);

        // then
        waitedForHandler.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_await_handler_that_returns_value_task_with_result(bool discardsResult)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = discardsResult
            ? asyncEvent.AddHandler(args => _ = new ValueTask<bool>(gate.Task))
            : asyncEvent.AddHandler(args => new ValueTask<bool>(gate.Task));

        // when
        var raise = asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask();
        var waitedForHandler = !raise.IsCompleted;
        gate.SetResult(true);
        await raise.WaitAsync(AbortToken);

        // then
        waitedForHandler.Should().BeTrue();
    }

    [Fact]
    public async Task should_surface_exception_from_value_task_with_result_after_first_await()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = asyncEvent.AddHandler(_ => new ValueTask<bool>(gate.Task));

        // when
        var raise = asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask();
        gate.SetException(new InvalidOperationException("boom"));
        var exception = await Record.ExceptionAsync(() => raise.WaitAsync(AbortToken));

        // then
        exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("boom");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_surface_exception_thrown_after_first_await(bool parallelInvoke)
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>(parallelInvoke);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _1 = asyncEvent.AddHandler(async _ =>
        {
            await gate.Task;
            throw new InvalidOperationException("boom");
        });
        using var _2 = asyncEvent.AddHandler(_ => { });

        // when
        var context = new RecordingSynchronizationContext();
        var raise = context.Run(() => asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask());
        gate.SetResult();
        var exception = await Record.ExceptionAsync(() => raise.WaitAsync(AbortToken));

        // then
        exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("boom");
        context.UnhandledExceptions.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_exception_thrown_after_first_await_when_safe_invoke()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<Exception>();
        var lastRan = false;
        using var _1 = asyncEvent.AddHandler(async _ =>
        {
            await gate.Task;
            throw new InvalidOperationException("boom");
        });
        using var _2 = asyncEvent.AddHandler(_ => lastRan = true);

        // when
        var context = new RecordingSynchronizationContext();
        var raise = context.Run(() =>
            asyncEvent.SafeInvokeAsync(this, new TestEventArgs(), errors.Add, AbortToken).AsTask()
        );
        gate.SetResult();
        await raise.WaitAsync(AbortToken);

        // then
        errors.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
        lastRan.Should().BeTrue();
        context.UnhandledExceptions.Should().BeEmpty();
    }

    [Fact]
    public async Task should_surface_exception_when_lambda_only_throws()
    {
        // given - this lambda converts to every one-parameter overload
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        using var _ = asyncEvent.AddHandler(_ => throw new InvalidOperationException("boom"));

        // when
        var act = async () => await asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
    }

    [Fact]
    public async Task should_invoke_a_synchronous_method_group()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var received = new List<TestEventArgs>();
        var args = new TestEventArgs();
        using var _ = asyncEvent.AddHandler(received.Add);

        // when
        await asyncEvent.InvokeAsync(this, args, AbortToken);

        // then
        received.Should().Equal(args);
    }

    [Fact]
    public async Task should_not_invoke_any_kind_of_handler_after_its_registration_is_disposed()
    {
        // given
        var asyncEvent = new AsyncEvent<TestEventArgs>();
        var calls = new List<string>();
        IDisposable[] registrations =
        [
            asyncEvent.AddHandler(_ => calls.Add("sync")),
            asyncEvent.AddHandler(async _ =>
            {
                calls.Add("async lambda");
                await Task.CompletedTask;
            }),
            asyncEvent.AddHandler(_ => recordAsync("task")),
            asyncEvent.AddHandler(_ => new ValueTask(recordAsync("value task"))),
            asyncEvent.AddHandler(_ => ValueTask.FromResult(record("value task with result"))),
        ];
        await asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken);

        // when
        foreach (var registration in registrations)
        {
            registration.Dispose();
        }

        await asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken);

        // then - each ran once, for the raise before the disposal
        calls.Should().Equal("sync", "async lambda", "task", "value task", "value task with result");
        asyncEvent.HasHandlers.Should().BeFalse();

        Task recordAsync(string kind)
        {
            record(kind);
            return Task.CompletedTask;
        }

        bool record(string kind)
        {
            calls.Add(kind);
            return true;
        }
    }

    [Theory]
    [InlineData("async lambda")]
    [InlineData("task")]
    [InlineData("value task with result")]
    public async Task should_await_handler_when_implementer_declares_only_the_original_overloads(string handlerKind)
    {
        // given
        IAsyncEvent<TestEventArgs> asyncEvent = new MinimalAsyncEvent();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = handlerKind switch
        {
            "async lambda" => asyncEvent.AddHandler(async _ => await gate.Task),
            "task" => asyncEvent.AddHandler(_ => gate.Task.WaitAsync(AbortToken)),
            _ => asyncEvent.AddHandler(_ => new ValueTask<bool>(waitWithResultAsync())),
        };

        // when
        var raise = asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask();
        var waitedForHandler = !raise.IsCompleted;
        gate.SetResult();
        await raise.WaitAsync(AbortToken);

        // then
        waitedForHandler.Should().BeTrue();

        async Task<bool> waitWithResultAsync()
        {
            await gate.Task;
            return true;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_treat_null_task_as_completed(bool declaresOnlyOriginalOverloads)
    {
        // given
        TaskCompletionSource? missingService = null;
        IAsyncEvent<TestEventArgs> asyncEvent = declaresOnlyOriginalOverloads
            ? new MinimalAsyncEvent()
            : new AsyncEvent<TestEventArgs>();
        var nextRan = false;
        using var _1 = asyncEvent.AddHandler(_ => missingService?.Task.WaitAsync(AbortToken));
        using var _2 = asyncEvent.AddHandler(_ => nextRan = true);

        // when
        var exception = await Record.ExceptionAsync(() =>
            asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken).AsTask()
        );

        // then
        exception.Should().BeNull();
        nextRan.Should().BeTrue();
    }

    [Fact]
    public async Task should_consume_synchronously_completed_value_task_sources_when_parallel_invoke()
    {
        // given - a pooled IValueTaskSource requires GetResult to be invoked even when completed synchronously
        var asyncEvent = new AsyncEvent<TestEventArgs>(parallelInvoke: true);
        var source = new TrackingValueTaskSource();

        using var _1 = asyncEvent.AddHandler((_, _, _) => new ValueTask(source, source.Version));
        using var _2 = asyncEvent.AddHandler((_, _, _) => default);

        // when
        await asyncEvent.InvokeAsync(this, new TestEventArgs(), AbortToken);

        // then
        source.GetResultCallCount.Should().Be(1);
    }

    private sealed class TrackingValueTaskSource : System.Threading.Tasks.Sources.IValueTaskSource
    {
        public short Version => 1;
        public int GetResultCallCount { get; private set; }

        public void GetResult(short token)
        {
            GetResultCallCount++;
        }

        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) =>
            System.Threading.Tasks.Sources.ValueTaskSourceStatus.Succeeded;

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags
        ) => continuation(state);
    }

    // An async void handler rethrows its exception on the context it started on, or on the thread pool, where it ends
    // the test process. Recording it here keeps a regression a failed assertion.
    private sealed class RecordingSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<Exception> _unhandledExceptions = new();

        public IReadOnlyCollection<Exception> UnhandledExceptions => _unhandledExceptions;

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                d(state);
            }
            catch (Exception exception)
            {
                _unhandledExceptions.Enqueue(exception);
            }
        }

        public T Run<T>(Func<T> action)
        {
            var previous = Current;
            SetSynchronizationContext(this);

            try
            {
                return action();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }

    // Declares only the members without a default implementation, as an existing implementer does.
    internal sealed class MinimalAsyncEvent : IAsyncEvent<TestEventArgs>
    {
        private readonly AsyncEvent<TestEventArgs> _inner = new();

        public bool ParallelInvoke => _inner.ParallelInvoke;

        public bool HasHandlers => _inner.HasHandlers;

        public IDisposable AddHandler(Func<TestEventArgs, CancellationToken, ValueTask> callback) =>
            _inner.AddHandler(callback);

        public IDisposable AddHandler(Action<TestEventArgs> callback) => _inner.AddHandler(callback);

        public IDisposable AddHandler(AsyncEventHandler<TestEventArgs> callback) => _inner.AddHandler(callback);

        public ValueTask InvokeAsync(
            object sender,
            TestEventArgs eventArgs,
            CancellationToken cancellationToken = default
        ) => _inner.InvokeAsync(sender, eventArgs, cancellationToken);

        public ValueTask SafeInvokeAsync(
            object sender,
            TestEventArgs eventArgs,
            Action<Exception> onHandlerError,
            CancellationToken cancellationToken = default
        ) => _inner.SafeInvokeAsync(sender, eventArgs, onHandlerError, cancellationToken);

        public void ClearHandlers() => _inner.ClearHandlers();

        public IDisposable Subscribe(IObserver<TestEventArgs> observer) => _inner.Subscribe(observer);
    }
}
