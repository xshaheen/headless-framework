// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Http;
using Headless.Idempotency;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

#pragma warning disable CA2025 // False positive: _PostAsync awaits SendAsync before its request disposes; tests only hold the outer task.

namespace Tests;

/// <summary>
/// The idempotency middleware on the in-memory provider, with no database and no container: replay, in-flight
/// rejection and waiting, and the release of a failed attempt. The in-memory provider's own semantics are covered by
/// its conformance run; this proves the HTTP adapter composes with it end to end.
/// </summary>
public sealed class IdempotencyInMemoryEndToEndTests : TestBase
{
    [Fact]
    public async Task should_replay_cached_response_on_identical_retry()
    {
        var key = _UniqueKey();
        await using var app = await _CreateAppAsync();
        using var client = IdempotencyTestApp.CreateClient(app);

        var first = await _PostAsync(client, "/echo", key, "hello");
        var second = await _PostAsync(client, "/echo", key, "hello");

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        (await second.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be(await first.Content.ReadAsStringAsync(AbortToken), "the handler ran once and the retry replayed it");
        first.Headers.Contains(HttpHeaderNames.IdempotentReplayed).Should().BeFalse();
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().ContainSingle().Which.Should().Be("true");
    }

    [Fact]
    public async Task should_409_the_loser_when_concurrent_requests_with_reject_strategy()
    {
        var key = _UniqueKey();
        var gate = new IdempotencyTestApp.TestHandlerGate();
        await using var app = await _CreateAppAsync(handlerGate: gate);
        using var client = IdempotencyTestApp.CreateClient(app);

        var winnerTask = _PostAsync(client, "/echo", key, "hello");
        await gate.WaitForInvocationsAsync(1, TimeSpan.FromSeconds(5));
        var loser = await _PostAsync(client, "/echo", key, "hello");

        loser.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await loser.Content.ReadAsStringAsync(AbortToken)).Should().Contain("g:idempotency_in_flight");

        gate.Release();
        (await winnerTask).StatusCode.Should().Be(HttpStatusCode.Created);
        gate.InvocationCount.Should().Be(1);
    }

    [Fact]
    public async Task should_block_the_loser_until_the_winner_completes_then_replay_with_wait_and_replay()
    {
        var key = _UniqueKey();
        var gate = new IdempotencyTestApp.TestHandlerGate();
        var clock = new TimerSignalingFakeTimeProvider();
        await using var app = await _CreateAppAsync(
            options =>
            {
                options.InFlightStrategy = InFlightStrategy.WaitAndReplay;
                options.InFlightLockTimeout = TimeSpan.FromSeconds(15);
            },
            gate,
            clock
        );
        using var client = IdempotencyTestApp.CreateClient(app);

        var winnerTask = _PostAsync(client, "/echo", key, "hello");
        await gate.WaitForInvocationsAsync(1, TimeSpan.FromSeconds(5));
        var loserTask = _PostAsync(client, "/echo", key, "hello");

        // The loser arms its first poll delay once it saw the winner in flight and cannot move on until the clock does.
        var firstPoll = await clock.WaitForPollDelayAsync(AbortToken);
        clock.Advance(firstPoll);

        // Its peek found the winner still running, so it armed a longer delay instead of finishing.
        var secondPoll = await clock.WaitForPollDelayAsync(AbortToken);
        secondPoll.Should().BeGreaterThan(firstPoll);
        loserTask.IsCompleted.Should().BeFalse("the loser waits on the winner's admission");

        gate.Release();
        var winner = await winnerTask;
        clock.Advance(secondPoll);
        await clock.AdvanceUntilCompletedAsync(loserTask, AbortToken);
        var loser = await loserTask;

        winner.StatusCode.Should().Be(HttpStatusCode.Created);
        loser.StatusCode.Should().Be(HttpStatusCode.Created);
        loser.Headers.Should().Contain(h => h.Key == HttpHeaderNames.IdempotentReplayed);
        (await loser.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be(await winner.Content.ReadAsStringAsync(AbortToken));
        gate.InvocationCount.Should().Be(1);
    }

    [Fact]
    public async Task should_release_and_rerun_the_handler_when_the_response_is_5xx()
    {
        var key = _UniqueKey();
        await using var app = await _CreateAppAsync();
        using var client = IdempotencyTestApp.CreateClient(app);

        var first = await _PostAsync(client, "/status?code=503", key, "");
        var second = await _PostAsync(client, "/status?code=503", key, "");

        first.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        second.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        second
            .Headers.Contains(HttpHeaderNames.IdempotentReplayed)
            .Should()
            .BeFalse("a 5xx releases the admission, so the retry runs the handler again");
    }

    [Theory]
    [InlineData(-600)]
    [InlineData(600)]
    public async Task should_compute_retry_after_from_store_clock_when_app_clock_is_skewed(int appSkewSeconds)
    {
        // given — the store runs on its own clock while the HTTP host's TimeProvider is skewed by 10 minutes
        var storeClock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        var appClock = new FakeTimeProvider(storeClock.GetUtcNow().AddSeconds(appSkewSeconds));

        var storeServices = new ServiceCollection();
        storeServices.AddSingleton<TimeProvider>(storeClock);
        storeServices.AddHeadlessIdempotency(static setup =>
        {
            setup.UseInMemory();
            setup.ConfigureOptions(static options => options.PurgeInterval = null);
        });
        await using var storeProvider = storeServices.BuildServiceProvider();
        var storeOperations = storeProvider.GetRequiredService<IIdempotentOperations>();

        var key = _UniqueKey();
        var gate = new IdempotencyTestApp.TestHandlerGate();
        await using var app = await IdempotencyTestApp.CreateAsync(
            configureStore: services => services.AddSingleton(storeOperations),
            configure: static options => options.InFlightLease = TimeSpan.FromSeconds(30),
            handlerGate: gate,
            configureServices: services => services.AddSingleton<TimeProvider>(appClock)
        );
        using var client = IdempotencyTestApp.CreateClient(app);

        var winnerTask = _PostAsync(client, "/echo", key, "hello");
        await gate.WaitForInvocationsAsync(1, TimeSpan.FromSeconds(5));

        // when
        using var loser = await _PostAsync(client, "/echo", key, "hello");

        gate.Release();
        using var winner = await winnerTask;

        // then
        winner.StatusCode.Should().Be(HttpStatusCode.Created);
        loser.StatusCode.Should().Be(HttpStatusCode.Conflict);
        loser.Headers.RetryAfter.Should().NotBeNull();
        loser.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task should_keep_using_peek_during_wait_and_replay_when_app_clock_leads_store_clock()
    {
        // given — app clock leads the store clock by 10 minutes while the holder's 30s lease is still live
        var storeClock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        var appClock = new TimerSignalingFakeTimeProvider(storeClock.GetUtcNow().AddMinutes(10));

        var storeServices = new ServiceCollection();
        storeServices.AddSingleton<TimeProvider>(storeClock);
        storeServices.AddHeadlessIdempotency(static setup =>
        {
            setup.UseInMemory();
            setup.ConfigureOptions(static options => options.PurgeInterval = null);
        });
        await using var storeProvider = storeServices.BuildServiceProvider();
        var spy = new CountingOperations(storeProvider.GetRequiredService<IIdempotentOperations>());

        var key = _UniqueKey();
        var gate = new IdempotencyTestApp.TestHandlerGate();
        await using var app = await IdempotencyTestApp.CreateAsync(
            configureStore: services => services.AddSingleton<IIdempotentOperations>(spy),
            configure: static options =>
            {
                options.InFlightLease = TimeSpan.FromSeconds(30);
                options.InFlightStrategy = InFlightStrategy.WaitAndReplay;
                options.InFlightLockTimeout = TimeSpan.FromMilliseconds(200);
            },
            handlerGate: gate,
            configureServices: services => services.AddSingleton<TimeProvider>(appClock)
        );
        using var client = IdempotencyTestApp.CreateClient(app);

        var winnerTask = _PostAsync(client, "/echo", key, "hello");
        await gate.WaitForInvocationsAsync(1, TimeSpan.FromSeconds(5));

        // when — loser polls until its 200ms wait budget runs out
        var loserTask = _PostAsync(client, "/echo", key, "hello");
        await appClock.AdvanceUntilCompletedAsync(loserTask, AbortToken);
        using var loser = await loserTask;

        gate.Release();
        using var winner = await winnerTask;

        // then — the waiter polled with PeekAsync instead of issuing AdmitAsync on every tick
        winner.StatusCode.Should().Be(HttpStatusCode.Created);
        loser.StatusCode.Should().Be(HttpStatusCode.Conflict);
        spy.PeekCalls.Should().BeGreaterThanOrEqualTo(2);
        spy.AdmitCalls.Should().Be(2, "one admit for the winner and one initial admit for the loser");
        loser.Headers.RetryAfter.Should().NotBeNull();
        loser.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(30));
    }

    private sealed class CountingOperations(IIdempotentOperations inner) : IIdempotentOperations
    {
        private int _admitCalls;
        private int _peekCalls;

        public int AdmitCalls => Volatile.Read(ref _admitCalls);
        public int PeekCalls => Volatile.Read(ref _peekCalls);

        public ValueTask<IdempotentAdmission> AdmitAsync(
            string key,
            IdempotencyFingerprint fingerprint,
            string? expectedContract = null,
            TimeSpan? leaseDuration = null,
            TimeSpan? retention = null,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _admitCalls);
            return inner.AdmitAsync(key, fingerprint, expectedContract, leaseDuration, retention, cancellationToken);
        }

        public ValueTask CompleteAsync(
            IdempotentAdmission admission,
            ReadOnlyMemory<byte> result,
            string contract,
            TimeSpan? retention = null,
            CancellationToken cancellationToken = default
        ) => inner.CompleteAsync(admission, result, contract, retention, cancellationToken);

        public ValueTask SetRecoveryPointAsync(
            IdempotentAdmission admission,
            string point,
            ReadOnlyMemory<byte> state,
            string contract,
            CancellationToken cancellationToken = default
        ) => inner.SetRecoveryPointAsync(admission, point, state, contract, cancellationToken);

        public ValueTask<IdempotentLeaseStatus> ReleaseAsync(
            IdempotentAdmission admission,
            CancellationToken cancellationToken = default
        ) => inner.ReleaseAsync(admission, cancellationToken);

        public ValueTask<IdempotentLeaseRenewal> RenewAsync(
            IdempotentAdmission admission,
            TimeSpan duration,
            CancellationToken cancellationToken = default
        ) => inner.RenewAsync(admission, duration, cancellationToken);

        public ValueTask<IdempotencyPeekStatus> PeekAsync(string key, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _peekCalls);
            return inner.PeekAsync(key, cancellationToken);
        }

        public ValueTask<IdempotentResult?> GetResultAsync(string key, CancellationToken cancellationToken = default) =>
            inner.GetResultAsync(key, cancellationToken);

        public ValueTask AddTagsAsync(
            IdempotentAdmission admission,
            IReadOnlyCollection<string> tags,
            CancellationToken cancellationToken = default
        ) => inner.AddTagsAsync(admission, tags, cancellationToken);

        public ValueTask<bool> ReplaceResultAsync(
            string key,
            ReadOnlyMemory<byte> result,
            string contract,
            string? expectedContract = null,
            CancellationToken cancellationToken = default
        ) => inner.ReplaceResultAsync(key, result, contract, expectedContract, cancellationToken);

        public ValueTask<int> ReplaceResultsByTagAsync(
            string tag,
            ReadOnlyMemory<byte> result,
            string contract,
            string? expectedContract = null,
            CancellationToken cancellationToken = default
        ) => inner.ReplaceResultsByTagAsync(tag, result, contract, expectedContract, cancellationToken);
    }

    private static Task<WebApplication> _CreateAppAsync(
        Action<HttpIdempotencyOptions>? configure = null,
        IdempotencyTestApp.TestHandlerGate? handlerGate = null,
        TimerSignalingFakeTimeProvider? clock = null
    )
    {
        return IdempotencyTestApp.CreateAsync(
            static services =>
                services.AddHeadlessIdempotency(static setup =>
                {
                    setup.UseInMemory();
                    setup.ConfigureOptions(static options => options.PurgeInterval = null);
                }),
            configure,
            handlerGate: handlerGate,
            configureServices: clock is null ? null : services => services.AddSingleton<TimeProvider>(clock)
        );
    }

    private static string _UniqueKey()
    {
        return $"k-{Guid.NewGuid():N}";
    }

    private static async Task<HttpResponseMessage> _PostAsync(HttpClient client, string path, string key, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Content = new StringContent(body);
        request.Headers.Add(HttpHeaderNames.IdempotencyKey, key);

        return await client.SendAsync(request, cancellationToken: AbortToken);
    }
}
