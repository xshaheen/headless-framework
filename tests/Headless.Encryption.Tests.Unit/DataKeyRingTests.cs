// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Encryption;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class DataKeyRingTests : TestBase
{
    [Fact]
    public async Task should_keep_single_flight_slot_when_first_waiter_cancels_so_second_caller_joins_same_unwrap()
    {
        // given
        var store = new InMemoryDataKeyStore();
        var unwrapEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnwrap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kek = new ControlledKekProvider(unwrapEntered, releaseUnwrap);
        using var cache = new DataKeyCache(new FakeTimeProvider(), new EncryptionOptions());
        var ring = new DataKeyRing(
            store,
            new KeyEncryptionKeyProviders(kek, []),
            cache,
            NullLogger<DataKeyRing>.Instance
        );

        using (var created = await ring.TryCreateAsync("scope-a", DataKeyKind.Data, 1, false, AbortToken))
        {
            created.Should().NotBeNull();
        }

        var keyId = (await store.GetActiveAsync("scope-a", DataKeyKind.Data, AbortToken))!.KeyId;
        cache.Clear();

        // when: first caller starts unwrapping and cancels while KMS is still in flight
        using var cts = new CancellationTokenSource();
        var first = ring.TryGetAsync(keyId, cts.Token).AsTask();
        await unwrapEntered.Task.WaitAsync(AbortToken);

        await cts.CancelAsync();
        await first.Invoking(static t => t).Should().ThrowAsync<OperationCanceledException>();

        // second caller arrives while the original unwrap is still in flight
        var second = ring.TryGetAsync(keyId, AbortToken).AsTask();
        releaseUnwrap.SetResult();

        using var lease = await second;

        // then: both callers shared one KMS unwrap
        lease.Should().NotBeNull();
        lease!.KeyId.Should().Be(keyId);
        kek.UnwrapCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_clear_single_flight_slot_before_failing_so_immediate_retry_runs_a_fresh_unwrap()
    {
        // given
        var store = new InMemoryDataKeyStore();
        var kek = new FailOnceKekProvider();
        using var cache = new DataKeyCache(new FakeTimeProvider(), new EncryptionOptions());
        var ring = new DataKeyRing(
            store,
            new KeyEncryptionKeyProviders(kek, []),
            cache,
            NullLogger<DataKeyRing>.Instance
        );

        using (var created = await ring.TryCreateAsync("scope-a", DataKeyKind.Data, 1, false, AbortToken))
        {
            created.Should().NotBeNull();
        }

        var keyId = (await store.GetActiveAsync("scope-a", DataKeyKind.Data, AbortToken))!.KeyId;
        cache.Clear();

        // when: two callers join a failing unwrap, and the first immediately retries from its continuation
        var first = ring.TryGetAsync(keyId, AbortToken).AsTask();
        var second = ring.TryGetAsync(keyId, AbortToken).AsTask();
        await kek.Entered.WaitAsync(AbortToken);

        // Attach a synchronous continuation on first's completion to race the slot removal.
        var retryTask = first
            .ContinueWith(
                _ => ring.TryGetAsync(keyId, AbortToken).AsTask(),
                AbortToken,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            )
            .Unwrap();

        kek.ReleaseFailure();

        await first.Invoking(static t => t).Should().ThrowAsync<InvalidOperationException>();
        await second.Invoking(static t => t).Should().ThrowAsync<InvalidOperationException>();

        using var recovered = await retryTask;

        // then
        recovered.Should().NotBeNull();
        recovered!.KeyId.Should().Be(keyId);
        kek.UnwrapCalls.Should().Be(2);
    }

    [Fact]
    public async Task should_throw_instead_of_reporting_key_not_found_when_cache_eviction_repeats()
    {
        // given: cache clears on every unwrap so every acquire round misses while the key exists in the store
        var store = new InMemoryDataKeyStore();
        using var cache = new DataKeyCache(new FakeTimeProvider(), new EncryptionOptions());
        var kek = new ClearingOnUnwrapKekProvider(cache);
        var ring = new DataKeyRing(
            store,
            new KeyEncryptionKeyProviders(kek, []),
            cache,
            NullLogger<DataKeyRing>.Instance
        );

        using (var created = await ring.TryCreateAsync("scope-a", DataKeyKind.Data, 1, false, AbortToken))
        {
            created.Should().NotBeNull();
        }

        var keyId = (await store.GetActiveAsync("scope-a", DataKeyKind.Data, AbortToken))!.KeyId;
        cache.Clear();
        kek.ClearOnUnwrap = true;

        // when
        var byId = async () => await ring.TryGetAsync(keyId, AbortToken);
        var active = async () => await ring.TryGetActiveAsync("scope-a", DataKeyKind.Data, AbortToken);
        var versions = async () => await ring.LeaseVersionsAsync("scope-a", DataKeyKind.Data, AbortToken);

        // then: live keys must never be misreported as missing/shredded or silently omitted
        await byId.Should().ThrowAsync<InvalidOperationException>();
        await active.Should().ThrowAsync<InvalidOperationException>();
        await versions.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed class ControlledKekProvider(TaskCompletionSource unwrapEntered, TaskCompletionSource releaseUnwrap)
        : IKeyEncryptionKeyProvider
    {
        private int _unwrapCalls;

        public string Name => "Controlled";

        public int UnwrapCalls => Volatile.Read(ref _unwrapCalls);

        public ValueTask<WrappedDataKey> WrapAsync(
            ReadOnlyMemory<byte> dataKey,
            KeyWrapContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(new WrappedDataKey { KekId = "v1", Ciphertext = dataKey.ToArray() });

        public async ValueTask<byte[]> UnwrapAsync(
            WrappedDataKey wrapped,
            KeyWrapContext context,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _unwrapCalls);
            unwrapEntered.TrySetResult();
            await releaseUnwrap.Task.ConfigureAwait(false);

            return [.. wrapped.Ciphertext];
        }
    }

    private sealed class FailOnceKekProvider : IKeyEncryptionKeyProvider
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _unwrapCalls;

        public string Name => "FailOnce";

        public Task Entered => _entered.Task;

        public int UnwrapCalls => Volatile.Read(ref _unwrapCalls);

        public void ReleaseFailure() => _release.TrySetResult();

        public ValueTask<WrappedDataKey> WrapAsync(
            ReadOnlyMemory<byte> dataKey,
            KeyWrapContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(new WrappedDataKey { KekId = "v1", Ciphertext = dataKey.ToArray() });

        public async ValueTask<byte[]> UnwrapAsync(
            WrappedDataKey wrapped,
            KeyWrapContext context,
            CancellationToken cancellationToken
        )
        {
            var call = Interlocked.Increment(ref _unwrapCalls);

            if (call == 1)
            {
                _entered.TrySetResult();
                await _release.Task.ConfigureAwait(false);

                throw new InvalidOperationException("transient KMS failure");
            }

            return [.. wrapped.Ciphertext];
        }
    }

    private sealed class ClearingOnUnwrapKekProvider(DataKeyCache cache) : IKeyEncryptionKeyProvider
    {
        public string Name => "Clearing";

        public bool ClearOnUnwrap { get; set; }

        public ValueTask<WrappedDataKey> WrapAsync(
            ReadOnlyMemory<byte> dataKey,
            KeyWrapContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(new WrappedDataKey { KekId = "v1", Ciphertext = dataKey.ToArray() });

        public ValueTask<byte[]> UnwrapAsync(
            WrappedDataKey wrapped,
            KeyWrapContext context,
            CancellationToken cancellationToken
        )
        {
            if (ClearOnUnwrap)
            {
                cache.Clear();
            }

            return ValueTask.FromResult<byte[]>([.. wrapped.Ciphertext]);
        }
    }
}
