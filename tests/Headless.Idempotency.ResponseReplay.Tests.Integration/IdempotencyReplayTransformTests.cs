// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Headless.Http;
using Headless.Idempotency;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;

#pragma warning disable CA2025 // False positive: _PostAsync awaits SendAsync before its request disposes; tests only hold the outer task.

namespace Tests;

/// <summary>
/// <see cref="HttpIdempotencyOptions.TransformReplayedResponse" /> on a real host and the in-memory provider, for an MVC
/// action and a Minimal API endpoint. Each handler run stores a fresh value, so a retry that carries the first
/// response's value proves the handler did not run again.
/// </summary>
public sealed class IdempotencyReplayTransformTests : TestBase
{
    private const string _Mvc = "/mvc-transform/orders";
    private const string _Minimal = "/minimal-transform/orders";

    [Theory]
    [InlineData(_Mvc)]
    [InlineData(_Minimal)]
    public async Task should_rewrite_only_the_replay_when_the_transform_returns_a_longer_body(string path)
    {
        await using var app = await _CreateAppAsync(
            static (response, _) =>
            {
                if (
                    response.StatusCode != StatusCodes.Status201Created
                    || JsonNode.Parse(response.Body.Span) is not JsonObject order
                    || !order.Remove("customer_name", out var name)
                )
                {
                    return ValueTask.FromResult(response);
                }

                order["customerDisplayName"] = name;
                var headers = new Dictionary<string, string[]>(response.Headers, StringComparer.OrdinalIgnoreCase)
                {
                    ["ETag"] = ["\"v2\""],
                    ["X-Not-Allowed"] = ["1"],
                };

                return ValueTask.FromResult(
                    response with
                    {
                        Headers = headers,
                        Body = JsonSerializer.SerializeToUtf8Bytes(order),
                    }
                );
            }
        );
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, path, key);
        using var second = await _PostAsync(client, path, key);
        using var third = await _PostAsync(client, path, key);

        var firstBody = await first.Content.ReadAsStringAsync(AbortToken);
        var secondBody = await second.Content.ReadAsByteArrayAsync(AbortToken);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        first.Headers.ETag.Should().BeNull("a fresh response never reaches the transform");
        firstBody.Should().Contain("customer_name");
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        Encoding
            .UTF8.GetString(secondBody)
            .Should()
            .Be(firstBody.Replace("customer_name", "customerDisplayName", StringComparison.Ordinal));
        second.Content.Headers.ContentLength.Should().Be(secondBody.Length);
        second.Content.Headers.ContentType.Should().Be(first.Content.Headers.ContentType);
        second.Headers.Location.Should().Be(first.Headers.Location);
        second.Headers.ETag!.Tag.Should().Be("\"v2\"");
        second.Headers.Contains("X-Not-Allowed").Should().BeFalse();
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().Equal("true");
        (await third.Content.ReadAsByteArrayAsync(AbortToken))
            .Should()
            .Equal(secondBody, "the stored bytes stayed in the old shape, so the transform applies again");
    }

    [Theory]
    [InlineData(_Mvc)]
    [InlineData(_Minimal)]
    public async Task should_replay_an_empty_body_when_the_transform_removes_it(string path)
    {
        await using var app = await _CreateAppAsync(
            static (response, _) => ValueTask.FromResult(response with { Body = default })
        );
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, path, key);
        using var second = await _PostAsync(client, path, key);

        second.StatusCode.Should().Be(HttpStatusCode.Created);
        second.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().Equal("true");
        second.Content.Headers.ContentLength.Should().Be(0);
        (await second.Content.ReadAsByteArrayAsync(AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(_Mvc)]
    [InlineData(_Minimal)]
    public async Task should_answer_500_and_keep_the_stored_response_when_the_transform_throws(string path)
    {
        var fail = true;
        await using var app = await _CreateAppAsync(
            (response, _) =>
                fail ? throw new InvalidOperationException("transform failed") : ValueTask.FromResult(response)
        );
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, path, key);
        using var failed = await _PostAsync(client, path, key);
        fail = false;
        using var recovered = await _PostAsync(client, path, key);

        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        failed.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        failed.Headers.Contains(HttpHeaderNames.IdempotentReplayed).Should().BeFalse();
        failed.Headers.Location.Should().BeNull("nothing of the stored response was written");
        recovered.StatusCode.Should().Be(HttpStatusCode.Created);
        (await recovered.Content.ReadAsByteArrayAsync(AbortToken))
            .Should()
            .Equal(await first.Content.ReadAsByteArrayAsync(AbortToken), "the handler did not run again");
    }

    [Theory]
    [InlineData(_Mvc)]
    [InlineData(_Minimal)]
    public async Task should_replay_the_captured_bytes_when_no_transform_is_set(string path)
    {
        await using var app = await _CreateAppAsync(transform: null);
        using var client = IdempotencyTestApp.CreateClient(app);
        var key = _UniqueKey();

        using var first = await _PostAsync(client, path, key);
        using var second = await _PostAsync(client, path, key);

        second.StatusCode.Should().Be(first.StatusCode);
        second.Headers.Location.Should().Be(first.Headers.Location);
        second.Content.Headers.ContentType.Should().Be(first.Content.Headers.ContentType);
        (await second.Content.ReadAsByteArrayAsync(AbortToken))
            .Should()
            .Equal(await first.Content.ReadAsByteArrayAsync(AbortToken));
    }

    private static Task<WebApplication> _CreateAppAsync(
        Func<HttpIdempotencyReplayedResponse, CancellationToken, ValueTask<HttpIdempotencyReplayedResponse>>? transform
    )
    {
        return IdempotencyTestApp.CreateAsync(
            static services =>
                services.AddHeadlessIdempotency(static setup =>
                {
                    setup.UseInMemory();
                    setup.ConfigureOptions(static options => options.PurgeInterval = null);
                }),
            // Both endpoints set the transform themselves, so the per-endpoint override is what these tests exercise.
            mapAdditionalEndpoints: app =>
            {
                app.MapControllers().WithIdempotency(options => options.TransformReplayedResponse = transform);
                app.MapPost(_Minimal, static () => Results.Created("/orders/1", TransformTestController.NewOrder()))
                    .WithIdempotency(options => options.TransformReplayedResponse = transform);
            },
            configureOuterPipeline: static app => app.UseExceptionHandler(),
            configureServices: static services =>
                services
                    .AddControllers()
                    .ConfigureApplicationPartManager(static manager =>
                    {
                        // Only this assembly's controllers, whatever the entry assembly is.
                        manager.ApplicationParts.Clear();
                        manager.ApplicationParts.Add(new AssemblyPart(typeof(TransformTestController).Assembly));
                    })
        );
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

[ApiController]
[Route("mvc-transform")]
public sealed class TransformTestController : ControllerBase
{
    [HttpPost("orders")]
    public IActionResult Create() => Created("/orders/1", NewOrder());

    // A fresh value per handler run.
    internal static Dictionary<string, string> NewOrder()
    {
        return new(StringComparer.Ordinal) { ["customer_name"] = Guid.NewGuid().ToString("N") };
    }
}
