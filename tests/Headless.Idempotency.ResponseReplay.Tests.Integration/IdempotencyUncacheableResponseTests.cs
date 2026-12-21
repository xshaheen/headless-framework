// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Api;
using Headless.Http;
using Headless.Idempotency;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

#pragma warning disable CA2025 // False positive: _PostAsync awaits SendAsync before its request disposes; tests only hold the outer task.

namespace Tests;

/// <summary>
/// The default cache predicate on a real host and the in-memory provider: a keyed response that forbids storing
/// (<c>Cache-Control: no-store</c> or <c>private</c>) or that sets a cookie runs its handler again on retry, while a
/// plain keyed 2xx still replays.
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

    private static async Task _ShouldHaveRunTwiceAsync(HttpResponseMessage first, HttpResponseMessage second)
    {
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        second.Headers.Contains(HttpHeaderNames.IdempotentReplayed).Should().BeFalse();
        (await second.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .NotBe(await first.Content.ReadAsStringAsync(AbortToken), "the handler ran again instead of replaying");
    }

    private static Task<WebApplication> _CreateAppAsync(Action<WebApplication>? configureOuterPipeline = null)
    {
        return IdempotencyTestApp.CreateAsync(
            static services =>
                services.AddHeadlessIdempotency(static setup =>
                {
                    setup.UseInMemory();
                    setup.ConfigureOptions(static options => options.PurgeInterval = null);
                }),
            mapAdditionalEndpoints: static app =>
            {
                app.MapPost("/no-store", static (HttpResponse response) => _Invocation(response, "no-store"));
                app.MapPost("/private", static (HttpResponse response) => _Invocation(response, "private"));
                app.MapPost("/set-cookie", static (HttpResponse response) =>
                {
                    response.Cookies.Append("refresh", Guid.NewGuid().ToString("N"));
                    return Guid.NewGuid().ToString("N");
                });
                app.MapPost("/plain", static () => Guid.NewGuid().ToString("N"));
            },
            configureOuterPipeline: configureOuterPipeline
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

    private static async Task<HttpResponseMessage> _PostAsync(HttpClient client, string path, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Content = new StringContent("");
        request.Headers.Add(HttpHeaderNames.IdempotencyKey, key);

        return await client.SendAsync(request, cancellationToken: AbortToken);
    }
}
