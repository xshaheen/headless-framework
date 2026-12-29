// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Runtime.CompilerServices;
using Headless.Api;
using Headless.Http;
using Headless.Idempotency;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

#pragma warning disable CA2025 // False positive: _PostAsync awaits SendAsync before its request disposes; tests only hold the outer task.

namespace Tests;

/// <summary>
/// The default cache predicate on a real host and the in-memory provider: a keyed response that forbids storing
/// (<c>Cache-Control: no-store</c> or <c>private</c>) or that sets a cookie runs its handler again on retry, while a
/// plain keyed 2xx still replays. A bodyless 2xx is started before that decision, so headers a wrapping middleware
/// adds as the response starts take part in it.
/// </summary>
public sealed class IdempotencyUncacheableResponseTests : TestBase
{
    [Theory]
    [InlineData("/no-store")]
    [InlineData("/private")]
    public async Task should_run_the_handler_again_when_the_response_forbids_storing(string path)
    {
        await using var app = await _CreateAppAsync();
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, path, key);
        using var second = await _PostAsync(client, path, key);

        await _ShouldHaveRunTwiceAsync(first, second);
    }

    [Fact]
    public async Task should_run_the_handler_again_and_set_the_cookie_each_time_when_the_response_sets_a_cookie()
    {
        await using var app = await _CreateAppAsync();
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, "/set-cookie", key);
        using var second = await _PostAsync(client, "/set-cookie", key);

        await _ShouldHaveRunTwiceAsync(first, second);
        first.Headers.GetValues("Set-Cookie").Should().ContainSingle().Which.Should().StartWith("refresh=");
        second.Headers.GetValues("Set-Cookie").Should().ContainSingle().Which.Should().StartWith("refresh=");
    }

    [Fact]
    public async Task should_replay_a_plain_2xx_response()
    {
        await using var app = await _CreateAppAsync();
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, "/plain", key);
        using var second = await _PostAsync(client, "/plain", key);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().ContainSingle().Which.Should().Be("true");
        (await second.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be(await first.Content.ReadAsStringAsync(AbortToken), "the handler ran once and the retry replayed it");
    }

    [Fact]
    public async Task should_replay_a_plain_2xx_response_behind_the_no_cache_default()
    {
        // UseHeadless() adds Cache-Control: no-cache,no-store,must-revalidate to every response without one, when the
        // response starts. That default is not the endpoint asking not to be stored.
        await using var app = await _CreateAppAsync(static app => app.UseNoCacheWhenMissingCacheHeaders());
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, "/plain", key);
        using var second = await _PostAsync(client, "/plain", key);

        first.Headers.CacheControl!.NoStore.Should().BeTrue("the no-cache default applied to the response");
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().ContainSingle().Which.Should().Be("true");
        (await second.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be(await first.Content.ReadAsStringAsync(AbortToken), "the handler ran once and the retry replayed it");
    }

    [Fact]
    public async Task should_run_the_handler_again_when_the_endpoint_sets_no_store_behind_the_no_cache_default()
    {
        await using var app = await _CreateAppAsync(static app => app.UseNoCacheWhenMissingCacheHeaders());
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, "/no-store", key);
        using var second = await _PostAsync(client, "/no-store", key);

        await _ShouldHaveRunTwiceAsync(first, second);
    }

    [Fact]
    public async Task should_run_the_handler_again_when_an_outer_on_starting_callback_sets_a_cookie_on_a_204()
    {
        var invocations = new StrongBox<int>();
        await using var app = await _CreateAppAsync(
            static app =>
                app.Use(
                    static (context, next) =>
                    {
                        context.Response.OnStarting(() =>
                        {
                            context.Response.Cookies.Append("refresh", Guid.NewGuid().ToString("N"));
                            return Task.CompletedTask;
                        });

                        return next(context);
                    }
                ),
            invocations
        );
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, "/no-content", key);
        using var second = await _PostAsync(client, "/no-content", key);

        invocations.Value.Should().Be(2);
        second.StatusCode.Should().Be(HttpStatusCode.NoContent);
        second.Headers.Contains(HttpHeaderNames.IdempotentReplayed).Should().BeFalse();
        first.Headers.GetValues("Set-Cookie").Should().ContainSingle().Which.Should().StartWith("refresh=");
        second.Headers.GetValues("Set-Cookie").Should().ContainSingle().Which.Should().StartWith("refresh=");
    }

    [Fact]
    public async Task should_replay_a_204_behind_the_no_cache_default()
    {
        var invocations = new StrongBox<int>();
        await using var app = await _CreateAppAsync(static app => app.UseNoCacheWhenMissingCacheHeaders(), invocations);
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, "/no-content", key);
        using var second = await _PostAsync(client, "/no-content", key);

        first.Headers.CacheControl!.NoStore.Should().BeTrue("the no-cache default applied to the response");
        second.StatusCode.Should().Be(HttpStatusCode.NoContent);
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().ContainSingle().Which.Should().Be("true");
        invocations.Value.Should().Be(1);
    }

    [Fact]
    public async Task should_not_store_a_content_encoding_for_an_empty_compressible_response()
    {
        var invocations = new StrongBox<int>();
        await using var app = await _CreateCompressingAppAsync(invocations);
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, "/empty-json", key, acceptEncoding: "br");
        using var second = await _PostAsync(client, "/empty-json", key);

        // The compressor labels the response as it starts, though no byte ever goes through it.
        first.Content.Headers.ContentEncoding.Should().Equal("br");
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().ContainSingle().Which.Should().Be("true");
        second.Content.Headers.ContentEncoding.Should().BeEmpty("the stored body is not compressed");
        (await second.Content.ReadAsByteArrayAsync(AbortToken)).Should().BeEmpty();
        invocations.Value.Should().Be(1);
    }

    [Fact]
    public async Task should_replay_an_empty_200_that_was_sent_chunked()
    {
        var invocations = new StrongBox<int>();
        await using var app = await _CreateAppAsync(invocations: invocations);
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, "/empty-json", key);
        using var second = await _PostAsync(client, "/empty-json", key);

        first.Headers.TransferEncodingChunked.Should().BeTrue("the response starts before its length is known");
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().ContainSingle().Which.Should().Be("true");
        second.Content.Headers.ContentLength.Should().Be(0);
        invocations.Value.Should().Be(1);
    }

    [Theory]
    [InlineData(204)]
    [InlineData(205)]
    public async Task should_answer_a_bodyless_status_with_a_compressible_content_type(int statusCode)
    {
        var invocations = new StrongBox<int>();
        await using var app = await _CreateCompressingAppAsync(invocations);
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();
        var path = $"/bodyless-json?code={statusCode}";

        using var first = await _PostAsync(client, path, key, acceptEncoding: "br");
        using var second = await _PostAsync(client, path, key, acceptEncoding: "br");

        ((int)first.StatusCode).Should().Be(statusCode);
        first.Content.Headers.ContentEncoding.Should().BeEmpty("a status without a body has nothing to encode");
        (await first.Content.ReadAsByteArrayAsync(AbortToken)).Should().BeEmpty();
        ((int)second.StatusCode).Should().Be(statusCode);
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().ContainSingle().Which.Should().Be("true");
        invocations.Value.Should().Be(1);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task should_leave_a_bodyless_error_for_status_code_pages(int statusCode)
    {
        await using var app = await _CreateAppAsync(static app => app.UseStatusCodePages());
        using var client = IdempotencyTestApp.CreateClient(app);

        using var response = await _PostAsync(client, $"/status?code={statusCode}", _UniqueKey());

        ((int)response.StatusCode).Should().Be(statusCode);
        (await response.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .NotBeEmpty("status code pages only write to a response that has not started");
    }

    [Fact]
    public async Task should_answer_204_when_storing_it_fails_and_on_store_error_is_throw()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        operations
            .AdmitAsync(
                Arg.Any<string>(),
                Arg.Any<IdempotencyFingerprint>(),
                Arg.Any<string?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => new ValueTask<IdempotentAdmission>(
                IdempotentAdmission.Admitted(
                    new IdempotencyKey("tenant", call.ArgAt<string>(0)),
                    call.ArgAt<IdempotencyFingerprint>(1),
                    7,
                    new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    false,
                    TimeSpan.FromHours(1)
                )
            ));
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ValueTask>(static _ => throw new InvalidOperationException("store down"));
        var invocations = new StrongBox<int>();
        await using var app = await _CreateAppAsync(invocations: invocations, configureServices: services =>
            services.Replace(ServiceDescriptor.Singleton(operations))
        );
        using var client = IdempotencyTestApp.CreateClient(app);

        using var response = await _PostAsync(client, "/no-content", _UniqueKey());

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        invocations.Value.Should().Be(1);
        await operations
            .Received(1)
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_replay_a_204_whose_client_disconnected_before_the_handler_returned()
    {
        var invocations = new StrongBox<int>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await IdempotencyTestApp.CreateAsync(
            static services =>
                services.AddHeadlessIdempotency(static setup =>
                {
                    setup.UseInMemory();
                    setup.ConfigureOptions(static options => options.PurgeInterval = null);
                }),
            mapAdditionalEndpoints: app => app.MapPost("/abandoned", async (HttpContext context) =>
                {
                    Interlocked.Increment(ref invocations.Value);
                    var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await using var registration = context.RequestAborted.Register(() => aborted.TrySetResult());
                    entered.TrySetResult();
                    await aborted.Task;
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                }),
            configureOuterPipeline: app =>
                app.Use(
                    async (context, next) =>
                    {
                        // In a finally: a middleware that throws must fail the assertions below, not hang the test.
                        try
                        {
                            await next(context);
                        }
                        finally
                        {
                            settled.TrySetResult();
                        }
                    }
                )
        );
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/abandoned");
        request.Content = new StringContent("");
        request.Headers.Add(HttpHeaderNames.IdempotencyKey, key);

        var abandoned = client.SendAsync(request, disconnect.Token);
        await entered.Task.WaitAsync(AbortToken);
        await disconnect.CancelAsync();
        await settled.Task.WaitAsync(AbortToken);
        using var retry = await _PostAsync(client, "/abandoned", key);

        await FluentActions.Awaiting(() => abandoned).Should().ThrowAsync<OperationCanceledException>();
        retry.StatusCode.Should().Be(HttpStatusCode.NoContent);
        retry.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().ContainSingle().Which.Should().Be("true");
        invocations.Value.Should().Be(1);
    }

    private static async Task _ShouldHaveRunTwiceAsync(HttpResponseMessage first, HttpResponseMessage second)
    {
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        second.Headers.Contains(HttpHeaderNames.IdempotentReplayed).Should().BeFalse();
        (await second.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .NotBe(await first.Content.ReadAsStringAsync(AbortToken), "the handler ran again instead of replaying");
    }

    private static Task<WebApplication> _CreateCompressingAppAsync(StrongBox<int> invocations)
    {
        return _CreateAppAsync(
            static app => app.UseResponseCompression(),
            invocations,
            static services =>
            {
                services.AddHeadlessApiResponseCompression();
                services.Configure<ResponseCompressionOptions>(static o => o.EnableForHttps = true);
            }
        );
    }

    private static Task<WebApplication> _CreateAppAsync(
        Action<WebApplication>? configureOuterPipeline = null,
        StrongBox<int>? invocations = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var counter = invocations ?? new StrongBox<int>();

        return IdempotencyTestApp.CreateAsync(
            static services =>
                services.AddHeadlessIdempotency(static setup =>
                {
                    setup.UseInMemory();
                    setup.ConfigureOptions(static options => options.PurgeInterval = null);
                }),
            mapAdditionalEndpoints: app =>
            {
                app.MapPost("/no-content", () =>
                {
                    Interlocked.Increment(ref counter.Value);
                    return Results.NoContent();
                });
                app.MapPost("/bodyless-json", (HttpResponse response, int code) =>
                {
                    Interlocked.Increment(ref counter.Value);
                    response.StatusCode = code;
                    response.ContentType = "application/json";
                    return Task.CompletedTask;
                });
                app.MapPost("/empty-json", (HttpResponse response) =>
                {
                    Interlocked.Increment(ref counter.Value);
                    response.ContentType = "application/json";
                    return Task.CompletedTask;
                });
                app.MapPost("/no-store", static (HttpResponse response) => _Invocation(response, "no-store"));
                app.MapPost("/private", static (HttpResponse response) => _Invocation(response, "private"));
                app.MapPost("/set-cookie", static (HttpResponse response) =>
                {
                    response.Cookies.Append("refresh", Guid.NewGuid().ToString("N"));
                    return Guid.NewGuid().ToString("N");
                });
                app.MapPost("/plain", static () => Guid.NewGuid().ToString("N"));
            },
            configureOuterPipeline: configureOuterPipeline,
            configureServices: configureServices
        );
    }

    // A fresh value per invocation, so equal bodies across two requests prove a replay.
    private static string _Invocation(HttpResponse response, string cacheControl)
    {
        response.Headers.CacheControl = cacheControl;
        return Guid.NewGuid().ToString("N");
    }

    private static string _UniqueKey()
    {
        return $"k-{Guid.NewGuid():N}";
    }

    private static async Task<HttpResponseMessage> _PostAsync(
        HttpClient client,
        string path,
        string key,
        string? acceptEncoding = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Content = new StringContent("");
        request.Headers.Add(HttpHeaderNames.IdempotencyKey, key);

        if (acceptEncoding is not null)
        {
            request.Headers.Add("Accept-Encoding", acceptEncoding);
        }

        return await client.SendAsync(request, cancellationToken: AbortToken);
    }
}
