// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using tusdotnet.Stores;

namespace Tests.Endpoint;

/// <summary>
/// The consume call whose callback returns a value with its choice to remove or keep the upload. Each scenario runs
/// its call inside a request of the application's own, because the call resolves its caller from the request.
/// </summary>
public sealed class TusUploadConsumeTests : TestBase
{
    private const string _Consume = "/consume";
    private static readonly TimeSpan _Retention = TimeSpan.FromHours(6);

    private static readonly TimeSpan _ClaimDuration = new TusConsumeOptions().ClaimDuration;

    private readonly TimerSignalingFakeTimeProvider _clock = new();
    private readonly RecordingLoggerProvider _log = new("Headless.Tus");
    private Func<ITusUploads, string, CancellationToken, Task> _call = static (_, _, _) => Task.CompletedTask;

    [Fact]
    public async Task should_return_the_value_and_leave_the_deadline_when_the_callback_keeps_the_upload()
    {
        // given
        await using var host = await _StartAsync();
        var content = Faker.Random.Bytes(300);
        var location = await _UploadAsync(host, content);
        var deadline = _clock.GetUtcNow() + _Retention;
        _clock.Advance(TimeSpan.FromHours(1));

        // when - the callback refuses the content for a reason that can clear
        var kept = await _RunAsync(host, location, async (uploads, fileId, token) =>
            await uploads.TryConsumeAsync(
                fileId,
                async (_, _, callbackToken) =>
                {
                    // A consumer that dies here must leave the upload with its deadline.
                    (await _DeadlineAsync(host, fileId, callbackToken)).Should().Be(deadline);

                    return TusConsumeDecision.Keep("quota");
                },
                token
            )
        );

        // then - the caller has its value, and the upload expires when it would have without the attempt
        kept.Outcome.Should().Be(TusConsumeOutcome.Kept);
        kept.Value.Should().Be("quota");
        (await _DeadlineAsync(host, TusEndpointTestHost.FileIdOf(location), AbortToken)).Should().Be(deadline);

        // when - the same file id is consumed again
        var removed = await _RunAsync(host, location, async (uploads, fileId, token) =>
            await uploads.TryConsumeAsync(fileId, _ReadAndRemoveAsync, new TusConsumeOptions(), token)
        );

        // then
        removed.Outcome.Should().Be(TusConsumeOutcome.Removed);
        removed.Value.Should().Equal(content);
        (await _ExistsAsync(host, location)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, TusConsumeOutcome.Kept)]
    [InlineData(false, TusConsumeOutcome.Removed)]
    public async Task should_tell_a_null_value_from_an_unavailable_upload(bool keep, TusConsumeOutcome expected)
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var calls = 0;

        Task<TusConsumeResult<string?>> consumeAsync(ITusUploads uploads, string fileId, CancellationToken token) =>
            uploads.TryConsumeAsync(
                fileId,
                (_, _, _) =>
                {
                    calls++;

                    return Task.FromResult(
                        keep ? TusConsumeDecision.Keep<string?>(null) : TusConsumeDecision.Remove<string?>(null)
                    );
                },
                token
            );

        // when - another owner names the upload, and then its own does
        host.User = "bob";
        var unavailable = await _RunAsync(host, location, consumeAsync);
        host.User = TusEndpointTestHost.DefaultUser;
        var processed = await _RunAsync(host, location, consumeAsync);

        // then
        unavailable.Outcome.Should().Be(TusConsumeOutcome.Unavailable);
        var readValue = () => unavailable.Value;
        readValue.Should().Throw<InvalidOperationException>();
        processed.Outcome.Should().Be(expected);
        processed.Value.Should().BeNull();
        calls.Should().Be(1);
        (await _ExistsAsync(host, location)).Should().Be(keep);
    }

    [Fact]
    public async Task should_keep_the_upload_and_propagate_what_the_callback_threw()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var deadline = _clock.GetUtcNow() + _Retention;
        var failure = new InvalidDataException("transient");

        // when
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    (_, _, _) => Task.FromException<TusConsumeDecision<int>>(failure),
                    token
                )
            );

        // then
        (await act.Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(failure);
        (await _DeadlineAsync(host, TusEndpointTestHost.FileIdOf(location), AbortToken)).Should().Be(deadline);
    }

    [Fact]
    public async Task should_keep_the_upload_and_throw_when_the_callback_returns_no_decision()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var deadline = _clock.GetUtcNow() + _Retention;

        // when
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(fileId, (_, _, _) => Task.FromResult<TusConsumeDecision<int>>(null!), token)
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no decision*");
        (await _ExistsAsync(host, location)).Should().BeTrue();
        (await _DeadlineAsync(host, TusEndpointTestHost.FileIdOf(location), AbortToken)).Should().Be(deadline);
    }

    [Fact]
    public async Task should_keep_the_upload_free_to_consume_when_the_caller_cancels_during_the_callback()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var deadline = _clock.GetUtcNow() + _Retention;
        using var cancellation = new CancellationTokenSource();

        // when - the client goes away after the callback has decided
        var kept = await _RunAsync(host, location, (uploads, fileId, _) =>
            uploads.TryConsumeAsync(
                fileId,
                async (_, _, _) =>
                {
                    await cancellation.CancelAsync();

                    return TusConsumeDecision.Keep(1);
                },
                cancellation.Token
            )
        );

        // then
        kept.Outcome.Should().Be(TusConsumeOutcome.Kept);
        (await _DeadlineAsync(host, TusEndpointTestHost.FileIdOf(location), AbortToken)).Should().Be(deadline);
        _StoreOf(host).IsClaimed(TusEndpointTestHost.FileIdOf(location)).Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_the_claim_through_a_callback_that_runs_three_times_its_duration()
    {
        // given - an upload whose deadline passes at the first renewal, while its consumer works
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        _clock.Advance(_Retention - (_ClaimDuration / 3));
        var sweeps = new List<int>();

        // when - the callback takes three claim durations, and a pass runs at each renewal
        var consumed = await _RunAsync(host, location, (uploads, fileId, token) =>
            uploads.TryConsumeAsync(
                fileId,
                async (_, _, callbackToken) =>
                {
                    await _clock.WaitForTimerAsync(_ClaimDuration / 3, callbackToken);

                    for (var renewal = 0; renewal < 9; renewal++)
                    {
                        await _AdvanceOneRenewalAsync(callbackToken);
                        sweeps.Add(await _SweepAsync(host));
                    }

                    callbackToken.IsCancellationRequested.Should().BeFalse();

                    return TusConsumeDecision.Remove(1);
                },
                token
            )
        );

        // then
        sweeps.Should().HaveCount(9).And.OnlyContain(static removed => removed == 0);
        consumed.Outcome.Should().Be(TusConsumeOutcome.Removed);
        (await _ExistsAsync(host, location)).Should().BeFalse();
    }

    [Theory]
    [InlineData("honors-token")]
    [InlineData("ignores-token")]
    [InlineData("direct-delete")]
    public async Task should_cancel_callback_and_throw_claim_lost_without_deleting_when_leased_file_lock_is_lost(
        string callbackMode
    )
    {
        // given - a plain store without ITusUploadClaimStore or ITusUploadLifecycleStore (uses file-lock path)
        // paired with a leased file lock provider whose lease is lost mid-callback
        using var lockLost = new CancellationTokenSource();
        var lockProvider = new ControlledLeasedLockProvider(lockLost.Token);
        var setup = new TusEndpointTestHostSetup
        {
            CreateStore = static directory => new TusDiskStore(directory),
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton<ILoggerProvider>(_log);
                services.AddSingleton<tusdotnet.Interfaces.ITusFileLockProvider>(lockProvider);
            },
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .ConfigureExpiredUploadsCleanup(static options => options.Enabled = false)
                    .AddUploadEndpoint(static options =>
                    {
                        options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                    }),
            Map = endpoints =>
            {
                endpoints.MapHeadlessTus(TusEndpointTestHost.Route);
                endpoints.MapPost(_Consume + "/{fileId}", (string fileId, ITusUploads uploads, HttpContext context) =>
                    _call(uploads, fileId, context.RequestAborted)
                );
            },
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var expectedFileId = TusEndpointTestHost.FileIdOf(location);
        var observedTokenCancelled = false;

        // when - the leased file lock is lost while the consume callback is executing
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    async (upload, _, callbackToken) =>
                    {
                        await lockLost.CancelAsync();
                        observedTokenCancelled = callbackToken.IsCancellationRequested;

                        if (string.Equals(callbackMode, "honors-token", StringComparison.Ordinal))
                        {
                            callbackToken.ThrowIfCancellationRequested();
                        }
                        else if (string.Equals(callbackMode, "direct-delete", StringComparison.Ordinal))
                        {
                            await upload.DeleteAsync(AbortToken);
                        }

                        return TusConsumeDecision.Remove("done");
                    },
                    token
                )
            );

        // then - callback sees cancellation, TryConsumeAsync throws TusUploadClaimLostException, and upload stays
        var thrown = await act.Should().ThrowAsync<TusUploadClaimLostException>();
        thrown.Which.FileId.Should().Be(expectedFileId);
        observedTokenCancelled.Should().BeTrue();
        (await _ExistsAsync(host, location)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_throw_claim_lost_when_lease_is_lost_after_callback_already_deleted_upload(
        bool throwAfterDelete
    )
    {
        // given - plain store with a leased file lock; callback deletes the upload while the lease is still healthy,
        // and the lease is lost only after deletion completes
        using var lockLost = new CancellationTokenSource();
        var lockProvider = new ControlledLeasedLockProvider(lockLost.Token);
        var setup = new TusEndpointTestHostSetup
        {
            CreateStore = static directory => new TusDiskStore(directory),
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton<ILoggerProvider>(_log);
                services.AddSingleton<tusdotnet.Interfaces.ITusFileLockProvider>(lockProvider);
            },
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .ConfigureExpiredUploadsCleanup(static options => options.Enabled = false)
                    .AddUploadEndpoint(static options =>
                    {
                        options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                    }),
            Map = endpoints =>
            {
                endpoints.MapHeadlessTus(TusEndpointTestHost.Route);
                endpoints.MapPost(_Consume + "/{fileId}", (string fileId, ITusUploads uploads, HttpContext context) =>
                    _call(uploads, fileId, context.RequestAborted)
                );
            },
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));

        // when
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    async (upload, _, _) =>
                    {
                        await upload.DeleteAsync(AbortToken);
                        await lockLost.CancelAsync();

                        if (throwAfterDelete)
                        {
                            throw new InvalidOperationException("post-delete application error");
                        }

                        return TusConsumeDecision.Remove("done");
                    },
                    token
                )
            );

        // then
        if (throwAfterDelete)
        {
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("post-delete application error");
        }
        else
        {
            var result = await act();
            result.Outcome.Should().Be(TusConsumeOutcome.Removed);
            result.Value.Should().Be("done");
        }

        (await _ExistsAsync(host, location)).Should().BeFalse();
    }

    [Fact]
    public async Task should_propagate_caller_cancellation_when_leased_file_lock_is_not_lost()
    {
        // given - plain store with a healthy leased file lock
        using var lockLost = new CancellationTokenSource();
        var lockProvider = new ControlledLeasedLockProvider(lockLost.Token);
        var setup = new TusEndpointTestHostSetup
        {
            CreateStore = static directory => new TusDiskStore(directory),
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton<ILoggerProvider>(_log);
                services.AddSingleton<tusdotnet.Interfaces.ITusFileLockProvider>(lockProvider);
            },
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .ConfigureExpiredUploadsCleanup(static options => options.Enabled = false)
                    .AddUploadEndpoint(static options =>
                    {
                        options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                    }),
            Map = endpoints =>
            {
                endpoints.MapHeadlessTus(TusEndpointTestHost.Route);
                endpoints.MapPost(_Consume + "/{fileId}", (string fileId, ITusUploads uploads, HttpContext context) =>
                    _call(uploads, fileId, context.RequestAborted)
                );
            },
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        using var callerCts = new CancellationTokenSource();

        // when - the caller cancels while the lease is still held
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, _) =>
                uploads.TryConsumeAsync(
                    fileId,
                    async (_, _, callbackToken) =>
                    {
                        await callerCts.CancelAsync();
                        callbackToken.ThrowIfCancellationRequested();

                        return TusConsumeDecision.Remove("done");
                    },
                    callerCts.Token
                )
            );

        // then - caller cancellation propagates instead of being misreported as a lost claim
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _ExistsAsync(host, location)).Should().BeTrue();
    }

    private sealed class ControlledLeasedLockProvider(CancellationToken lockLostToken)
        : tusdotnet.Interfaces.ITusFileLockProvider
    {
        public Task<tusdotnet.Interfaces.ITusFileLock> AquireLock(string fileId)
        {
            return Task.FromResult<tusdotnet.Interfaces.ITusFileLock>(new ControlledLeasedLock(lockLostToken));
        }

        private sealed class ControlledLeasedLock(CancellationToken lockLostToken)
            : tusdotnet.Interfaces.ITusLeasedFileLock
        {
            public CancellationToken LockLostToken => lockLostToken;

            public Task<bool> Lock() => Task.FromResult(true);

            public Task ReleaseIfHeld() => Task.CompletedTask;
        }
    }

    [Fact]
    public async Task should_let_an_upload_be_found_but_not_consumed_while_its_consumer_works()
    {
        // given - an upload without a deadline, so only the claim guards it
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var calls = 0;
        TusUpload? found = null;
        TusConsumeResult<int>? second = null;

        // when - the callback looks the same upload up and tries to consume it again
        var first = await _RunAsync(host, location, (uploads, fileId, token) =>
            uploads.TryConsumeAsync(
                fileId,
                async (upload, _, callbackToken) =>
                {
                    calls++;
                    await upload.KeepAsync(callbackToken);
                    found = await uploads.FindAsync(fileId, callbackToken);
                    second = await uploads.TryConsumeAsync(
                        fileId,
                        (_, _, _) =>
                        {
                            calls++;

                            return Task.FromResult(TusConsumeDecision.Remove(2));
                        },
                        callbackToken
                    );

                    return TusConsumeDecision.Remove(1);
                },
                token
            )
        );

        // then - the file lock is free, and the claim alone refuses the second consumer
        found.Should().NotBeNull();
        second!.Value.Outcome.Should().Be(TusConsumeOutcome.Unavailable);
        first.Outcome.Should().Be(TusConsumeOutcome.Removed);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task should_let_the_next_consumer_in_after_a_consumer_that_never_settled()
    {
        // given - a consumer that died: its claim is in the store and nothing renews it
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var fileId = TusEndpointTestHost.FileIdOf(location);
        (await _StoreOf(host).TryClaimAsync(fileId, Guid.NewGuid(), _ClaimDuration, AbortToken)).Should().BeTrue();

        Task<bool> consumeAsync() =>
            _RunAsync(host, location, (uploads, id, token) =>
                uploads.TryConsumeAsync(id, static (_, _, _) => Task.CompletedTask, token)
            );

        // when - a retry arrives before the claim expires, and another after
        var early = await consumeAsync();
        _clock.Advance(_ClaimDuration);
        var late = await consumeAsync();

        // then
        early.Should().BeFalse();
        late.Should().BeTrue();
        (await _ExistsAsync(host, location)).Should().BeFalse();
    }

    [Fact]
    public async Task should_cancel_the_callback_and_report_the_loss_when_a_renewal_is_refused()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var deadline = _clock.GetUtcNow() + _Retention;

        // when - another consumer takes the upload over, and the callback waits on its token
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    async (_, _, callbackToken) =>
                    {
                        _StoreOf(host).TakeOver(fileId);
                        await _LoseClaimAsync(callbackToken);
                        callbackToken.ThrowIfCancellationRequested();

                        return TusConsumeDecision.Remove(1);
                    },
                    token
                )
            );

        // then - the caller learns why, and the successor's upload is untouched
        var lost = (await act.Should().ThrowAsync<TusUploadClaimLostException>()).Which;
        lost.FileId.Should().Be(TusEndpointTestHost.FileIdOf(location));
        lost.InnerException.Should().BeAssignableTo<OperationCanceledException>();
        (await _ExistsAsync(host, location)).Should().BeTrue();
        _StoreOf(host).IsClaimed(lost.FileId).Should().BeTrue();
        (await _DeadlineAsync(host, lost.FileId, AbortToken)).Should().Be(deadline);
        _log.Entries.Should().ContainSingle(static entry => entry.EventId.Id == 3335);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_report_the_loss_when_what_the_callback_registered_on_its_token_throws(bool keep)
    {
        // given - a callback whose own registration on the token throws once the loss cancels it
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var broken = new InvalidOperationException("the application's cancellation handler is broken");

        // when - the callback goes on and returns its decision
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    async (_, _, callbackToken) =>
                    {
#pragma warning disable MA0147, AsyncFixer03 // The registration lives as long as the token on purpose, and it throws on purpose.
                        _ = callbackToken.Register(() => throw broken);
#pragma warning restore MA0147, AsyncFixer03
                        _StoreOf(host).TakeOver(fileId);
                        await _LoseClaimAsync(callbackToken);

                        return keep ? TusConsumeDecision.Keep(1) : TusConsumeDecision.Remove(1);
                    },
                    token
                )
            );

        // then - the caller learns of the loss, not of the handler
        await act.Should().ThrowAsync<TusUploadClaimLostException>();
        (await _ExistsAsync(host, location)).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_report_the_loss_when_the_claim_is_gone_by_the_time_the_callback_returns(bool keep)
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));

        // when - another consumer takes the upload over, and no renewal has noticed yet
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    (_, _, _) =>
                    {
                        _StoreOf(host).TakeOver(fileId);

                        return Task.FromResult(keep ? TusConsumeDecision.Keep(1) : TusConsumeDecision.Remove(1));
                    },
                    token
                )
            );

        // then - the settling call finds the loss
        await act.Should().ThrowAsync<TusUploadClaimLostException>();
        (await _ExistsAsync(host, location)).Should().BeTrue();
    }

    [Fact]
    public async Task should_report_removed_when_the_callback_deleted_the_upload_and_returned_keep()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));

        // when
        var result = await _RunAsync(host, location, (uploads, fileId, token) =>
            uploads.TryConsumeAsync(
                fileId,
                async (upload, _, callbackToken) =>
                {
                    await upload.DeleteAsync(callbackToken);
                    await upload.DeleteAsync(callbackToken);

                    return TusConsumeDecision.Keep("kept");
                },
                token
            )
        );

        // then
        result.Outcome.Should().Be(TusConsumeOutcome.Removed);
        result.Value.Should().Be("kept");
        (await _ExistsAsync(host, location)).Should().BeFalse();
        _log.Entries.Should().NotContain(static entry => entry.EventId.Id == 3335);
    }

    [Fact]
    public async Task should_remove_the_upload_after_the_callback_when_its_own_delete_failed()
    {
        // given - a store that is down while the callback deletes the upload
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));

        // when - the callback goes on without the delete
        var result = await _RunAsync(host, location, (uploads, fileId, token) =>
            uploads.TryConsumeAsync(
                fileId,
                async (upload, _, callbackToken) =>
                {
                    _StoreOf(host).FailRemove = new IOException("storage is down");
                    var delete = () => upload.DeleteAsync(callbackToken);
                    await delete.Should().ThrowAsync<IOException>();
                    _StoreOf(host).FailRemove = null;

                    return TusConsumeDecision.Keep(1);
                },
                token
            )
        );

        // then - the callback decided on the removal, and nothing renews the claim any more, so it is carried out
        result.Outcome.Should().Be(TusConsumeOutcome.Removed);
        (await _ExistsAsync(host, location)).Should().BeFalse();
    }

    [Fact]
    public async Task should_clear_the_deadline_and_the_claim_when_the_callback_keeps_the_upload_for_good()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var fileId = TusEndpointTestHost.FileIdOf(location);
        TusUpload? given = null;

        // when
        var result = await _RunAsync(host, location, (uploads, id, token) =>
            uploads.TryConsumeAsync(
                id,
                async (upload, _, callbackToken) =>
                {
                    given = upload;
                    await upload.KeepAsync(callbackToken);
                    (await _DeadlineAsync(host, id, callbackToken)).Should().BeNull();
                    _StoreOf(host).IsClaimed(id).Should().BeTrue();

                    return TusConsumeDecision.Keep(1);
                },
                token
            )
        );

        // then
        result.Outcome.Should().Be(TusConsumeOutcome.Kept);
        (await _DeadlineAsync(host, fileId, AbortToken)).Should().BeNull();
        _StoreOf(host).IsClaimed(fileId).Should().BeFalse();

        // and the upload the application holds on to still works once the claim is gone
        await given!.KeepAsync(AbortToken);
        await given.DeleteAsync(AbortToken);
        (await _ExistsAsync(host, location)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_to_keep_or_delete_an_upload_whose_claim_was_lost(bool noticed)
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var deadline = _clock.GetUtcNow() + _Retention;

        // when - another consumer takes the upload over, and the callback changes it, before or after a renewal
        // notices
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    async (upload, _, callbackToken) =>
                    {
                        _StoreOf(host).TakeOver(fileId);

                        if (noticed)
                        {
                            await _LoseClaimAsync(callbackToken);
                        }

                        var keep = () => upload.KeepAsync(CancellationToken.None);
                        await keep.Should().ThrowAsync<TusUploadClaimLostException>();
                        var delete = () => upload.DeleteAsync(CancellationToken.None);
                        await delete.Should().ThrowAsync<TusUploadClaimLostException>();

                        return TusConsumeDecision.Keep(1);
                    },
                    token
                )
            );

        // then - neither call reached the successor's upload
        await act.Should().ThrowAsync<TusUploadClaimLostException>();
        (await _ExistsAsync(host, location)).Should().BeTrue();
        (await _DeadlineAsync(host, TusEndpointTestHost.FileIdOf(location), AbortToken)).Should().Be(deadline);
        _log.Entries.Should().ContainSingle(static entry => entry.EventId.Id == 3335);
    }

    [Fact]
    public async Task should_release_the_claim_and_propagate_when_the_claim_was_stored_but_its_call_failed()
    {
        // given - a store whose answer to the claim is lost
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var failure = new IOException("the response was lost");
        _StoreOf(host).FailAfterClaim = failure;
        var calls = 0;

        // when
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    (_, _, _) =>
                    {
                        calls++;

                        return Task.CompletedTask;
                    },
                    token
                )
            );

        // then - the next consumer does not wait for a claim nobody holds
        (await act.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        calls.Should().Be(0);
        _StoreOf(host).IsClaimed(TusEndpointTestHost.FileIdOf(location)).Should().BeFalse();
    }

    [Fact]
    public async Task should_return_the_value_and_log_when_the_claim_of_a_kept_upload_cannot_be_released()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var deadline = _clock.GetUtcNow() + _Retention;

        // when - the store goes down while the callback runs
        var kept = await _RunAsync(host, location, (uploads, fileId, token) =>
            uploads.TryConsumeAsync(
                fileId,
                (_, _, _) =>
                {
                    _StoreOf(host).FailRelease = new IOException("storage is down");

                    return Task.FromResult(TusConsumeDecision.Keep("quota"));
                },
                token
            )
        );

        // then - the claim ends by itself, and the deadline was never at risk
        kept.Outcome.Should().Be(TusConsumeOutcome.Kept);
        kept.Value.Should().Be("quota");
        (await _DeadlineAsync(host, TusEndpointTestHost.FileIdOf(location), AbortToken)).Should().Be(deadline);
        _log.Entries.Should()
            .ContainSingle(static entry => entry.EventId.Id == 3337)
            .Which.Level.Should()
            .Be(LogLevel.Warning);
    }

    [Fact]
    public async Task should_propagate_what_the_callback_threw_when_the_claim_cannot_be_released()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var refused = new InvalidDataException("transient");

        // when
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    (_, _, _) =>
                    {
                        _StoreOf(host).FailRelease = new IOException("storage is down");

                        return Task.FromException<TusConsumeDecision<int>>(refused);
                    },
                    token
                )
            );

        // then
        (await act.Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(refused);
    }

    [Fact]
    public async Task should_refuse_to_consume_from_a_store_that_expires_finished_uploads_and_has_no_claims()
    {
        // given - a store whose cleanup could remove the upload under the callback
        await using var host = await _StartAsync(static directory => new UnclaimableDiskStore(directory));
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));

        // when
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(fileId, static (_, _, _) => Task.CompletedTask, token)
            );

        // then
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*ITusUploadClaimStore*");
        (await _ExistsAsync(host, location)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, TusConsumeOutcome.Kept)]
    [InlineData(true, TusConsumeOutcome.Removed)]
    public async Task should_consume_under_the_file_lock_from_a_store_without_deadlines_or_claims(
        bool deleteInCallback,
        TusConsumeOutcome expected
    )
    {
        // given - tusdotnet's own store, which never removes a finished upload
        await using var host = await _StartAsync(static directory => new TusDiskStore(directory), retention: null);
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        TusUpload? found = null;

        // when
        var result = await _RunAsync(host, location, (uploads, fileId, token) =>
            uploads.TryConsumeAsync(
                fileId,
                async (upload, _, callbackToken) =>
                {
                    found = await uploads.FindAsync(fileId, callbackToken);

                    if (deleteInCallback)
                    {
                        await upload.DeleteAsync(callbackToken);
                    }

                    return TusConsumeDecision.Keep(1);
                },
                token
            )
        );

        // then - the lock is held around the callback, so a lookup finds nothing meanwhile
        found.Should().BeNull();
        result.Outcome.Should().Be(expected);
        (await _ExistsAsync(host, location)).Should().Be(!deleteInCallback);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2 * 24 * 60 * 60)]
    public async Task should_refuse_a_claim_duration_out_of_range(int seconds)
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var options = new TusConsumeOptions { ClaimDuration = TimeSpan.FromSeconds(seconds) };

        // when
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(fileId, static (_, _, _) => Task.CompletedTask, options, token)
            );

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_still_treat_a_callback_that_returns_another_value_as_one_without_a_decision()
    {
        // given - callbacks written for the overload that takes a plain task, whose tasks happen to carry a value
        await using var host = await _StartAsync();
        var first = await _UploadAsync(host, Faker.Random.Bytes(300));
        var second = await _UploadAsync(host, Faker.Random.Bytes(300));

        // when - each is passed, as a lambda and as a method group
#pragma warning disable AsyncFixer06 // The discarded value is the case under test: such a callback must keep binding to the plain-task overload.
        bool lambda = await _RunAsync(host, first, (uploads, fileId, token) =>
            uploads.TryConsumeAsync(fileId, (_, _, _) => Task.FromResult(42), token)
        );
#pragma warning restore AsyncFixer06
        bool methodGroup = await _RunAsync(host, second, (uploads, fileId, token) =>
            uploads.TryConsumeAsync(fileId, _CountAsync, token)
        );

        // then - both still bind to it and remove the upload on return
        lambda.Should().BeTrue();
        methodGroup.Should().BeTrue();
        (await _ExistsAsync(host, first)).Should().BeFalse();
        (await _ExistsAsync(host, second)).Should().BeFalse();
    }

    private static Task<long> _CountAsync(TusUpload upload, Stream content, CancellationToken cancellationToken) =>
        Task.FromResult(upload.Length);

    private static async Task<TusConsumeDecision<byte[]>> _ReadAndRemoveAsync(
        TusUpload upload,
        Stream content,
        CancellationToken cancellationToken
    )
    {
        var bytes = new byte[upload.Length];
        await content.ReadExactlyAsync(bytes, cancellationToken);

        return TusConsumeDecision.Remove(bytes);
    }

    private static RetainingDiskStore _StoreOf(TusEndpointTestHost host) => (RetainingDiskStore)host.Store;

    private static Task<int> _SweepAsync(TusEndpointTestHost host) =>
        _StoreOf(host).RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken);

    /// <summary>Lets the claim's next renewal run, and returns once the one after it is scheduled.</summary>
    private async Task _AdvanceOneRenewalAsync(CancellationToken cancellationToken)
    {
        _clock.Advance(_ClaimDuration / 3);
        await _clock.WaitForTimerAsync(_ClaimDuration / 3, cancellationToken);
    }

    /// <summary>Lets the claim's next renewal run and find the claim gone, which cancels the callback's token.</summary>
    private async Task _LoseClaimAsync(CancellationToken callbackToken)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = callbackToken.Register(cancelled.SetResult);
        await _clock.WaitForTimerAsync(_ClaimDuration / 3, AbortToken);
        _clock.Advance(_ClaimDuration / 3);
        await cancelled.Task.Bounded();
    }

    private Task<TusEndpointTestHost> _StartAsync() =>
        _StartAsync(directory => new RetainingDiskStore(directory, _clock), _Retention);

    private Task<TusEndpointTestHost> _StartAsync(Func<string, TusDiskStore> createStore) =>
        _StartAsync(createStore, _Retention);

    private Task<TusEndpointTestHost> _StartAsync(Func<string, TusDiskStore> createStore, TimeSpan? retention)
    {
        var setup = new TusEndpointTestHostSetup
        {
            CreateStore = createStore,
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton<ILoggerProvider>(_log);
            },
            ConfigureTus = (tus, store) =>
                tus.UseStore(store)
                    // The pass is not this class's subject, and a fake clock never starts one.
                    .ConfigureExpiredUploadsCleanup(static options => options.Enabled = false)
                    .AddUploadEndpoint(options =>
                    {
                        options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                        options.FinishedUploadRetention = retention;
                    }),
            Map = endpoints =>
            {
                endpoints.MapHeadlessTus(TusEndpointTestHost.Route);
                endpoints.MapPost(_Consume + "/{fileId}", (string fileId, ITusUploads uploads, HttpContext context) =>
                    _call(uploads, fileId, context.RequestAborted)
                );
            },
        };

        return TusEndpointTestHost.StartAsync(setup, AbortToken);
    }

    /// <summary>Runs <paramref name="call"/> inside a request, and returns or throws what it returned or threw.</summary>
    private async Task<T> _RunAsync<T>(
        TusEndpointTestHost host,
        string location,
        Func<ITusUploads, string, CancellationToken, Task<T>> call
    )
    {
        Task<T>? pending = null;
        _call = async (uploads, fileId, token) =>
        {
            pending = call(uploads, fileId, token);

            // The scenario judges a failure itself, so the request does not fail with it.
            _ = await Task.WhenAny(pending);
        };
        var uri = $"{_Consume}/{TusEndpointTestHost.FileIdOf(location)}";
        using var response = await host.SendAsync(HttpMethod.Post, uri);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return await pending!;
    }

    private static async Task<string> _UploadAsync(TusEndpointTestHost host, byte[] content)
    {
        var location = await host.CreateUploadAsync(content.Length);
        using var patch = await host.PatchAsync(location, content, offset: 0);
        patch.StatusCode.Should().Be(HttpStatusCode.NoContent);

        return location;
    }

    private static Task<bool> _ExistsAsync(TusEndpointTestHost host, string location) =>
        host.Store.FileExistAsync(TusEndpointTestHost.FileIdOf(location), AbortToken);

    private static Task<DateTimeOffset?> _DeadlineAsync(
        TusEndpointTestHost host,
        string fileId,
        CancellationToken cancellationToken
    ) => ((ITusUploadLifecycleStore)host.Store).GetRetentionDeadlineAsync(fileId, cancellationToken);
}
