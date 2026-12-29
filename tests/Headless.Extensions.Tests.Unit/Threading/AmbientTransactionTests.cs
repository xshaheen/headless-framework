// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.Internal;
using Headless.Testing.Tests;

namespace Tests.Threading;

public sealed class AmbientTransactionTests : TestBase
{
    [Fact]
    public async Task should_run_inline_with_null_ambient_transaction_when_none_is_active()
    {
        var callerThreadId = Environment.CurrentManagedThreadId;
        var startedThreadId = 0;
        Transaction? beforeAwait = null;
        Transaction? afterAwait = null;

        var result = await AmbientTransaction.RunSuppressedAsync(async () =>
        {
            startedThreadId = Environment.CurrentManagedThreadId;
            beforeAwait = Transaction.Current;
            await Task.Yield();
            afterAwait = Transaction.Current;

            return 7;
        });

        result.Should().Be(7);
        startedThreadId.Should().Be(callerThreadId, "no ambient transaction is active, so no thread hop is needed");
        beforeAwait.Should().BeNull();
        afterAwait.Should().BeNull();
        Transaction.Current.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_suppress_an_async_flow_transaction_scope_and_leave_it_intact(bool isCompleted)
    {
        Transaction? beforeAwait = null;
        Transaction? afterAwait = null;
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var callerTransaction = Transaction.Current;

        if (isCompleted)
        {
            // From here until the scope ends, reading Transaction.Current in the caller's context throws.
            scope.Complete();
        }

        var result = await AmbientTransaction.RunSuppressedAsync(async () =>
        {
            beforeAwait = Transaction.Current;
            await Task.Yield();
            afterAwait = Transaction.Current;

            return 42;
        });

        result.Should().Be(42);
        beforeAwait.Should().BeNull();
        afterAwait.Should().BeNull();

        if (!isCompleted)
        {
            Transaction.Current.Should().Be(callerTransaction);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_leave_a_disposed_ambient_transaction_when_a_thread_bound_scope_ends_first(
        bool isCompleted
    )
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource();
                Transaction? beforeAwait = null;
                Transaction? afterAwait = null;
                Task<int> call;

                using (var outer = new TransactionScope())
                {
                    var callerTransaction = Transaction.Current;
                    callerTransaction.Should().NotBeNull();

                    if (isCompleted)
                    {
                        outer.Complete();
                    }

                    call = AmbientTransaction.RunSuppressedAsync(async () =>
                    {
                        beforeAwait = Transaction.Current;
                        started.SetResult();
                        await release.Task.ConfigureAwait(false);
                        afterAwait = Transaction.Current;

                        return 42;
                    });

                    if (!isCompleted)
                    {
                        Transaction.Current.Should().Be(callerTransaction);
                    }
                }

                started.Task.GetAwaiter().GetResult();
                release.SetResult();
                call.GetAwaiter().GetResult().Should().Be(42);
                beforeAwait.Should().BeNull();
                afterAwait.Should().BeNull();
                Transaction.Current.Should().BeNull();

                // Both async-flow and thread-bound scopes on the same thread must succeed with no disposed transaction.
                using (var nextAsync = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                {
                    Transaction.Current.Should().NotBeNull();
                    nextAsync.Complete();
                }

                using (var nextThreadBound = new TransactionScope())
                {
                    Transaction.Current.Should().NotBeNull();
                    nextThreadBound.Complete();
                }

                done.SetResult();
            }
#pragma warning disable CA1031 // Captures any failure from the dedicated thread so the test surfaces it cleanly.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        await done.Task.WaitAsync(AbortToken);
    }

    [Fact]
    public async Task should_not_leave_a_disposed_ambient_transaction_when_a_nested_async_flow_scope_disposes_after_outer_thread_bound_scope()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource();
                Task<int> call;

                using (new TransactionScope())
                {
                    var callerTransaction = Transaction.Current;

                    call = AmbientTransaction.RunSuppressedAsync(async () =>
                    {
                        using var inner = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                        Transaction.Current.Should().NotBeNull();
                        Transaction.Current.Should().NotBe(callerTransaction);
                        started.SetResult();
                        await release.Task.ConfigureAwait(false);
                        inner.Complete();

                        return 24;
                    });

                    Transaction.Current.Should().Be(callerTransaction);
                }

                started.Task.GetAwaiter().GetResult();
                release.SetResult();
                call.GetAwaiter().GetResult().Should().Be(24);
                Transaction.Current.Should().BeNull();

                using var next = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                Transaction.Current.Should().NotBeNull();
                next.Complete();
                done.SetResult();
            }
#pragma warning disable CA1031 // Captures any failure from the dedicated thread so the test surfaces it cleanly.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        await done.Task.WaitAsync(AbortToken);
    }

    [Fact]
    public async Task should_not_leave_a_disposed_manual_ambient_transaction_on_the_thread()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource();
                Task<int> call;

                using (var manual = new CommittableTransaction())
                {
                    Transaction.Current = manual;

                    try
                    {
                        call = AmbientTransaction.RunSuppressedAsync(async () =>
                        {
                            Transaction.Current.Should().BeNull();
                            started.SetResult();
                            await release.Task.ConfigureAwait(false);
                            Transaction.Current.Should().BeNull();

                            return 31;
                        });

                        Transaction.Current.Should().Be(manual);
                    }
                    finally
                    {
                        Transaction.Current = null;
                    }
                }

                started.Task.GetAwaiter().GetResult();
                release.SetResult();
                call.GetAwaiter().GetResult().Should().Be(31);
                Transaction.Current.Should().BeNull();

                using var next = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                Transaction.Current.Should().NotBeNull();
                done.SetResult();
            }
#pragma warning disable CA1031 // Captures any failure from the dedicated thread so the test surfaces it cleanly.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        await done.Task.WaitAsync(AbortToken);
    }

    [Fact]
    public async Task should_keep_a_thread_bound_scope_intact_across_synchronous_completion()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                Transaction? inside = null;

                using (var outer = new TransactionScope())
                {
                    var callerTransaction = Transaction.Current;

                    var result = AmbientTransaction
                        .RunSuppressedAsync(() =>
                        {
                            inside = Transaction.Current;

                            return Task.FromResult(99);
                        })
                        .GetAwaiter()
                        .GetResult();

                    result.Should().Be(99);
                    inside.Should().BeNull();
                    Transaction.Current.Should().Be(callerTransaction);
                    outer.Complete();
                }

                Transaction.Current.Should().BeNull();
                done.SetResult();
            }
#pragma warning disable CA1031 // Captures any failure from the dedicated thread so the test surfaces it cleanly.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        await done.Task.WaitAsync(AbortToken);
    }

    [Fact]
    public async Task should_not_leave_a_disposed_ambient_transaction_when_an_async_flow_scope_ends_first()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Transaction? beforeAwait = null;
        Transaction? afterAwait = null;
        Task<int> call;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var callerTransaction = Transaction.Current;

            call = AmbientTransaction.RunSuppressedAsync(async () =>
            {
                beforeAwait = Transaction.Current;
                started.SetResult();
                await release.Task;
                afterAwait = Transaction.Current;

                return 11;
            });

            Transaction.Current.Should().Be(callerTransaction);
        }

        await started.Task.WaitAsync(AbortToken);
        release.SetResult();
        (await call).Should().Be(11);
        beforeAwait.Should().BeNull();
        afterAwait.Should().BeNull();

        using var next = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        Transaction.Current.Should().NotBeNull();
    }

    [Fact]
    public async Task should_preserve_other_async_local_values_while_suppressing_the_transaction()
    {
        var ambient = new AsyncLocal<string?> { Value = "tenant-a" };
        string? observedBeforeAwait = null;
        string? observedAfterAwait = null;

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        await AmbientTransaction.RunSuppressedAsync(async () =>
        {
            observedBeforeAwait = ambient.Value;
            Transaction.Current.Should().BeNull();
            await Task.Yield();
            observedAfterAwait = ambient.Value;
            Transaction.Current.Should().BeNull();
        });

        observedBeforeAwait.Should().Be("tenant-a");
        observedAfterAwait.Should().Be("tenant-a");
        Transaction.Current.Should().NotBeNull();
    }

    [Fact]
    public async Task should_suppress_when_execution_context_flow_is_suppressed_inside_a_thread_bound_scope()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                Transaction? inside = null;

                using (var outer = new TransactionScope())
                {
                    var callerTransaction = Transaction.Current;

                    using (ExecutionContext.SuppressFlow())
                    {
                        var result = AmbientTransaction
                            .RunSuppressedAsync(() =>
                            {
                                inside = Transaction.Current;

                                return Task.FromResult(5);
                            })
                            .GetAwaiter()
                            .GetResult();

                        result.Should().Be(5);
                    }

                    inside.Should().BeNull();
                    Transaction.Current.Should().Be(callerTransaction);
                    outer.Complete();
                }

                using var next = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                Transaction.Current.Should().NotBeNull();
                done.SetResult();
            }
#pragma warning disable CA1031 // Captures any failure from the dedicated thread so the test surfaces it cleanly.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        await done.Task.WaitAsync(AbortToken);
    }

    [Fact]
    public async Task should_preserve_the_caller_transaction_when_the_operation_throws()
    {
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var callerTransaction = Transaction.Current;

        var act = async () =>
            await AmbientTransaction.RunSuppressedAsync(() => throw new InvalidOperationException("starter failed"));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("starter failed");
        Transaction.Current.Should().Be(callerTransaction);
    }

    [Fact]
    public async Task should_support_nested_suppressed_value_task_calls_inside_a_thread_bound_scope()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource();
                Task<int> call;

                using (new TransactionScope())
                {
                    var callerTransaction = Transaction.Current;

                    call = AmbientTransaction
                        .RunSuppressedValueTaskAsync(async () =>
                        {
                            Transaction.Current.Should().BeNull();

                            return await AmbientTransaction
                                .RunSuppressedValueTaskAsync(async () =>
                                {
                                    Transaction.Current.Should().BeNull();
                                    started.SetResult();
                                    await release.Task.ConfigureAwait(false);
                                    Transaction.Current.Should().BeNull();

                                    return 77;
                                })
                                .ConfigureAwait(false);
                        })
                        .AsTask();

                    Transaction.Current.Should().Be(callerTransaction);
                }

                started.Task.GetAwaiter().GetResult();
                release.SetResult();
                call.GetAwaiter().GetResult().Should().Be(77);

                using var next = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                Transaction.Current.Should().NotBeNull();
                done.SetResult();
            }
#pragma warning disable CA1031 // Captures any failure from the dedicated thread so the test surfaces it cleanly.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        await done.Task.WaitAsync(AbortToken);
    }
}
