// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless;
using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Humanizer;
using Microsoft.Extensions.Logging;

namespace Tests;

public abstract class DistributedLockTestsBase : TestBase
{
    protected static readonly IGuidGenerator GuidGenerator = new SequentialGuidGenerator(SequentialGuidType.Version7);
    protected static readonly TimeProvider TimeProvider = TimeProvider.System;
    protected static readonly DistributedLockOptions Options = new() { KeyPrefix = "test:" };

    private static readonly LockKey<Guid> _Orders = new("typed:orders");
    private static readonly LockKey _Seed = new("typed-seed");

    protected abstract IDistributedLock GetLockProvider();

    /// <summary>
    /// Kills the backing session/connection that holds <paramref name="handle"/> from a separate admin connection,
    /// simulating a silent connection death (no clean close, no client-side RST). Connection-scoped providers
    /// (SQL Server <c>KILL</c>, PostgreSQL <c>pg_terminate_backend</c>) override this so the cross-provider
    /// connection-death scenario runs against them; lease-based or in-process providers leave it unsupported.
    /// </summary>
    protected virtual Task KillLockHoldingConnectionAsync(IDistributedLease handle, CancellationToken cancellationToken)
    {
        throw new NotSupportedException(
            "This provider does not back its lock with a killable connection; "
                + $"override {nameof(KillLockHoldingConnectionAsync)} to run the connection-death scenario."
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_acquire_lock(bool useTryAcquire)
    {
        var lockProvider = GetLockProvider();
        var resource = Faker.Random.String2(3, 20);
        await using var handle = useTryAcquire
            ? await lockProvider.TryAcquireAsync(resource, cancellationToken: AbortToken)
            : await lockProvider.AcquireAsync(resource, cancellationToken: AbortToken);

        handle.Should().NotBeNull();
        handle.Resource.Should().Be(resource);
        handle.LeaseId.Should().NotBeNullOrEmpty();
        handle.AcquiredAt.Should().BeCloseTo(TimeProvider.GetUtcNow(), TimeSpan.FromSeconds(10));
        handle.RenewalCount.Should().Be(0);
        handle.TimeWaitedForLock.Should().BePositive();
    }

    [Fact]
    public virtual async Task should_not_acquire_when_already_locked()
    {
        var lockProvider = GetLockProvider();
        var resource = Faker.Random.String2(3, 20);
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMilliseconds(100) };

        await using (var handle = await lockProvider.TryAcquireAsync(resource, options, AbortToken))
        {
            handle.Should().NotBeNull();
            (await lockProvider.IsLockedAsync(resource, AbortToken)).Should().BeTrue();

            await Task.Run(
                async () =>
                {
                    await using var handle2 = await lockProvider.TryAcquireAsync(resource, options, AbortToken);

                    handle2.Should().BeNull();
                },
                AbortToken
            );
        }

        (await lockProvider.IsLockedAsync(resource, AbortToken)).Should().BeFalse();

        await Task.Run(
            async () =>
            {
                await using var handle = await lockProvider.TryAcquireAsync(resource, options, AbortToken);

                handle.Should().NotBeNull();
            },
            AbortToken
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_hold_a_lock_when_a_callers_transaction_scope_ends(bool completes)
    {
        var lockProvider = GetLockProvider();
        var first = Faker.Random.String2(3, 20);
        var second = Faker.Random.String2(3, 20);
        IDistributedLease firstLease;
        IDistributedLease secondLease;

        // Two leases, because a provider that holds each on its own connection would ask the scope for a distributed
        // transaction once both joined it.
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            firstLease = await lockProvider.AcquireAsync(first, cancellationToken: AbortToken);
            secondLease = await lockProvider.AcquireAsync(second, cancellationToken: AbortToken);

            if (completes)
            {
                scope.Complete();
            }
        }

        await using (firstLease)
        await using (secondLease)
        {
            (await lockProvider.IsLockedAsync(first, AbortToken)).Should().BeTrue();
            (await lockProvider.IsLockedAsync(second, AbortToken)).Should().BeTrue();
        }

        (await lockProvider.IsLockedAsync(first, AbortToken)).Should().BeFalse();
        (await lockProvider.IsLockedAsync(second, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_hold_the_same_lock_by_its_typed_key_and_its_string()
    {
        var lockProvider = GetLockProvider();
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero };
        var id = Guid.NewGuid();
        var resource = $"typed:orders:{id}";

        await using (var handle = await lockProvider.AcquireAsync(_Orders, id, cancellationToken: AbortToken))
        {
            handle.Resource.Should().Be(resource);
            (await lockProvider.IsLockedAsync(_Orders, id, AbortToken)).Should().BeTrue();
            (await lockProvider.TryAcquireAsync(resource, options, AbortToken)).Should().BeNull();
            (await lockProvider.TryAcquireAsync(_Orders, id, options, AbortToken)).Should().BeNull();
            (await lockProvider.IsLockedAsync(_Orders, Guid.NewGuid(), AbortToken)).Should().BeFalse();
        }

        (await lockProvider.IsLockedAsync(resource, AbortToken)).Should().BeFalse();

        await using var held = await lockProvider.TryAcquireAsync(_Seed, options, AbortToken);
        held.Should().NotBeNull();
        (await lockProvider.TryAcquireAsync(_Seed.Name, options, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_throw_timeout_with_acquire_when_already_locked()
    {
        var lockProvider = GetLockProvider();
        var resource = Faker.Random.String2(3, 20);

        await using var handle = await lockProvider.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(1) },
            AbortToken
        );

        var act = async () =>
            await lockProvider.AcquireAsync(
                resource,
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
                AbortToken
            );

        var assertion = await act.Should().ThrowAsync<LockAcquisitionTimeoutException>();
        assertion.Which.Resource.Should().Be(resource);
    }

    [Fact]
    public virtual async Task should_obtain_multiple_locks()
    {
        var lockProvider = GetLockProvider();
        var resource1 = Faker.Random.String2(3, 20);
        var resource2 = Faker.Random.String2(3, 20);

        await using var handle = await lockProvider.TryAcquireAsync(resource1, cancellationToken: AbortToken);

        handle.Should().NotBeNull();

        await Task.Run(
            async () =>
            {
                await using var handle2 = await lockProvider.TryAcquireAsync(resource2, cancellationToken: AbortToken);

                handle2.Should().NotBeNull();
            },
            AbortToken
        );
    }

    [Fact]
    public virtual async Task should_acquire_composite_in_canonical_order_and_deduplicate()
    {
        var lockProvider = GetLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();

        await using (
            var handle = await lockProvider.AcquireAllAsync([second, first, second], cancellationToken: AbortToken)
        )
        {
            handle.Resource.Should().Be($"{first}+{second}");
            (await lockProvider.IsLockedAsync(first, AbortToken)).Should().BeTrue();
            (await lockProvider.IsLockedAsync(second, AbortToken)).Should().BeTrue();
        }

        (await lockProvider.IsLockedAsync(first, AbortToken)).Should().BeFalse();
        (await lockProvider.IsLockedAsync(second, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_acquire_opposite_composite_orders_sequentially()
    {
        var lockProvider = GetLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(5) };
        var firstHandle = await lockProvider.AcquireAllAsync([second, first], options, AbortToken);
        var secondTask = lockProvider.TryAcquireAllAsync([first, second], options, AbortToken);

        // A zero-timeout probe fails only while the first handle still holds the set, so it proves the contention the
        // second acquire is queued behind without a quiet window; a lock that let a second holder in would hand the
        // probe a handle here.
        var probe = await lockProvider.TryAcquireAllAsync(
            [first, second],
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        probe.Should().BeNull("the first handle still holds the whole set");
        secondTask.IsCompleted.Should().BeFalse("the second acquire waits behind the first handle");

        await firstHandle.ReleaseAsync();
        await firstHandle.DisposeAsync();

        var secondHandle = await secondTask.Bounded();
        secondHandle.Should().NotBeNull();
        await secondHandle!.DisposeAsync();
    }

    [Fact]
    public virtual async Task should_release_earlier_composite_children_when_later_resource_is_contended()
    {
        var lockProvider = GetLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();
        await using var blocker = await lockProvider.AcquireAsync(second, cancellationToken: AbortToken);

        var handle = await lockProvider.TryAcquireAllAsync(
            [second, first, first],
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );

        handle.Should().BeNull();
        (await lockProvider.IsLockedAsync(first, AbortToken)).Should().BeFalse();
        (await lockProvider.IsLockedAsync(second, AbortToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_renew_and_release_composite_lease(bool viaProvider)
    {
        var lockProvider = GetLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();
        var handle = await lockProvider.AcquireAllAsync(
            [first, second],
            new DistributedLockAcquireOptions { ReleaseOnDispose = !viaProvider },
            AbortToken
        );

        try
        {
            var renewed = viaProvider
                ? await lockProvider.RenewAsync(handle, TimeSpan.FromSeconds(30), AbortToken)
                : await handle.RenewAsync(TimeSpan.FromSeconds(30), AbortToken);
            renewed.Should().BeTrue();

            if (viaProvider)
            {
                await lockProvider.ReleaseAsync(handle, AbortToken);
            }
            else
            {
                await handle.ReleaseAsync();
            }

            (await lockProvider.IsLockedAsync(first, AbortToken)).Should().BeFalse();
            (await lockProvider.IsLockedAsync(second, AbortToken)).Should().BeFalse();
        }
        finally
        {
            if (viaProvider)
            {
                await lockProvider.ReleaseAsync(handle, AbortToken);
            }
            else
            {
                await handle.ReleaseAsync();
            }

            await handle.DisposeAsync();
        }
    }

    [Fact]
    public virtual async Task should_keep_composite_resources_when_disposed_without_release()
    {
        var lockProvider = GetLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();
        var handle = await lockProvider.AcquireAllAsync(
            [first, second],
            new DistributedLockAcquireOptions { ReleaseOnDispose = false },
            AbortToken
        );

        await handle.DisposeAsync();

        (await lockProvider.IsLockedAsync(first, AbortToken)).Should().BeTrue();
        (await lockProvider.IsLockedAsync(second, AbortToken)).Should().BeTrue();

        await handle.ReleaseAsync();

        (await lockProvider.IsLockedAsync(first, AbortToken)).Should().BeFalse();
        (await lockProvider.IsLockedAsync(second, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_release_lock_multiple_times()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        var lock1 = await locker.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(1),
                AcquireTimeout = TimeSpan.FromMilliseconds(100),
            }
        );

        lock1.Should().NotBeNull();
        await lock1.ReleaseAsync();
        (await locker.IsLockedAsync(resource)).Should().BeFalse();

        var lock2 = await locker.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(1),
                AcquireTimeout = TimeSpan.FromMilliseconds(100),
            }
        );

        lock2.Should().NotBeNull();

        // has already been released, should not release other people's lock
        await lock1.ReleaseAsync();
        (await locker.IsLockedAsync(resource)).Should().BeTrue();

        // has already been released, should not release other people's lock
        await lock1.DisposeAsync();
        (await locker.IsLockedAsync(resource)).Should().BeTrue();

        await lock2.ReleaseAsync();
        (await locker.IsLockedAsync(resource)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_respect_release_on_dispose_false(bool releaseBeforeDispose)
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);
        var handle = await locker.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(30),
                AcquireTimeout = TimeSpan.FromMilliseconds(100),
                ReleaseOnDispose = false,
            },
            AbortToken
        );

        if (releaseBeforeDispose)
        {
            await handle.ReleaseAsync();
            await handle.DisposeAsync();
            (await locker.IsLockedAsync(resource, AbortToken)).Should().BeFalse();
            return;
        }

        await handle.DisposeAsync();

        (await locker.IsLockedAsync(resource, AbortToken)).Should().BeTrue();
        await locker.ReleaseAsync(resource, handle.LeaseId, AbortToken);
        (await locker.IsLockedAsync(resource, AbortToken)).Should().BeFalse();
    }

    /// <summary>
    /// A held lease renews through both the provider and the handle. Connection-scoped providers extend nothing, but
    /// they must still report ownership the same way TTL providers do.
    /// </summary>
    [Fact]
    public virtual async Task should_renew_held_lease()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        await using var handle = await locker.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromSeconds(30) },
            AbortToken
        );

        (await locker.RenewAsync(resource, handle.LeaseId, TimeSpan.FromSeconds(30), AbortToken)).Should().BeTrue();
        (await handle.RenewAsync(TimeSpan.FromSeconds(30), AbortToken)).Should().BeTrue();
    }

    /// <summary>
    /// The renew contract: a released lease reports <see langword="false"/> through both the provider and the handle,
    /// so a caller that stops on a failed renewal behaves the same on every backend.
    /// </summary>
    [Fact]
    public virtual async Task should_not_renew_released_lease()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        await using var handle = await locker.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromSeconds(30) },
            AbortToken
        );
        await handle.ReleaseAsync();

        (await locker.RenewAsync(resource, handle.LeaseId, TimeSpan.FromSeconds(30), AbortToken)).Should().BeFalse();
        (await handle.RenewAsync(TimeSpan.FromSeconds(30), AbortToken)).Should().BeFalse();
    }

    /// <summary>A lease id that does not hold the resource never renews, and the real holder keeps the lock.</summary>
    [Fact]
    public virtual async Task should_not_renew_unknown_lease_id()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        await using var handle = await locker.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromSeconds(30) },
            AbortToken
        );

        var renewed = await locker.RenewAsync(
            resource,
            Faker.Random.AlphaNumeric(32),
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        renewed.Should().BeFalse();
        (await locker.IsLockedAsync(resource, AbortToken)).Should().BeTrue();
        (await handle.RenewAsync(TimeSpan.FromSeconds(30), AbortToken)).Should().BeTrue();
    }

    /// <summary>
    /// Every lock provider validates <c>timeUntilExpires</c> the same way on renewal, rejecting zero, negative
    /// (other than <see cref="Timeout.InfiniteTimeSpan"/>), and values outside the portable millisecond range.
    /// </summary>
    [Theory]
    [InlineData(0d)]
    [InlineData(-5_000d)]
    [InlineData((double)int.MaxValue + 1)]
    public virtual async Task should_reject_invalid_time_until_expires_on_renew(double milliseconds)
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);
        await using var handle = await locker.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromSeconds(30) },
            AbortToken
        );
        var invalid = TimeSpan.FromMilliseconds(milliseconds);

        var providerRenew = async () => await locker.RenewAsync(resource, handle.LeaseId, invalid, AbortToken);
        var handleRenew = async () => await handle.RenewAsync(invalid, AbortToken);

        await providerRenew.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await handleRenew.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    public virtual async Task should_timeout_when_try_to_lock_acquired_resource()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        Logger.LogInformation("################## Acquiring lock #1");
        var testLock = await locker.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromMilliseconds(250) }
        );
        Logger.LogInformation(testLock != null ? "Acquired lock #1" : "Unable to acquire lock #1");
        testLock.Should().NotBeNull();

        Logger.LogInformation("################## Acquiring lock #2");
        testLock = await locker.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMilliseconds(50) }
        );
        Logger.LogInformation(testLock != null ? "Acquired lock #2" : "Unable to acquire lock #2");
        testLock.Should().BeNull();

        Logger.LogInformation("################## Acquiring lock #3");
        testLock = await locker.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(10) }
        );
        Logger.LogInformation(testLock != null ? "Acquired lock #3" : "Unable to acquire lock #3");
        testLock.Should().NotBeNull();
    }

    [Fact]
    public virtual async Task should_acquire_one_at_a_time_parallel()
    {
        var locker = GetLockProvider();
        var resource = Guid.NewGuid().ToString("N")[..5];
        const int count = 500;
        var counter = 0;

        await Parallel.ForEachAsync(Enumerable.Range(1, count), AbortToken, async (_, ct) =>
        {
            var success = await locker.TryUsingAsync(
                resource,
                () =>
                {
                    Interlocked.Increment(ref counter);
                    return Task.CompletedTask;
                },
                new DistributedLockAcquireOptions { AcquireTimeout = 10.Seconds() },
                ct
            );

            success.Should().BeTrue();
        });

        counter.Should().Be(count);
    }

    [Fact]
    public virtual async Task should_acquire_locks_in_parallel()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);
        const int count = 150;
        var current = 1;
        var used = new List<int>();
        var concurrency = 0;

        await Parallel.ForEachAsync(Enumerable.Range(1, count), AbortToken, async (_, ct) =>
        {
            await using var myLock = await locker.TryAcquireAsync(
                resource,
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = TimeSpan.FromMinutes(2),
                    AcquireTimeout = TimeSpan.FromMinutes(2),
                },
                ct
            );

            myLock.Should().NotBeNull();

            var currentConcurrency = Interlocked.Increment(ref concurrency);
            currentConcurrency.Should().Be(1);

            var item = current;

            // Yielding inside the critical section lets every other worker run while this one holds the lock, so a
            // lock that admits two holders shows up as concurrency above 1.
            await Task.Yield();
            used.Add(item);
            current++;

            Interlocked.Decrement(ref concurrency);
        });

        used.Should().OnlyHaveUniqueItems();
        used.Should().HaveCount(count);
    }

    [Fact]
    public virtual async Task should_lock_one_at_a_time_async()
    {
        var locker = GetLockProvider();

        var successCount = 0;
        var settledCount = 0;
        var resource = Guid.NewGuid().ToString("N")[..5];

        // The holder keeps the lock until every caller has either entered the work or been refused, so the refusals
        // are decided while the lock is genuinely held instead of after a fixed sleep.
        var allSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var lockTasks = Enumerable
                .Range(1, 4)
                .Select(index =>
                    Task.Run(async () =>
                    {
                        if (await doLockedWorkAsync())
                        {
                            Interlocked.Increment(ref successCount);
                            Logger.LogInformation("LockTask{Index} Success", index);
                        }
                        else
                        {
                            settle();
                        }
                    })
                )
                .ToArray();

            await allSettled.Task.Bounded();
            releaseHolder.TrySetResult();
            await Task.WhenAll(lockTasks);

            successCount.Should().Be(1);

            await Task.Run(async () =>
            {
                if (await doLockedWorkAsync())
                {
                    Interlocked.Increment(ref successCount);
                }
            });

            successCount.Should().Be(2);
        }
        finally
        {
            // A broken lock must fail the assertions, not hang on a holder nobody releases.
            releaseHolder.TrySetResult();
            allSettled.TrySetResult();
        }

        void settle()
        {
            if (Interlocked.Increment(ref settledCount) == 4)
            {
                allSettled.TrySetResult();
            }
        }

        Task<bool> doLockedWorkAsync()
        {
            return locker.TryUsingAsync(
                resource: resource,
                work: async () =>
                {
                    settle();
                    await releaseHolder.Task;
                },
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = TimeSpan.FromMinutes(1),
                    AcquireTimeout = TimeSpan.Zero, // No waiting just single try
                }
            );
        }
    }

    #region Observability Tests

    public virtual async Task should_get_expiration_for_locked_resource()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);
        var ttl = TimeSpan.FromMinutes(5);

        await using var handle = await locker.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = ttl },
            AbortToken
        );
        handle.Should().NotBeNull();

        var expiration = await locker.GetExpirationAsync(resource, AbortToken);

        expiration.Should().NotBeNull();
        expiration!.Value.Should().BeCloseTo(ttl, TimeSpan.FromSeconds(5));
    }

    public virtual async Task should_get_lock_info_for_locked_resource()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);
        var ttl = TimeSpan.FromMinutes(5);

        await using var handle = await locker.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = ttl },
            AbortToken
        );
        handle.Should().NotBeNull();

        var info = await locker.GetLockInfoAsync(resource, AbortToken);

        info.Should().NotBeNull();
        info.Resource.Should().Be(resource);
        info.LeaseId.Should().Be(handle.LeaseId);
        info.TimeToLive.Should().NotBeNull();
        info.TimeToLive!.Value.Should().BeCloseTo(ttl, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public virtual async Task should_return_null_observability_when_not_locked()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        (await locker.GetExpirationAsync(resource, AbortToken)).Should().BeNull();
        (await locker.GetLockInfoAsync(resource, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_list_active_locks()
    {
        var locker = GetLockProvider();
        var resource1 = $"list-test-{Faker.Random.String2(3, 10)}";
        var resource2 = $"list-test-{Faker.Random.String2(3, 10)}";

        await using var handle1 = await locker.TryAcquireAsync(resource1);
        await using var handle2 = await locker.TryAcquireAsync(resource2);

        handle1.Should().NotBeNull();
        handle2.Should().NotBeNull();

        var locks = await locker.ListActiveLocksAsync();

        locks.Should().Contain(l => l.Resource == resource1);
        locks.Should().Contain(l => l.Resource == resource2);
    }

    [Fact]
    public virtual async Task should_get_active_locks_count()
    {
        var locker = GetLockProvider();

        var initialCount = await locker.GetActiveLocksCountAsync();

        var resource = $"count-test-{Faker.Random.String2(3, 10)}";
        await using var handle = await locker.TryAcquireAsync(resource);
        handle.Should().NotBeNull();

        var countAfterAcquire = await locker.GetActiveLocksCountAsync();
        countAfterAcquire.Should().BeGreaterThan(initialCount);
    }

    /// <summary>
    /// Released locks must leave no trace that reads as held. The check is scoped to this test's resource
    /// because shared stores may carry other tests' locks, so the global count is not a stable signal here.
    /// </summary>
    [Fact]
    public virtual async Task should_drop_released_lock_from_active_locks()
    {
        var locker = GetLockProvider();
        var resource = $"released-{Faker.Random.String2(3, 10)}";

        var handle = await locker.TryAcquireAsync(resource, cancellationToken: AbortToken);
        handle.Should().NotBeNull();
        await handle!.ReleaseAsync();

        (await locker.GetLockInfoAsync(resource, AbortToken)).Should().BeNull();
        (await locker.GetExpirationAsync(resource, AbortToken)).Should().BeNull();
        (await locker.ListActiveLocksAsync(AbortToken)).Should().NotContain(l => l.Resource == resource);
    }

    #endregion

    #region Fencing Tests

    /// <summary>
    /// A fencing token protects downstream writes only if every later grant outranks every earlier one,
    /// including grants made after the resource was released and its storage entry possibly dropped.
    /// </summary>
    [Fact]
    public virtual async Task should_issue_greater_fencing_token_after_release_than_any_before()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 20);
        var tokens = new List<LockFencingToken>();

        for (var i = 0; i < 3; i++)
        {
            var handle = await locker.TryAcquireAsync(resource, cancellationToken: AbortToken);
            handle.Should().NotBeNull();
            handle!.FencingToken.Should().NotBeNull();
            tokens.Add(handle.FencingToken!.Value);
            await handle.ReleaseAsync();
        }

        tokens[1].Should().BeGreaterThan(tokens[0]);
        tokens[2].Should().BeGreaterThan(tokens[1]);
    }

    #endregion

    #region Lease Monitoring Tests

    [Fact]
    public virtual async Task should_expose_none_handle_lost_token_without_monitoring()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        await using var handle = await locker.TryAcquireAsync(resource);

        handle.Should().NotBeNull();
        handle!.LostToken.Should().Be(CancellationToken.None);
    }

    /// <summary>
    /// A clean release is not lease loss. Consumers register on <see cref="IDistributedLease.LostToken"/>
    /// to abort protected work when the lock is genuinely gone, so an ordinary release must leave that
    /// token uncancelled — otherwise every successful <c>await using</c> raises a spurious loss alarm.
    /// Every provider that can observe loss owes this behavior, so it is pinned here rather than per provider.
    /// </summary>
    [Fact]
    public virtual async Task should_not_fire_handle_lost_token_on_clean_release()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        var handle = await locker.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(30),
                Monitoring = LockMonitoringMode.Monitor,
            },
            AbortToken
        );

        handle.CanObserveLoss.Should().BeTrue();
        handle.LostToken.IsCancellationRequested.Should().BeFalse();

        var lostToken = handle.LostToken;
        var lostCallbackFired = 0;
        await using var registration = lostToken.Register(() => Interlocked.Exchange(ref lostCallbackFired, 1));

        await handle.ReleaseAsync();
        await handle.DisposeAsync();

        Volatile
            .Read(ref lostCallbackFired)
            .Should()
            .Be(0, "an explicit release is not lease loss and must not fire LostToken registrations");
        lostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_keep_lock_alive_when_auto_extend_is_enabled_smoke()
    {
        // Provider-level smoke test using real timers with a generous budget so wall-clock jitter
        // does not flake CI. Deterministic auto-extend / handle-lost coverage lives in
        // LeaseLifecycleIntegrationTests under FakeTimeProvider.
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 10);

        await using var handle = await locker.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(1),
                Monitoring = LockMonitoringMode.AutoExtend,
            }
        );

        handle.Should().NotBeNull();

        // The lease must truly outlive its 1 s TTL: each store enforces it on its own clock and the auto-extend loop
        // runs on real timers, so no fake clock moves either.
        // real-wait: the 1 s lease is enforced by the store's own clock (a Redis TTL, an in-process expiry timer)
        await Task.Delay(TimeSpan.FromMilliseconds(1600), AbortToken);

        (await locker.IsLockedAsync(resource, AbortToken)).Should().BeTrue();
        handle!.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    /// <summary>
    /// Connection-scoped providers back the lock with a dedicated session. When that session dies silently
    /// (network drop with no RST, or an out-of-band <c>KILL</c>), the provider's active liveness probe must
    /// surface the loss by cancelling the handle's <see cref="IDistributedLease.LostToken"/>. The probe
    /// runs on a bounded cadence, so the wait here is generous on purpose. Only wired by providers that
    /// override <see cref="KillLockHoldingConnectionAsync"/>.
    /// </summary>
    public virtual async Task should_fire_handle_lost_token_when_lock_holding_connection_dies()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 20);

        await using var handle = await locker.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { Monitoring = LockMonitoringMode.Monitor },
            cancellationToken: AbortToken
        );

        handle.LostToken.CanBeCanceled.Should().BeTrue();
        handle.LostToken.IsCancellationRequested.Should().BeFalse();

        // Kill the lock-holding session out-of-band; the provider's probe should observe the dead connection.
        await KillLockHoldingConnectionAsync(handle, AbortToken);

        // Probe cadence is provider configuration (up to 30s by default); wait for the lost token itself, with a
        // ceiling above that cadence.
        await _WaitForLostTokenAsync(handle.LostToken);

        handle
            .LostToken.IsCancellationRequested.Should()
            .BeTrue("the lock-holding connection died and the probe should detect it");
    }

    /// <summary>
    /// Once a connection-scoped provider has observed the holding connection die, renewal reports the loss through
    /// both the handle and the provider instead of claiming a lock the database already dropped. Only wired by
    /// providers that override <see cref="KillLockHoldingConnectionAsync"/>.
    /// </summary>
    public virtual async Task should_not_renew_after_lock_holding_connection_dies()
    {
        var locker = GetLockProvider();
        var resource = Faker.Random.String2(3, 20);

        await using var handle = await locker.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { Monitoring = LockMonitoringMode.Monitor, ReleaseOnDispose = false },
            cancellationToken: AbortToken
        );

        (await handle.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();

        await KillLockHoldingConnectionAsync(handle, AbortToken);

        // Probe cadence is provider configuration (up to 30s by default); wait for the loss to be observed before
        // asserting on renewal.
        await _WaitForLostTokenAsync(handle.LostToken);

        handle.LostToken.IsCancellationRequested.Should().BeTrue("the probe should detect the dead connection");
        (await handle.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
        (await locker.RenewAsync(resource, handle.LeaseId, cancellationToken: AbortToken)).Should().BeFalse();
    }

    #endregion

    /// <summary>
    /// Waits for <paramref name="lostToken"/> to be cancelled by the provider's liveness probe, which runs on a cadence
    /// of up to 30 s by default, so the ceiling sits above that cadence. Waits on the token itself, independent of
    /// <c>AbortToken</c>; a loss that never arrives fails the test with a <see cref="TimeoutException"/>.
    /// </summary>
    private static async Task _WaitForLostTokenAsync(CancellationToken lostToken)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lostToken.Register(() => lost.TrySetResult());

        await lost.Task.Bounded(TimeSpan.FromSeconds(40));
    }
}
