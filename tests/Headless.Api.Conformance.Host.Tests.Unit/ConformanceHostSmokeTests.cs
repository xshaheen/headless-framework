// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Starts the conformance host on a real Kestrel port, as the web client's lane does, and drives the wire behavior the
/// lane depends on. Tokens expire on the real clock: the host must never mint a token or use a fake clock.
/// </summary>
public sealed class ConformanceHostSmokeTests : TestBase
{
    private const string _Origin = "http://localhost:5173";

    [Fact]
    public async Task should_map_every_endpoint_exactly_once()
    {
        await using var host = _StartHost();

        var routes = host
            .Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Select(endpoint =>
                $"{string.Join(',', endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"])} {endpoint.RoutePattern.RawText}"
            );

        routes
            .Should()
            .BeEquivalentTo(
                "ANY /health",
                "ANY /alive",
                "GET,HEAD {**path:file}",
                "GET /openapi/{documentName}.json",
                "POST /auth/sign-in",
                "POST /auth/refresh",
                "GET /me",
                "POST /notes/",
                "GET /notes/{id:guid}",
                "PUT /notes/{id:guid}",
                "GET /customers/",
                "GET /customers/statuses",
                "GET /customers/{id:guid}",
                "POST /customers/",
                "PUT /customers/{id:guid}",
                "POST /customers/{id:guid}/archive",
                "POST /customers/{id:guid}/documents",
                "GET /customers/{id:guid}/export",
                "POST /orders",
                "POST /uploads",
                "POST /problems/validation",
                "POST /problems/conflict",
                "GET /problems/rate-limited"
            );
    }

    [Fact]
    public async Task should_update_with_the_entity_tag_and_refuse_a_stale_one()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();
        await _SignInAsync(client);

        using var created = await client.PostAsJsonAsync("/notes", new { text = "first" }, AbortToken);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonObject>(AbortToken))!["id"]!.GetValue<Guid>();

        using var read = await client.GetAsync($"/notes/{id}", AbortToken);
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var tag = read.Headers.ETag!.Tag;

        using var updated = await _PutNoteAsync(client, id, "second", tag);
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        updated.Headers.ETag!.Tag.Should().NotBe(tag);

        using var stale = await _PutNoteAsync(client, id, "third", tag);
        stale.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        stale.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await _ErrorCodeAsync(stale)).Should().Be("g:precondition_failed");

        using var untagged = await _PutNoteAsync(client, id, "fourth", ifMatch: null);
        untagged.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        (await _ErrorCodeAsync(untagged)).Should().Be("g:if_match_required");
    }

    [Fact]
    public async Task should_challenge_an_expired_token_and_rotate_the_pair_on_refresh()
    {
        await using var host = _StartHost(accessTokenLifetime: "00:00:01");
        using var client = host.CreateClient();
        var (firstToken, oldRefreshCookie) = await _SignInWithCookieAsync(client);

        // JWT expiry has whole-second precision, so two seconds always passes a one-second lifetime.
        // real-wait: the host validates token lifetimes on the real clock with no skew, which the client must meet.
        await Task.Delay(TimeSpan.FromSeconds(2), AbortToken);

        using var expired = await client.GetAsync("/me", AbortToken);
        expired.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var challenge = expired.Headers.WwwAuthenticate.Should().ContainSingle().Subject;
        challenge.Scheme.Should().Be("Bearer");
        challenge.Parameter.Should().Contain("error=\"invalid_token\"");

        using var refreshed = await client.PostAsync("/auth/refresh", content: null, AbortToken);
        refreshed.StatusCode.Should().Be(HttpStatusCode.OK);
        var secondToken = (await refreshed.Content.ReadFromJsonAsync<JsonObject>(AbortToken))![
            "accessToken"
        ]!.GetValue<string>();
        secondToken.Should().NotBe(firstToken);
        refreshed
            .Headers.GetValues("Set-Cookie")
            .Should()
            .ContainSingle(cookie => cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        // The refresh token rotates: the one just exchanged is refused.
        using var replay = new HttpRequestMessage(HttpMethod.Post, "/auth/refresh");
        replay.Headers.Add("Cookie", oldRefreshCookie);
        using var replayClient = host.CreateClient(
            new WebApplicationFactoryClientOptions { HandleCookies = false, BaseAddress = client.BaseAddress! }
        );
        using var replayed = await replayClient.SendAsync(replay, AbortToken);
        replayed.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_issue_a_new_working_access_token_on_a_refresh_in_the_same_second_as_sign_in()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();
        var (firstToken, _) = await _SignInWithCookieAsync(client);

        using var refreshed = await client.PostAsync("/auth/refresh", content: null, AbortToken);

        refreshed.StatusCode.Should().Be(HttpStatusCode.OK);
        var secondToken = (await refreshed.Content.ReadFromJsonAsync<JsonObject>(AbortToken))![
            "accessToken"
        ]!.GetValue<string>();
        secondToken.Should().NotBe(firstToken);

        // Checked here and not on the one-second host: whole-second expiry can leave a token of that host only
        // milliseconds to live.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secondToken);
        using var me = await client.GetAsync("/me", AbortToken);
        me.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_admit_the_lane_origin_with_credentials_and_expose_the_challenge()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/notes");
        preflight.Headers.Add("Origin", _Origin);
        preflight.Headers.Add("Access-Control-Request-Method", "PUT");
        preflight.Headers.Add("Access-Control-Request-Headers", "authorization,if-match,content-type");
        using var answer = await client.SendAsync(preflight, AbortToken);

        answer.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal(_Origin);
        answer.Headers.GetValues("Access-Control-Allow-Credentials").Should().Equal("true");
        string.Join(',', answer.Headers.GetValues("Access-Control-Allow-Methods")).Should().Contain("PUT");
        string.Join(',', answer.Headers.GetValues("Access-Control-Allow-Headers"))
            .Should()
            .ContainAll("authorization", "if-match", "content-type");

        using var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Add("Origin", _Origin);
        using var unauthorized = await client.SendAsync(request, AbortToken);

        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        string.Join(',', unauthorized.Headers.GetValues("Access-Control-Expose-Headers"))
            .Should()
            .Contain("WWW-Authenticate")
            .And.Contain("ETag")
            .And.Contain("Idempotent-Replayed");
    }

    [Fact]
    public async Task should_replay_an_idempotent_write_and_echo_a_multipart_boundary()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();
        await _SignInAsync(client);

        var key = Guid.NewGuid().ToString("N");
        using var first = await _PostOrderAsync(client, key);
        using var second = await _PostOrderAsync(client, key);

        first.StatusCode.Should().Be(HttpStatusCode.Created, await first.Content.ReadAsStringAsync(AbortToken));
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        first.Headers.Contains("Idempotent-Replayed").Should().BeFalse();
        second.Headers.GetValues("Idempotent-Replayed").Should().Equal("true");
        (await second.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be(await first.Content.ReadAsStringAsync(AbortToken));

        using var form = new MultipartFormDataContent("conformance-boundary");
        using var title = new StringContent("note");
        using var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(title, "title");
        form.Add(file, "file", "a.png");
        using var upload = await client.PostAsync("/uploads", form, AbortToken);

        upload.StatusCode.Should().Be(HttpStatusCode.OK);
        var echo = (await upload.Content.ReadFromJsonAsync<JsonObject>(AbortToken))!;
        echo["boundary"]!.GetValue<string>().Should().Be("conformance-boundary");
        echo["fields"]!["title"]!.GetValue<string>().Should().Be("note");
        echo["files"]![0]!["length"]!.GetValue<long>().Should().Be(3);
    }

    [Fact]
    public async Task should_answer_a_concurrent_duplicate_with_the_in_flight_409()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();
        await _SignInAsync(client);

        var key = Guid.NewGuid().ToString("N");
#pragma warning disable CA2025 // False positive: the first request is awaited below, before the client is disposed.
        var first = _PostOrderAsync(client, key, delayMs: 3000);
#pragma warning restore CA2025

        // real-wait: the first request holds its admission on the server and exposes no signal a client could await.
        await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);
        using var duplicate = await _PostOrderAsync(client, key, delayMs: 3000);
        using var completed = await first;

        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        duplicate.Headers.Contains("Retry-After").Should().BeTrue();
        (await _ErrorCodeAsync(duplicate)).Should().Be("g:idempotency_in_flight");
        completed.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task should_refuse_a_sign_in_with_a_wrong_password()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/auth/sign-in",
            new { userName = "conformance", password = "wrong" },
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task should_answer_the_framework_problem_documents()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();

        using var invalid = await client.PostAsJsonAsync("/problems/validation", new { name = "" }, AbortToken);
        invalid.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var errors = (await invalid.Content.ReadFromJsonAsync<JsonObject>(AbortToken))!["errors"]!.AsObject();
        errors.Select(field => field.Key).Should().ContainSingle();

        using var conflict = await client.PostAsync("/problems/conflict", content: null, AbortToken);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _ErrorCodeAsync(conflict)).Should().Be("g:concurrency_failure");

        using var allowed = await client.GetAsync("/problems/rate-limited", AbortToken);
        using var limited = await client.GetAsync("/problems/rate-limited", AbortToken);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.Contains("Retry-After").Should().BeTrue();
        (await _ErrorCodeAsync(limited)).Should().Be("g:rate_limit_exceeded");
    }

    [Fact]
    public async Task should_publish_every_client_semantics_extension_in_the_document()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();

        using var response = await client.GetAsync("/openapi/v1.json", AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = (await response.Content.ReadFromJsonAsync<JsonObject>(AbortToken))!;
        var paths = document["paths"]!;

        var read = paths["/notes/{id}"]!["get"]!;
        var update = paths["/notes/{id}"]!["put"]!;
        ((string?)update["x-headless-entity-tag-source"]).Should().Be((string?)read["operationId"]);
        _Codes(update).Should().Contain(["412 g:precondition_failed", "428 g:if_match_required"]);

        var order = paths["/orders"]!["post"]!;
        JsonNode
            .DeepEquals(
                order["x-headless-idempotency"],
                JsonNode.Parse("""{ "header": "Idempotency-Key", "required": true }""")
            )
            .Should()
            .BeTrue();
        _Codes(order).Should().Contain(["400 g:idempotency_key_required", "409 g:idempotency_in_flight"]);

        _Codes(paths["/problems/conflict"]!["post"]!).Should().Equal("409 g:concurrency_failure");

        // The error-code table holds every code an operation lists, and the header names a client branches on.
        var table = document["x-headless-error-codes"]!
            .AsArray()
            .Select(entry => (string)entry!["code"]!)
            .ToHashSet(StringComparer.Ordinal);
        table.Should().Contain(["g:concurrency_failure", "g:idempotency_key_required"]);
        document["x-headless-headers"]!
            .AsArray()
            .Select(header => (string?)header!["name"])
            .Should()
            .Contain(["Idempotency-Key", "If-Match"]);

        // Every header parameter is text.
        var headers = paths
            .AsObject()
            .SelectMany(path => path.Value!.AsObject().Select(operation => operation.Value!))
            .SelectMany(operation => operation["parameters"]?.AsArray() ?? [])
            .Where(parameter => string.Equals((string?)parameter!["in"], "header", StringComparison.Ordinal))
            .ToList();
        headers.Should().NotBeEmpty();
        headers
            .Should()
            .OnlyContain(parameter =>
                string.Equals((string?)parameter!["schema"]!["type"], "string", StringComparison.Ordinal)
            );
    }

    private static string[] _Codes(JsonNode operation) =>
        [
            .. operation["x-headless-problem-codes"]!
                .AsArray()
                .Select(entry => $"{(int)entry!["status"]!} {(string)entry["code"]!}"),
        ];

    private static ConformanceHostFactory _StartHost(string? accessTokenLifetime = null)
    {
        var host = new ConformanceHostFactory(accessTokenLifetime);
        host.UseKestrel();
        host.StartServer();

        return host;
    }

    private static async Task<string> _SignInAsync(HttpClient client) =>
        (await _SignInWithCookieAsync(client)).AccessToken;

    private static async Task<(string AccessToken, string RefreshCookie)> _SignInWithCookieAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync(
            "/auth/sign-in",
            new { userName = "conformance", password = "conformance-password" },
            AbortToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = (await response.Content.ReadFromJsonAsync<JsonObject>(AbortToken))![
            "accessToken"
        ]!.GetValue<string>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var refreshCookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        return (token, refreshCookie);
    }

    private static async Task<HttpResponseMessage> _PutNoteAsync(
        HttpClient client,
        Guid id,
        string text,
        string? ifMatch
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/notes/{id}")
        {
            Content = JsonContent.Create(new { text }),
        };

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, AbortToken);
    }

    private static async Task<HttpResponseMessage> _PostOrderAsync(HttpClient client, string key, int? delayMs = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = JsonContent.Create(new { item = "book", delayMs }),
        };
        request.Headers.Add("Idempotency-Key", key);

        return await client.SendAsync(request, AbortToken);
    }

    private static async Task<string?> _ErrorCodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(AbortToken);

        // A problem names one failure in error.code, or several in errors[].code.
        return (string?)body?["error"]?["code"] ?? (string?)body?["errors"]?.AsArray().FirstOrDefault()?["code"];
    }
}
