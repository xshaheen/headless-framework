// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Endpoint;

/// <summary>
/// The consume call whose callback returns a value with its choice to remove or keep the upload. Each scenario runs
/// its call inside a request of the application's own, because the call resolves its caller from the request.
/// </summary>
public sealed class TusUploadConsumeTests : TestBase
{
    private const string _Consume = "/consume";
    private static readonly TimeSpan _Retention = TimeSpan.FromHours(6);

    private readonly FakeTimeProvider _clock = new();
    private Func<ITusUploads, string, CancellationToken, Task> _call = static (_, _, _) => Task.CompletedTask;

    [Fact]
    public async Task should_return_the_value_and_restore_the_deadline_when_the_callback_keeps_the_upload()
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
                    (await _DeadlineAsync(host, fileId, callbackToken)).Should().BeNull();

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
    public async Task should_restore_the_deadline_of_a_kept_upload_when_the_caller_cancels_during_the_callback()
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
    }

    [Fact]
    public async Task should_report_both_failures_when_the_callback_throws_and_the_deadline_cannot_be_restored()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var refused = new InvalidDataException("transient");
        var storageDown = new IOException("storage is down");

        // when
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    (_, _, _) =>
                    {
                        ((RetainingDiskStore)host.Store).FailSet = storageDown;

                        return Task.FromException<TusConsumeDecision<int>>(refused);
                    },
                    token
                )
            );

        // then
        var thrown = (await act.Should().ThrowAsync<AggregateException>()).Which;
        thrown.InnerExceptions.Should().Equal(refused, storageDown);
        (await _ExistsAsync(host, location)).Should().BeTrue();
    }

    [Fact]
    public async Task should_throw_when_the_deadline_of_a_kept_upload_cannot_be_restored()
    {
        // given
        await using var host = await _StartAsync();
        var location = await _UploadAsync(host, Faker.Random.Bytes(300));
        var failure = new IOException("storage is down");

        // when - the store goes down while the callback runs
        var act = () =>
            _RunAsync(host, location, (uploads, fileId, token) =>
                uploads.TryConsumeAsync(
                    fileId,
                    (_, _, _) =>
                    {
                        ((RetainingDiskStore)host.Store).FailSet = failure;

                        return Task.FromResult(TusConsumeDecision.Keep(1));
                    },
                    token
                )
            );

        // then - an upload that nothing would ever remove is not reported as kept
        (await act.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        (await _ExistsAsync(host, location)).Should().BeTrue();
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

    private Task<TusEndpointTestHost> _StartAsync()
    {
        var setup = new TusEndpointTestHostSetup
        {
            CreateStore = directory => new RetainingDiskStore(directory, _clock),
            ConfigureServices = services => services.AddSingleton<TimeProvider>(_clock),
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    // The pass is not this class's subject, and a fake clock never starts one.
                    .ConfigureExpiredUploadsCleanup(static options => options.Enabled = false)
                    .AddUploadEndpoint(static options =>
                    {
                        options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                        options.FinishedUploadRetention = _Retention;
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
