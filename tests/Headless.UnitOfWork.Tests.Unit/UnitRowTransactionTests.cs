// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Tests;

public sealed class UnitRowTransactionTests : TestBase
{
    [Fact]
    public async Task should_serialize_concurrent_same_key_locks_on_the_same_unit_without_deadlocking_or_leaking()
    {
        var factory = new UnitOfWorkFactory();
        using var table = new InMemoryRowTable<string, string>(static key => key);

        await using var blocker = await factory.BeginAsync(AbortToken);
        var blockerTx = table.Join(blocker);
        await blockerTx.LockAsync("k", AbortToken);

        await using var unit = await factory.BeginAsync(AbortToken);
        var tx = table.Join(unit);

        var first = tx.LockAsync("k", AbortToken).AsTask();
        var second = tx.LockAsync("k", AbortToken).AsTask();

        // While the first lock is waiting on another unit, a non-blocking TryLock on the same unit does not steal it.
        tx.TryLock("k").Should().BeFalse();

        // Releasing the blocker allows both concurrent callers on the same unit to settle without self-deadlocking.
        await blocker.CompleteAsync(AbortToken);

        await Task.WhenAll(first, second).Bounded();

        tx.Stage("k", "v1");
        await unit.CompleteAsync(AbortToken);

        // No leaked lock releaser: a fresh unit can acquire the key immediately.
        await using var next = await factory.BeginAsync(AbortToken);
        table.Join(next).TryLock("k").Should().BeTrue();
        table.Read("k").Should().Be("v1");
    }

    [Fact]
    public async Task should_allow_second_waiter_to_acquire_when_first_waiter_cancels()
    {
        var factory = new UnitOfWorkFactory();
        using var table = new InMemoryRowTable<string, string>(static key => key);

        await using var blocker = await factory.BeginAsync(AbortToken);
        await table.Join(blocker).LockAsync("k", AbortToken);

        await using var unit = await factory.BeginAsync(AbortToken);
        var tx = table.Join(unit);

        using var firstCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var first = tx.LockAsync("k", firstCts.Token).AsTask();
        var second = tx.LockAsync("k", AbortToken).AsTask();

        await firstCts.CancelAsync();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();

        await blocker.CompleteAsync(AbortToken);
        await second.Bounded();

        tx.Stage("k", "v2");
        await unit.CompleteAsync(AbortToken);
        table.Read("k").Should().Be("v2");
    }

    [Fact]
    public async Task should_preserve_earlier_lock_on_same_unit_when_nested_skip_calls_unlock()
    {
        var factory = new UnitOfWorkFactory();
        using var table = new InMemoryRowTable<string, string>(static key => key);

        await using var unit = await factory.BeginAsync(AbortToken);
        var tx = table.Join(unit);

        // First operation acquires the key without staging a write yet.
        await tx.LockAsync("k", AbortToken);

        // Second operation in the same unit re-acquires the key, skips, and unlocks.
        tx.TryLock("k").Should().BeTrue();
        tx.Unlock("k");

        // Another unit must still be blocked because the first operation's acquisition remains held.
        await using var other = await factory.BeginAsync(AbortToken);
        table.Join(other).TryLock("k").Should().BeFalse();

        // Unlocking the first acquisition releases the key when no write was staged.
        tx.Unlock("k");
        table.Join(other).TryLock("k").Should().BeTrue();
    }
}
