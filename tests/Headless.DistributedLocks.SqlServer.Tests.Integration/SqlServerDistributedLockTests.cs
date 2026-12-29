// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless.DistributedLocks;
using Headless.DistributedLocks.SqlServer;
using Headless.Hosting.Schema;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

[Collection<SqlServerDistributedLockFixture>]
public sealed class SqlServerDistributedLockTests(SqlServerDistributedLockFixture fixture) : TestBase
{
    [Fact]
    public async Task should_issue_a_higher_token_to_the_next_holder_when_the_first_holders_session_is_killed()
    {
        // given
        var keyPrefix = _NewKeyPrefix();
        var resource = Faker.Random.AlphaNumeric(12);
        await using var firstProvider = _CreateProvider(keyPrefix);
        await using var secondProvider = _CreateProvider(keyPrefix);
        await firstProvider.GetRequiredService<SchemaRunner>().ApplyAsync(AbortToken);
        var first = await firstProvider
            .GetRequiredService<IDistributedLock>()
            .AcquireAsync(resource, cancellationToken: AbortToken);

        // when (the server ends the first holder's session, which drops its application lock)
        await _KillAsync(await _SessionHoldingAsync(SqlServerResourceName.Encode(keyPrefix + resource)));
        await using var second = await secondProvider
            .GetRequiredService<IDistributedLock>()
            .AcquireAsync(
                resource,
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(10) },
                AbortToken
            );

        // then (a write fenced by the dead holder's token is rejected once the new holder's token is recorded)
        second.FencingToken!.Value.Should().BeGreaterThan(first.FencingToken!.Value);
    }

    [Fact]
    public async Task should_refuse_a_contended_fenced_acquire_without_consuming_a_token()
    {
        // given (the fenced grant batch takes its not-granted branch when another session holds the lock)
        var keyPrefix = _NewKeyPrefix();
        var resource = Faker.Random.AlphaNumeric(12);
        await using var firstProvider = _CreateProvider(keyPrefix);
        await using var secondProvider = _CreateProvider(keyPrefix);
        await firstProvider.GetRequiredService<SchemaRunner>().ApplyAsync(AbortToken);
        var secondLocks = secondProvider.GetRequiredService<IDistributedLock>();
        await using var first = await firstProvider
            .GetRequiredService<IDistributedLock>()
            .AcquireAsync(resource, cancellationToken: AbortToken);
        var firstToken = first.FencingToken!.Value.Value;

        // when
        var refused = await secondLocks.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        await first.ReleaseAsync();
        await using var next = await secondLocks.AcquireAsync(resource, cancellationToken: AbortToken);

        // then (the key prefix has its own sequence, so a refused attempt that drew a value would make this first + 2)
        refused.Should().BeNull();
        next.FencingToken!.Value.Value.Should().Be(firstToken + 1);
    }

    [Fact]
    public async Task should_issue_no_token_when_fencing_is_disabled()
    {
        // given (no schema runner: with fencing off the acquire must not touch a fence sequence at all)
        await using var provider = _CreateProvider(enableFencing: false);
        var locks = provider.GetRequiredService<IDistributedLock>();

        // when
        await using var handle = await locks.AcquireAsync(Faker.Random.AlphaNumeric(12), cancellationToken: AbortToken);

        // then
        handle.FencingToken.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_acquire_contend_and_release_transaction_lock_on_commit(bool synchronous)
    {
        // Synchronous DbTransaction overloads serve EF Core SavingChanges interceptors; async overloads take SqlTransaction.
        var resource = Faker.Random.AlphaNumeric(12);

        await using var holderConnection = await _OpenAsync();
        await using var holderTransaction = await holderConnection.BeginTransactionAsync(AbortToken);
        await using var contenderConnection = await _OpenAsync();
        await using var contenderTransaction = await contenderConnection.BeginTransactionAsync(AbortToken);

        if (synchronous)
        {
            SqlServerDistributedLock.AcquireWithTransaction(resource, holderTransaction);
            SqlServerDistributedLock
                .TryAcquireWithTransaction(resource, contenderTransaction, TimeSpan.Zero)
                .Should()
                .BeFalse();
        }
        else
        {
            await SqlServerDistributedLock.AcquireWithTransactionAsync(
                resource,
                (SqlTransaction)holderTransaction,
                cancellationToken: AbortToken
            );
            (
                await SqlServerDistributedLock.TryAcquireWithTransactionAsync(
                    resource,
                    (SqlTransaction)contenderTransaction,
                    TimeSpan.Zero,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .BeFalse();
        }

        await holderTransaction.CommitAsync(AbortToken);

        if (synchronous)
        {
            SqlServerDistributedLock
                .TryAcquireWithTransaction(resource, contenderTransaction, TimeSpan.Zero)
                .Should()
                .BeTrue();
        }
        else
        {
            (await _CanTakeTransactionLockAsync(resource)).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_succeed_when_the_transaction_already_holds_the_lock(bool synchronous)
    {
        // given — the transaction is the owner, so acquiring again is granted on every wait shape
        var resource = Faker.Random.AlphaNumeric(12);

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        if (synchronous)
        {
            SqlServerDistributedLock.AcquireWithTransaction(resource, transaction);

            var act = () =>
                SqlServerDistributedLock.AcquireWithTransaction(resource, transaction, TimeSpan.FromSeconds(1));

            act.Should().NotThrow();
            SqlServerDistributedLock.TryAcquireWithTransaction(resource, transaction, TimeSpan.Zero).Should().BeTrue();
        }
        else
        {
            var sqlTransaction = (SqlTransaction)transaction;
            await SqlServerDistributedLock.AcquireWithTransactionAsync(
                resource,
                sqlTransaction,
                cancellationToken: AbortToken
            );
            await SqlServerDistributedLock.AcquireWithTransactionAsync(
                resource,
                sqlTransaction,
                Timeout.InfiniteTimeSpan,
                cancellationToken: AbortToken
            );
            (
                await SqlServerDistributedLock.TryAcquireWithTransactionAsync(
                    resource,
                    sqlTransaction,
                    TimeSpan.Zero,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .BeTrue();
        }

        // then — and one commit releases it
        await transaction.CommitAsync(AbortToken);
        (await _CanTakeTransactionLockAsync(resource)).Should().BeTrue();
    }

    [Fact]
    public async Task should_surface_a_cancelled_transaction_acquire_as_cancellation_and_keep_the_transaction_usable()
    {
        // given — another session holds the resource, so the transaction-owned acquire waits server-side
        var resource = Faker.Random.AlphaNumeric(12);
        await using var holderConnection = await _HoldSessionLockAsync(resource);

        await using var connection = await _OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));

        // when
        var act = async () =>
            await SqlServerDistributedLock.TryAcquireWithTransactionAsync(
                resource,
                transaction,
                TimeSpan.FromSeconds(30),
                cancellationToken: cancellation.Token
            );

        // then — SqlClient's in-flight cancel is reported as cancellation, the transaction owns no lock, and the
        // transaction stays committable
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _LockModeAsync(connection, transaction, resource, "Transaction")).Should().Be("NoLock");
        (await _TransactionStateAsync(connection, transaction)).Should().Be(1);
        await transaction.CommitAsync(AbortToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_surface_a_cancelled_session_acquire_as_cancellation_and_hold_nothing(
        bool cancelBeforeStart
    )
    {
        // given
        var resource = Faker.Random.AlphaNumeric(12);
        await using var holderConnection = cancelBeforeStart ? null : await _HoldSessionLockAsync(resource);
        await using var connection = await _OpenAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        if (cancelBeforeStart)
        {
            await cancellation.CancelAsync();
        }
        else
        {
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));
        }

        // when
        var act = async () =>
            await SqlServerApplicationLock.TryAcquireSessionAsync(
                connection,
                _Encode(resource),
                isShared: false,
                cancelBeforeStart ? TimeSpan.Zero : TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(30),
                fenceSequence: null,
                cancellation.Token
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _LockModeAsync(connection, transaction: null, resource, "Session")).Should().Be("NoLock");
    }

    [Fact]
    public async Task should_propagate_a_killed_session_without_attempting_a_release()
    {
        // given — the transaction-owned acquire waits behind another session's hold
        var resource = Faker.Random.AlphaNumeric(12);
        await using var holderConnection = await _HoldSessionLockAsync(resource);

        await using var connection = await _OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken);
        var sessionId = await _SessionIdAsync(connection, transaction);

        // when — the server ends the waiting session, which takes its locks with it
        var acquire = Task.Run(
            () =>
                SqlServerApplicationLock.TryAcquireTransaction(
                    transaction,
                    _Encode(resource),
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromSeconds(30)
                ),
            AbortToken
        );
        await _WaitUntilBlockedAsync(sessionId);
        await _KillAsync(sessionId);

        // then — the connection failure itself is reported
        await acquire.Awaiting(x => x).Should().ThrowAsync<SqlException>();
        connection.State.Should().NotBe(System.Data.ConnectionState.Open);
    }

    [Fact]
    public async Task should_hash_long_resource_names_and_acquire_successfully()
    {
        await using var provider = _CreateProvider(enableFencing: false);
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = new string('x', SqlServerDistributedLockFieldLimits.MaxResourceNameLength + 100);

        await using var handle = await locks.AcquireAsync(resource, cancellationToken: AbortToken);

        handle.Resource.Should().Be(resource);
        (await locks.IsLockedAsync(resource, AbortToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_database_lock_held_by_separate_provider(bool readLock)
    {
        var keyPrefix = _NewKeyPrefix();
        await using var firstProvider = _CreateProvider(keyPrefix, enableFencing: false);
        await using var secondProvider = _CreateProvider(keyPrefix, enableFencing: false);
        var resource = Faker.Random.AlphaNumeric(12);

        if (readLock)
        {
            var firstLocks = firstProvider.GetRequiredService<IDistributedReadWriteLock>();
            var secondLocks = secondProvider.GetRequiredService<IDistributedReadWriteLock>();
            await using var handle = await firstLocks.AcquireReadLockAsync(resource, cancellationToken: AbortToken);

            (await secondLocks.IsReadLockedAsync(resource, AbortToken)).Should().BeTrue();

            // Cross-process reader counts are presence-only on SQL Server: APPLOCK_TEST reports the lock mode but not a
            // holder count, so a remotely-held read lock reads as 1 regardless of how many remote readers hold it.
            (await secondLocks.GetReaderCountAsync(resource, AbortToken)).Should().Be(1);
            return;
        }

        await using var exclusive = await firstProvider
            .GetRequiredService<IDistributedLock>()
            .AcquireAsync(resource, cancellationToken: AbortToken);

        (await secondProvider.GetRequiredService<IDistributedLock>().IsLockedAsync(resource, AbortToken))
            .Should()
            .BeTrue();
        (await secondProvider.GetRequiredService<IDistributedReadWriteLock>().IsWriteLockedAsync(resource, AbortToken))
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_mutually_exclude_provider_and_transaction_apis_on_same_resource()
    {
        var keyPrefix = _NewKeyPrefix();
        await using var provider = _CreateProvider(keyPrefix, enableFencing: false);
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        // Hold the lock via the provider (session-scoped, KeyPrefix-encoded).
        await using var providerLock = await locks.AcquireAsync(resource, cancellationToken: AbortToken);

        // A same-resource transaction acquire must observe the conflict because both APIs encode KeyPrefix + resource.
        await using var contenderConnection = await _OpenAsync();
        await using var contenderTransaction = (SqlTransaction)
            await contenderConnection.BeginTransactionAsync(AbortToken);

        var acquired = await SqlServerDistributedLock.TryAcquireWithTransactionAsync(
            resource,
            contenderTransaction,
            TimeSpan.Zero,
            keyPrefix: keyPrefix,
            cancellationToken: AbortToken
        );

        acquired.Should().BeFalse();
    }

    [Fact]
    public async Task should_report_transaction_owned_lock_as_locked_from_separate_connection()
    {
        var keyPrefix = _NewKeyPrefix();
        await using var provider = _CreateProvider(keyPrefix, enableFencing: false);
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(12);

        await using var holderConnection = await _OpenAsync();
        await using var holderTransaction = (SqlTransaction)await holderConnection.BeginTransactionAsync(AbortToken);
        await SqlServerDistributedLock.AcquireWithTransactionAsync(
            resource,
            holderTransaction,
            keyPrefix: keyPrefix,
            cancellationToken: AbortToken
        );

        // The probe (APPLOCK_TEST on a separate connection) must see the transaction-owned exclusive lock as a
        // conflict, even though it is held under the Transaction owner.
        (await locks.IsLockedAsync(resource, AbortToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_wait_for_a_running_liveness_probe_before_finishing_gate_operation(bool teardownStorage)
    {
        // given (a probe owns the connection gate, so its command is in flight on the held connection)
        var timeProvider = new FakeTimeProvider();
        var probeOwnsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var storage = _CreateStorage(
            timeProvider,
            keyPrefix: teardownStorage ? DistributedLockOptions.DefaultKeyPrefix : _NewKeyPrefix(),
            probeGateAcquiredAsync: async () =>
            {
                probeOwnsGate.TrySetResult();
                await resumeProbe.Task.Bounded();
            }
        );
        var resource = Faker.Random.AlphaNumeric(12);
        var handle = await storage.TryAcquireAsync(
            resource,
            Guid.NewGuid().ToString("N"),
            isShared: false,
            observeLoss: true,
            AbortToken
        );
        handle.Should().NotBeNull();

        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await probeOwnsGate.Task.Bounded();

        // when (either a clean release or storage teardown starts while the probe still runs)
        var operation = teardownStorage ? storage.DisposeAsync().AsTask() : handle!.ReleaseAsync(AbortToken).AsTask();
        var waitedForProbe = !operation.IsCompleted;

        resumeProbe.TrySetResult();
        await operation.WaitAsync(AbortToken).Bounded();

        // then
        waitedForProbe.Should().BeTrue();
        handle!.ConnectionLostToken.IsCancellationRequested.Should().Be(teardownStorage);
    }

    [Fact]
    public async Task should_free_the_application_lock_when_a_lock_whose_probe_failed_is_disposed_as_lost()
    {
        // given (a failed probe reports the lock lost but leaves its connection open, still holding the application lock)
        var timeProvider = new FakeTimeProvider();
        await using var storage = _CreateStorage(timeProvider, probeGateAcquiredAsync: () =>
            throw new TimeoutException("Simulated probe failure.")
        );
        var resource = Faker.Random.AlphaNumeric(12);
        var handle = await storage.TryAcquireAsync(
            resource,
            Guid.NewGuid().ToString("N"),
            isShared: false,
            observeLoss: true,
            AbortToken
        );
        handle.Should().NotBeNull();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lostRegistration = handle!.ConnectionLostToken.Register(() => lost.TrySetResult());

        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await lost.Task.Bounded();
        (await _CanTakeExclusiveSessionLockAsync(resource)).Should().BeFalse();

        // when (the provider is torn down, disposing the still-registered lock as lost)
        await storage.DisposeAsync();

        // then (the session was ended rather than pooled, so a second holder takes the lock on its first attempt)
        await using var secondStorage = _CreateStorage(pooling: false);
        var second = await secondStorage.TryAcquireAsync(
            resource,
            Guid.NewGuid().ToString("N"),
            isShared: false,
            observeLoss: false,
            AbortToken
        );
        second.Should().NotBeNull();
        await second!.ReleaseAsync(AbortToken);
    }

    [Fact]
    public async Task should_free_the_application_lock_when_its_release_throws()
    {
        // given (a release that fails before it reaches the server leaves the lock held on its session)
        await using var storage = _CreateStorage(beforeReleaseAsync: () =>
            throw new InvalidOperationException("Simulated release failure.")
        );
        var resource = Faker.Random.AlphaNumeric(12);
        var handle = await storage.TryAcquireAsync(
            resource,
            Guid.NewGuid().ToString("N"),
            isShared: false,
            observeLoss: false,
            AbortToken
        );
        handle.Should().NotBeNull();

        // when
        var release = async () => await handle!.ReleaseAsync(AbortToken);

        // then (the session is ended rather than pooled, so the lock does not outlive the failed release)
        await release.Should().ThrowAsync<InvalidOperationException>();
        (await _WaitUntilSessionLockFreeAsync(resource, TimeSpan.FromSeconds(5))).Should().BeTrue();
    }

    [Fact]
    public async Task should_free_the_application_lock_when_acquire_cleanup_fails()
    {
        // given (the server granted the lock, then the acquire failed and so did its cleanup release)
        await using var storage = _CreateStorage(afterAcquireSessionAsync: () =>
            throw new LockCleanupFailedException(
                [
                    new TimeoutException("Simulated acquire failure."),
                    new TimeoutException("Simulated cleanup failure."),
                ],
                "Simulated cleanup failure."
            )
        );
        var resource = Faker.Random.AlphaNumeric(12);

        // when
        var acquire = async () =>
            await storage.TryAcquireAsync(
                resource,
                Guid.NewGuid().ToString("N"),
                isShared: false,
                observeLoss: false,
                AbortToken
            );

        // then (the session is ended rather than pooled, so the lock does not outlive the failed cleanup)
        await acquire.Should().ThrowAsync<LockCleanupFailedException>();
        (await _WaitUntilSessionLockFreeAsync(resource, TimeSpan.FromSeconds(5))).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_deadlock_when_lost_token_callback_synchronously_releases_lock()
    {
        // given — a monitored lock whose liveness probe fails and fires ConnectionLostToken
        var timeProvider = new FakeTimeProvider();
        var storage = _CreateStorage(timeProvider, probeGateAcquiredAsync: () =>
            throw new TimeoutException("Simulated probe failure.")
        );
        var resource = Faker.Random.AlphaNumeric(12);
        var handle = await storage.TryAcquireAsync(
            resource,
            Guid.NewGuid().ToString("N"),
            isShared: false,
            observeLoss: true,
            AbortToken
        );
        handle.Should().NotBeNull();

        var callbackFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = handle!.ConnectionLostToken.Register(() =>
        {
            handle.ReleaseAsync(AbortToken).AsTask().GetAwaiter().GetResult();
            callbackFinished.TrySetResult();
        });

        try
        {
            // when — the probe fails and fires the callback
            timeProvider.Advance(TimeSpan.FromSeconds(30));

            // then — synchronous release inside the callback completes without deadlocking on _probeTask
            await callbackFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }
        finally
        {
            if (callbackFinished.Task.IsCompletedSuccessfully)
            {
                await registration.DisposeAsync();
                await storage.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task should_exclude_lost_lock_from_inspection_and_query_database_instead()
    {
        // given — a monitored lock whose holding SQL Server session is killed and whose probe detects the loss
        var timeProvider = new FakeTimeProvider();
        await using var storage = _CreateStorage(timeProvider, pooling: false);
        var resource = Faker.Random.AlphaNumeric(12);
        var handle = await storage.TryAcquireAsync(
            resource,
            Guid.NewGuid().ToString("N"),
            isShared: false,
            observeLoss: true,
            AbortToken
        );
        handle.Should().NotBeNull();

        var holdingSessionId = await _FindSessionHoldingAppLockAsync(resource);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = handle!.ConnectionLostToken.Register(() => lost.TrySetResult());

        // when — kill the holding session so SQL Server releases the applock, then trigger the probe
        await _KillAsync(holdingSessionId);
        (await _WaitUntilSessionLockFreeAsync(resource, TimeSpan.FromSeconds(5))).Should().BeTrue();
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await lost.Task.Bounded();

        // then — inspection skips the dead registry entry and queries SQL Server
        (await storage.IsLockedAsync(resource, cancellationToken: AbortToken)).Should().BeFalse();
        (await storage.GetLocksCountAsync(resource, cancellationToken: AbortToken)).Should().Be(0);
        (await storage.GetLocalLeaseIdAsync(resource, AbortToken)).Should().BeNull();
        (await storage.ListActiveLocksAsync(AbortToken)).Should().BeEmpty();
        (await storage.GetActiveLocksCountAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_throw_and_not_leak_session_lock_when_disposed_before_or_during_acquire()
    {
        // Case 1: disposed before TryAcquireAsync
        var resource1 = Faker.Random.AlphaNumeric(12);
        await using var disposedStorage = _CreateStorage();
        await disposedStorage.DisposeAsync();

        var acquireAfterDispose = async () =>
            await disposedStorage.TryAcquireAsync(
                resource1,
                Guid.NewGuid().ToString("N"),
                isShared: false,
                observeLoss: false,
                AbortToken
            );

        await acquireAfterDispose.Should().ThrowAsync<ObjectDisposedException>();
        (await _CanTakeExclusiveSessionLockAsync(resource1)).Should().BeTrue();

        // Case 2: disposed concurrently right after TryAcquireSessionAsync grants the session applock
        var resource2 = Faker.Random.AlphaNumeric(12);
        SqlServerConnectionScopedLockStorage? racingStorage = null;
        racingStorage = _CreateStorage(afterAcquireSessionAsync: async () => await racingStorage!.DisposeAsync());

        var acquireDuringDispose = async () =>
            await racingStorage.TryAcquireAsync(
                resource2,
                Guid.NewGuid().ToString("N"),
                isShared: false,
                observeLoss: false,
                AbortToken
            );

        await acquireDuringDispose.Should().ThrowAsync<ObjectDisposedException>();
        (await _WaitUntilSessionLockFreeAsync(resource2, TimeSpan.FromSeconds(5))).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_race_release_and_storage_dispose_on_same_held_lock()
    {
        // given — determine which of two lease ids ConcurrentDictionary enumerates first in this process so
        // DisposeAsync reliably pauses on the first lock's probe while still holding the snapshot that contains
        // the second lock.
        var leaseA = Guid.NewGuid().ToString("N");
        var leaseB = Guid.NewGuid().ToString("N");
        var orderProbe = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        orderProbe[leaseA] = 1;
        orderProbe[leaseB] = 2;
        var firstLeaseId = orderProbe.Keys.First();
        var secondLeaseId = orderProbe.Keys.Last();

        var timeProvider = new FakeTimeProvider();
        var probeOwnsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var storage = _CreateStorage(
            timeProvider,
            probeGateAcquiredAsync: async () =>
            {
                probeOwnsGate.TrySetResult();
                await resumeProbe.Task.Bounded();
            },
            beforeReleaseAsync: async () =>
            {
                releaseStarted.TrySetResult();
                await resumeRelease.Task.Bounded();
            }
        );

        var resourceA = Faker.Random.AlphaNumeric(12);
        var resourceB = Faker.Random.AlphaNumeric(12);
        var handleA = await storage.TryAcquireAsync(
            resourceA,
            leaseA,
            isShared: false,
            observeLoss: string.Equals(leaseA, firstLeaseId, StringComparison.Ordinal),
            AbortToken
        );
        var handleB = await storage.TryAcquireAsync(
            resourceB,
            leaseB,
            isShared: false,
            observeLoss: string.Equals(leaseB, firstLeaseId, StringComparison.Ordinal),
            AbortToken
        );
        handleA.Should().NotBeNull();
        handleB.Should().NotBeNull();

        var secondHandle = string.Equals(leaseA, secondLeaseId, StringComparison.Ordinal) ? handleA! : handleB!;
        var secondResource = string.Equals(leaseA, secondLeaseId, StringComparison.Ordinal) ? resourceA : resourceB;

        // Pause DisposeAsync on the first lock's liveness probe after it has started iterating _heldByLeaseId.
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await probeOwnsGate.Task.Bounded();

        var disposeTask = storage.DisposeAsync().AsTask();

        // when — the second lock begins a clean release while DisposeAsync is paused on the first lock, then
        // DisposeAsync resumes and reaches the second lock's slot.
        var releaseTask = secondHandle.ReleaseAsync(AbortToken).AsTask();
        await releaseStarted.Task.Bounded();

        resumeProbe.TrySetResult();
        await disposeTask.Bounded();

        resumeRelease.TrySetResult();
        await releaseTask.Bounded();

        // then — release completes cleanly without ObjectDisposedException or false loss signal
        secondHandle.ConnectionLostToken.IsCancellationRequested.Should().BeFalse();
        (await _CanTakeExclusiveSessionLockAsync(secondResource)).Should().BeTrue();
    }

    private async Task<short> _FindSessionHoldingAppLockAsync(string resource)
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (1) request_session_id
            FROM sys.dm_tran_locks
            WHERE resource_type = N'APPLICATION'
              AND request_status = N'GRANT'
              AND resource_description LIKE N'%' + @resource + N'%'
              AND request_session_id <> @@SPID;
            """;
        command.Parameters.AddWithValue("resource", _Encode(resource));
        var result = await command.ExecuteScalarAsync(AbortToken);
        result.Should().NotBeNull("the holding session must be found in sys.dm_tran_locks");

        return Convert.ToInt16(result, CultureInfo.InvariantCulture);
    }

    private async Task<bool> _WaitUntilSessionLockFreeAsync(string resource, TimeSpan within)
    {
        // Unpooled, so closing the probe ends its session and frees the lock it took. A blocking sp_getapplock queues
        // behind the failed session and is granted the moment SQL Server tears that session down: the server's own
        // wake-up is the signal, and a lock that leaked is never granted within the timeout.
        var builder = new SqlConnectionStringBuilder(fixture.ConnectionString) { Pooling = false };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = N'Exclusive',
                @LockOwner = N'Session',
                @LockTimeout = @timeoutMs,
                @DbPrincipal = N'public';
            SELECT @result;
            """;
        command.Parameters.AddWithValue("resource", _Encode(resource));
        command.Parameters.AddWithValue("timeoutMs", (int)within.TotalMilliseconds);

        // 0 and 1 are the granted codes; -1 is the timeout.
        return Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture) >= 0;
    }

    private async Task<bool> _CanTakeExclusiveSessionLockAsync(string resource)
    {
        // Unpooled, so the probe can never be handed the pooled session that holds the lock: APPLOCK_TEST on the owning
        // session reports the lock as available.
        var builder = new SqlConnectionStringBuilder(fixture.ConnectionString) { Pooling = false };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT APPLOCK_TEST(N'public', @resource, N'Exclusive', N'Session');";
        command.Parameters.AddWithValue("resource", _Encode(resource));

        return Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture) == 1;
    }

    [Fact]
    public async Task should_apply_configured_command_timeout_to_session_release_and_cleanup_commands()
    {
        // given — configure a non-default CommandTimeout (7s, distinct from ADO.NET's 30s default)
        var configuredTimeout = TimeSpan.FromSeconds(7);
        var keyPrefix = _NewKeyPrefix();
        var sessionResource = Faker.Random.AlphaNumeric(12);
        var setFirstResource = Faker.Random.AlphaNumeric(12);
        var setContendedResource = Faker.Random.AlphaNumeric(12);

        var observedReleaseTimeouts = new ConcurrentBag<(string Resource, int TimeoutSeconds)>();
        using var subscription = _SubscribeToReleaseCommandTimeouts(observedReleaseTimeouts);

        // when (1) — acquire and release a session lock through SqlServerConnectionScopedLockStorage
        await using (var storage = _CreateStorage(keyPrefix: keyPrefix, commandTimeout: configuredTimeout))
        {
            var handle = await storage.TryAcquireAsync(
                sessionResource,
                Guid.NewGuid().ToString("N"),
                isShared: false,
                observeLoss: false,
                AbortToken
            );
            handle.Should().NotBeNull();
            await storage.ReleaseAsync(handle!, AbortToken);
        }

        // when (2) — trigger transaction-set rollback cleanup (_CreateReleaseIfHeldCommand) on contention
        await using (var blocker = await _HoldSessionLockAsync(setContendedResource))
        await using (var connection = await _OpenAsync())
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken))
        {
            var encodedFirst = _Encode(setFirstResource);
            var encodedContended = _Encode(setContendedResource);

            var acquired = await SqlServerApplicationLock.TryAcquireTransactionSetAsync(
                transaction,
                [(setFirstResource, encodedFirst, false), (setContendedResource, encodedContended, false)],
                TimeSpan.Zero,
                configuredTimeout,
                AbortToken
            );
            acquired.Should().BeFalse();
        }

        // then — both sp_releaseapplock commands carried the configured 7s timeout rather than ADO.NET's 30s default
        var encodedSession = SqlServerResourceName.Encode(keyPrefix + sessionResource);
        var encodedSetFirst = _Encode(setFirstResource);

        observedReleaseTimeouts
            .Where(x => string.Equals(x.Resource, encodedSession, StringComparison.Ordinal))
            .Should()
            .ContainSingle()
            .Which.TimeoutSeconds.Should()
            .Be(7);

        observedReleaseTimeouts
            .Where(x => string.Equals(x.Resource, encodedSetFirst, StringComparison.Ordinal))
            .Should()
            .ContainSingle()
            .Which.TimeoutSeconds.Should()
            .Be(7);
    }

    private static IDisposable _SubscribeToReleaseCommandTimeouts(
        ConcurrentBag<(string Resource, int TimeoutSeconds)> observed
    )
    {
        var innerSubscriptions = new ConcurrentBag<IDisposable>();
        var outer = DiagnosticListener.AllListeners.Subscribe(
            new AnonymousObserver<DiagnosticListener>(listener =>
            {
                if (!string.Equals(listener.Name, "SqlClientDiagnosticListener", StringComparison.Ordinal))
                {
                    return;
                }

                innerSubscriptions.Add(
                    listener.Subscribe(
                        new AnonymousObserver<KeyValuePair<string, object?>>(evt =>
                        {
                            if (
                                !string.Equals(
                                    evt.Key,
                                    "Microsoft.Data.SqlClient.WriteCommandBefore",
                                    StringComparison.Ordinal
                                ) || evt.Value is null
                            )
                            {
                                return;
                            }

                            var command = evt.Value.GetType().GetProperty("Command")?.GetValue(evt.Value) as SqlCommand;
                            if (
                                command is not null
                                && command.CommandText.Contains("sp_releaseapplock", StringComparison.OrdinalIgnoreCase)
                                && command.Parameters.Contains("resource")
                                && command.Parameters["resource"].Value is string resource
                            )
                            {
                                observed.Add((resource, command.CommandTimeout));
                            }
                        })
                    )
                );
            })
        );

        return new CompositeDisposable(outer, innerSubscriptions);
    }

    private sealed class AnonymousObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(T value) => onNext(value);
    }

    private sealed class CompositeDisposable(IDisposable outer, ConcurrentBag<IDisposable> inner) : IDisposable
    {
        public void Dispose()
        {
            outer.Dispose();
            foreach (var item in inner)
            {
                item.Dispose();
            }
        }
    }

    private string _NewKeyPrefix() => $"sqlserver:{Faker.Random.AlphaNumeric(6)}:";

    private SqlServerConnectionScopedLockStorage _CreateStorage(
        TimeProvider? timeProvider = null,
        string? keyPrefix = null,
        bool pooling = true,
        TimeSpan? commandTimeout = null,
        Func<ValueTask>? probeGateAcquiredAsync = null,
        Func<ValueTask>? beforeReleaseAsync = null,
        Func<ValueTask>? afterAcquireSessionAsync = null
    )
    {
        var connectionString = pooling
            ? fixture.ConnectionString
            : new SqlConnectionStringBuilder(fixture.ConnectionString) { Pooling = false }.ConnectionString;

        return new SqlServerConnectionScopedLockStorage(
            Options.Create(
                new SqlServerDistributedLockOptions
                {
                    ConnectionString = connectionString,
                    EnableFencing = false,
                    CommandTimeout = commandTimeout ?? TimeSpan.FromSeconds(30),
                }
            ),
            Options.Create(
                new DistributedLockOptions { KeyPrefix = keyPrefix ?? DistributedLockOptions.DefaultKeyPrefix }
            ),
            Options.Create(new DistributedLocksStorageOptions()),
            timeProvider ?? TimeProvider.System
        )
        {
            ProbeGateAcquiredAsync = probeGateAcquiredAsync,
            BeforeReleaseAsync = beforeReleaseAsync,
            AfterAcquireSessionAsync = afterAcquireSessionAsync,
        };
    }

    private ServiceProvider _CreateProvider(string? keyPrefix = null, bool enableFencing = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = keyPrefix ?? _NewKeyPrefix())
                .UseSqlServer(options =>
                {
                    options.ConnectionString = fixture.ConnectionString;
                    options.EnableFencing = enableFencing;
                })
        );

        return services.BuildServiceProvider();
    }

    private async Task<SqlConnection> _OpenAsync()
    {
        var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private static string _Encode(string resource)
    {
        // The static helpers default to DefaultKeyPrefix, so a raw app lock on this name contends with them.
        return SqlServerResourceName.Encode(DistributedLockOptions.DefaultKeyPrefix + resource);
    }

    private async Task<SqlConnection> _HoldSessionLockAsync(string resource)
    {
        var connection = await _OpenAsync();
        var (acquired, _) = await SqlServerApplicationLock.TryAcquireSessionAsync(
            connection,
            _Encode(resource),
            isShared: false,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(30),
            fenceSequence: null,
            AbortToken
        );
        acquired.Should().BeTrue();

        return connection;
    }

    private async Task<bool> _CanTakeTransactionLockAsync(string resource)
    {
        await using var connection = await _OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken);

        return await SqlServerDistributedLock.TryAcquireWithTransactionAsync(
            resource,
            transaction,
            TimeSpan.Zero,
            cancellationToken: AbortToken
        );
    }

    private static async Task<string> _LockModeAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string resource,
        string owner
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT APPLOCK_MODE(N'public', @resource, @owner)";
        command.Parameters.AddWithValue(nameof(resource), _Encode(resource));
        command.Parameters.AddWithValue(nameof(owner), owner);

        return (string)(await command.ExecuteScalarAsync(AbortToken))!;
    }

    private static async Task<short> _SessionIdAsync(SqlConnection connection, SqlTransaction transaction)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT CAST(@@SPID AS smallint)";

        return (short)(await command.ExecuteScalarAsync(AbortToken))!;
    }

    private async Task _WaitUntilBlockedAsync(short sessionId)
    {
        await using var connection = await _OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = @sessionId AND blocking_session_id <> 0";
        command.Parameters.AddWithValue(nameof(sessionId), sessionId);

        await Eventually.UntilAsync(
            async cancellationToken => (int)(await command.ExecuteScalarAsync(cancellationToken))!,
            blockedRequests => blockedRequests > 0,
            interval: TimeSpan.FromMilliseconds(50)
        );
    }

    private async Task<short> _SessionHoldingAsync(string encodedResource)
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();

        // dm_tran_locks shows at most the first 32 characters of an application lock name; the random key prefix keeps
        // that fragment unique to this test.
        command.CommandText = """
            SELECT TOP (1) CAST(request_session_id AS smallint)
            FROM sys.dm_tran_locks
            WHERE resource_type = N'APPLICATION'
              AND request_owner_type = N'SESSION'
              AND request_status = N'GRANT'
              AND resource_description LIKE N'%' + @fragment + N'%'
            """;
        command.Parameters.AddWithValue("fragment", encodedResource[..Math.Min(encodedResource.Length, 32)]);

        var sessionId = await command.ExecuteScalarAsync(AbortToken);
        sessionId.Should().NotBeNull("the first holder's session must be found");

        return (short)sessionId!;
    }

    private async Task _KillAsync(short sessionId)
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = string.Create(CultureInfo.InvariantCulture, $"KILL {sessionId}");
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private static async Task<int> _TransactionStateAsync(SqlConnection connection, SqlTransaction transaction)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT CAST(XACT_STATE() AS int)";

        return (int)(await command.ExecuteScalarAsync(AbortToken))!;
    }
}
