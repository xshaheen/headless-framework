// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Context;
using Headless.Http;
using Headless.Idempotency;
using Headless.MultiTenancy;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary><see cref="HttpIdempotencyOptions.TransformReplayedResponse" />: what it sees, and what a retry gets.</summary>
public sealed class IdempotencyReplayTransformTests : IdempotencyMiddlewareTestBase
{
    [Fact]
    public async Task should_replay_the_returned_status_headers_and_longer_body_when_transformed()
    {
        // given
        var snapshot = _Snapshot();
        HttpIdempotencyReplayedResponse? received = null;
        var options = _Options(
            (response, _) =>
            {
                received = response;
                return ValueTask.FromResult(
                    response with
                    {
                        StatusCode = StatusCodes.Status200OK,
                        Headers = new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["Location"] = ["/orders/2"],
                            ["Set-Cookie"] = ["a=b"],
                            ["X-Secret"] = ["no"],
                        },
                        Body = "longer"u8.ToArray(),
                    }
                );
            }
        );
        var context = CreateContext(idempotencyKey: "k1");

        // when
        await _ReplayAsync(context, options, snapshot, cancellationToken: AbortToken);

        // then
        received!.StatusCode.Should().Be(StatusCodes.Status201Created);
        received.Headers.Should().ContainKey("location", "headers are looked up case-insensitively");
        received.Body.ToArray().Should().Equal("old"u8.ToArray());
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Headers.Location.ToString().Should().Be("/orders/2");
        context.Response.Headers.Should().NotContainKeys("Set-Cookie", "X-Secret");
        context.Response.Headers[HttpHeaderNames.IdempotentReplayed].ToString().Should().Be("true");
        context.Response.ContentLength.Should().Be(6);
        _Written(context).Should().Equal("longer"u8.ToArray());
    }

    [Fact]
    public async Task should_drop_the_stored_content_length_when_the_transformed_body_is_empty()
    {
        // given
        var options = _Options((response, _) => ValueTask.FromResult(response with { Body = default }));
        options.ReplayHeaderAllowlist.Add("Content-Length");
        var snapshot = _Snapshot();
        snapshot.Headers["Content-Length"] = ["3"];
        var context = CreateContext(idempotencyKey: "k1");

        // when
        await _ReplayAsync(context, options, snapshot, cancellationToken: AbortToken);

        // then
        context.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
        context.Response.ContentLength.Should().BeNull("the stored length no longer describes the body");
        _Written(context).Should().BeEmpty();
    }

    [Fact]
    public async Task should_propagate_the_failure_and_leave_the_response_and_the_record_alone_when_the_transform_throws()
    {
        // given
        var options = _Options((_, _) => throw new FormatException("bad snapshot"));
        options.OnStoreError = OnStoreErrorBehavior.FailOpen;
        var context = CreateContext(idempotencyKey: "k1");
        context.Response.Headers.CacheControl = "no-cache";
        var operations = CreateAdmittingOperations();

        // when
        var act = () => _ReplayAsync(context, options, _Snapshot(), operations, AbortToken);

        // then
        await act.Should().ThrowAsync<FormatException>().WithMessage("bad snapshot");
        _ShouldBeUntouched(context);
        context.Response.Headers.CacheControl.ToString().Should().Be("no-cache", "nothing was cleared for the replay");
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(0);
    }

    public static TheoryData<string> UnusableResults => ["null", "null-headers", "status-99", "status-600"];

    [Theory]
    [MemberData(nameof(UnusableResults))]
    public async Task should_throw_before_writing_when_the_transform_returns_an_unusable_response(string result)
    {
        // given
        var options = _Options(
            (response, _) =>
                ValueTask.FromResult(
                    result switch
                    {
                        "null" => null!,
                        "null-headers" => response with { Headers = null! },
                        "status-99" => response with { StatusCode = 99 },
                        _ => response with { StatusCode = 600 },
                    }
                )
        );
        var context = CreateContext(idempotencyKey: "k1");

        // when
        var act = () => _ReplayAsync(context, options, _Snapshot(), cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*TransformReplayedResponse*");
        _ShouldBeUntouched(context);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_leave_the_response_untouched_when_the_request_is_canceled_during_the_transform(
        bool transformObservesToken
    )
    {
        // given
        using var cts = new CancellationTokenSource();
        var options = _Options(
            async (response, cancellationToken) =>
            {
                await cts.CancelAsync();

                if (transformObservesToken)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return response;
            }
        );
        var context = CreateContext(idempotencyKey: "k1");

        // when
        var act = () => _ReplayAsync(context, options, _Snapshot(), cancellationToken: cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        _ShouldBeUntouched(context);
    }

    [Fact]
    public async Task should_not_transform_a_response_the_handler_just_produced()
    {
        // given
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(Monitor(_Options(_MustNotRun)), operations);
        var context = CreateContext(idempotencyKey: "k1");

        // when
        await middleware.InvokeAsync(context, async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            await ctx.Response.Body.WriteAsync("fresh"u8.ToArray(), AbortToken);
        });

        // then
        _Written(context).Should().Equal("fresh"u8.ToArray());
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_reporting_live_completion_errors_the_same_way_when_a_transform_is_set(
        bool responseStarted
    )
    {
        // given
        var operations = CreateAdmittingOperations();
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ValueTask>(_ => throw new InvalidOperationException("store down"));
        var middleware = CreateMiddleware(Monitor(_Options(_MustNotRun)), operations);
        var context = CreateContext(idempotencyKey: "k1");

        if (responseStarted)
        {
            context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        }

        // when
        var act = () => middleware.InvokeAsync(context, _ => Task.CompletedTask);

        // then
        if (responseStarted)
        {
            await act.Should().NotThrowAsync("the client already has the response");
        }
        else
        {
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("store down");
        }
    }

    [Fact]
    public async Task should_transform_through_the_lookup_with_the_application_level_delegate()
    {
        // given
        var operations = Substitute.For<IIdempotentOperations>();
        operations
            .GetResultAsync(Arg.Any<string>(), AbortToken)
            .Returns(new IdempotentResult(_Snapshot().Encode(), IdempotencyResponseSnapshot.Contract));
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(new UserId("u1"));
        var lookup = new HttpIdempotencyLookup(
            Monitor(_Options((response, _) => ValueTask.FromResult(response with { Body = "new"u8.ToArray() }))),
            operations,
            Substitute.For<ICurrentTenant>(),
            currentUser,
            Options.Create(new HttpTenantResolutionOptions())
        );
        var context = CreateContext(method: "GET");

        // when
        var replayed = await lookup.TryReplayAsync(
            context,
            new IdempotentRequestTarget("POST", "/orders", "k1"),
            AbortToken
        );

        // then
        replayed.Should().BeTrue();
        _Written(context).Should().Equal("new"u8.ToArray());
    }

    private async Task _ReplayAsync(
        HttpContext context,
        HttpIdempotencyOptions options,
        IdempotencyResponseSnapshot snapshot,
        IIdempotentOperations? operations = null,
        CancellationToken cancellationToken = default
    )
    {
        operations ??= CreateAdmittingOperations();
        AdmitReturns(operations, key => Replay(key, snapshot));
        var tokenProvider = Substitute.For<ICancellationTokenProvider>();
        tokenProvider.Token.Returns(cancellationToken);
        var middleware = CreateMiddleware(Monitor(options), operations, cancellationTokenProvider: tokenProvider);

        await middleware.InvokeAsync(context, _ =>
            throw new InvalidOperationException("The handler must not run again.")
        );
    }

    private static IdempotencyResponseSnapshot _Snapshot()
    {
        return new IdempotencyResponseSnapshot
        {
            StatusCode = StatusCodes.Status201Created,
            Headers = { ["Location"] = ["/orders/1"] },
            Body = "old"u8.ToArray(),
        };
    }

    private static HttpIdempotencyOptions _Options(
        Func<HttpIdempotencyReplayedResponse, CancellationToken, ValueTask<HttpIdempotencyReplayedResponse>> transform
    )
    {
        return new HttpIdempotencyOptions { TransformReplayedResponse = transform };
    }

    private static ValueTask<HttpIdempotencyReplayedResponse> _MustNotRun(
        HttpIdempotencyReplayedResponse response,
        CancellationToken cancellationToken
    )
    {
        throw new InvalidOperationException("A fresh response must not reach the transform.");
    }

    private static byte[] _Written(HttpContext context)
    {
        return ((MemoryStream)context.Response.Body).ToArray();
    }

    private static void _ShouldBeUntouched(HttpContext context)
    {
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Headers.Should().NotContainKeys("Location", HttpHeaderNames.IdempotentReplayed);
        _Written(context).Should().BeEmpty();
    }

    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }
}
