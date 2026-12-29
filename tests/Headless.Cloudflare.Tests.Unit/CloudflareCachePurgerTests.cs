// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Cloudflare;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class CloudflareCachePurgerTests : CloudflareTestBase
{
    private const string _PurgeUri = $"https://api.cloudflare.com/client/v4/zones/{ZoneId}/purge_cache";

    [Fact]
    public async Task should_post_the_urls_to_the_zones_purge_endpoint_with_the_bearer_token()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);

        // when
        await purger.PurgeUrlsAsync(["https://www.example.com/app.css", "https://www.example.com/app.js"], AbortToken);

        // then
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri!.ToString().Should().Be(_PurgeUri);
        request.GetHeader("Authorization").Should().Be($"Bearer {ApiToken}");
        request.GetHeader("Content-Type").Should().StartWith("application/json");
        request.Body.Should().Be("""{"files":["https://www.example.com/app.css","https://www.example.com/app.js"]}""");
    }

    [Fact]
    public async Task should_report_the_rate_limit_of_a_later_batch_without_waiting_it_out()
    {
        // given 75 URLs, 70 of them distinct, so three requests of at most 30
        var urls = Enumerable.Range(0, 70).Select(i => $"https://www.example.com/page/{i}").ToList();
        urls.AddRange(urls.Take(5));
        var rateLimited = Json(
            HttpStatusCode.TooManyRequests,
            """{"success":false,"errors":[{"code":971,"message":"Please wait and consider throttling your request speed"}],"messages":[],"result":null}"""
        );
        rateLimited.Headers.Add("CF-RAY", "8a1b2c3d-CAI");
        rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        using var handler = StubHttpMessageHandler.FromSequence(Success(), rateLimited);
        var purger = _DefaultPurger(handler);

        // when
        var act = () => purger.PurgeUrlsAsync(urls, AbortToken);

        // then
        var error = (await act.Should().ThrowExactlyAsync<CloudflareApiException>()).Which;
        error.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        error.CfRay.Should().Be("8a1b2c3d-CAI");
        error.RetryAfter.Should().Be(TimeSpan.FromSeconds(12));
        error.CompletedBatchCount.Should().Be(1);
        error.TotalBatchCount.Should().Be(3);
        error
            .Errors.Should()
            .Equal(
                new CloudflareApiError
                {
                    Code = 971,
                    Message = "Please wait and consider throttling your request speed",
                }
            );
        handler.CallCount.Should().Be(2);
        handler.Requests[0].Body.Should().Be(_FilesBody(urls.Take(30)));
        handler.Requests[1].Body.Should().Be(_FilesBody(urls.Skip(30).Take(30)));
    }

    [Fact]
    public async Task should_measure_an_http_date_retry_after_against_the_clock()
    {
        // given
        var rateLimited = Json(HttpStatusCode.TooManyRequests, """{"success":false,"errors":[],"messages":[]}""");
        rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(Clock.GetUtcNow().AddSeconds(90));
        using var handler = StubHttpMessageHandler.FromSequence(rateLimited);
        var purger = _DefaultPurger(handler);

        // when
        var act = () => purger.PurgeTagsAsync(["product-42"], AbortToken);

        // then
        var error = (await act.Should().ThrowExactlyAsync<CloudflareApiException>()).Which;
        error.RetryAfter.Should().Be(TimeSpan.FromSeconds(90));
        error.CfRay.Should().BeNull();
        error.CompletedBatchCount.Should().Be(0);
        error.TotalBatchCount.Should().Be(1);
    }

    [Fact]
    public async Task should_throw_when_a_success_status_reports_failure()
    {
        // given
        const string body =
            """{"success":false,"errors":[{"code":1134,"message":"Invalid url"}],"messages":[],"result":null}""";
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, body);
        var purger = _DefaultPurger(handler);

        // when
        var act = () => purger.PurgeUrlsAsync(["https://www.example.com/"], AbortToken);

        // then
        var error = (await act.Should().ThrowExactlyAsync<CloudflareApiException>()).Which;
        error.StatusCode.Should().Be(HttpStatusCode.OK);
        error.Errors.Should().ContainSingle().Which.Code.Should().Be(1134);
        error.RetryAfter.Should().BeNull();
        error.Message.Should().Contain("1134").And.NotContain("Invalid url");
    }

    [Fact]
    public async Task should_throw_with_no_errors_when_the_body_is_not_cloudflare_json()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.Unauthorized, "<html>denied</html>", "text/html");
        var purger = _DefaultPurger(handler);

        // when
        var act = () => purger.PurgeHostsAsync(["images.example.com"], AbortToken);

        // then
        var error = (await act.Should().ThrowExactlyAsync<CloudflareApiException>()).Which;
        error.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        error.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task should_throw_cloudflare_api_exception_when_response_content_type_has_invalid_charset()
    {
        // given 31 URLs (2 batches): batch 1 succeeds, batch 2 returns an error page with a bogus charset.
        var urls = Enumerable.Range(0, 31).Select(i => $"https://www.example.com/page/{i}").ToList();
        var invalidCharset = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new ByteArrayContent("<html>waf blocked</html>"u8.ToArray()),
        };
        invalidCharset.Content.Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=bogus");
        invalidCharset.Headers.Add("CF-RAY", "8a1b2c3d-CAI");
        using var handler = StubHttpMessageHandler.FromSequence(Success(), invalidCharset);
        var purger = _DefaultPurger(handler);

        // when
        var act = () => purger.PurgeUrlsAsync(urls, AbortToken);

        // then
        var error = (await act.Should().ThrowExactlyAsync<CloudflareApiException>()).Which;
        error.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        error.CfRay.Should().Be("8a1b2c3d-CAI");
        error.CompletedBatchCount.Should().Be(1);
        error.TotalBatchCount.Should().Be(2);
        error.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task should_stop_remaining_batches_and_propagate_a_transport_failure()
    {
        // given 61 URLs (3 batches): batch 1 succeeds, batch 2 hits a transport error, batch 3 must not be sent.
        var urls = Enumerable.Range(0, 61).Select(i => $"https://www.example.com/page/{i}").ToList();
        var calls = 0;
        using var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            return calls == 1 ? Success() : throw new HttpRequestException("connection reset");
        });
        var purger = BuildProvider(
                setup => setup.UseCachePurge(DefaultZone),
                configureServices: services =>
                    services.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(options =>
                        options.HttpMessageHandlerBuilderActions.Add(builder =>
                        {
                            builder.AdditionalHandlers.Clear();
                            builder.PrimaryHandler = handler;
                        })
                    )
            )
            .GetRequiredService<ICloudflareCachePurger>();

        // when
        var act = () => purger.PurgeUrlsAsync(urls, AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<HttpRequestException>().WithMessage("connection reset");
        handler.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task should_send_nothing_for_an_empty_input()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);

        // when
        await purger.PurgeUrlsAsync([], AbortToken);
        await purger.PurgeFilesAsync([], AbortToken);
        await purger.PurgeTagsAsync([], AbortToken);
        await purger.PurgePrefixesAsync([], AbortToken);
        await purger.PurgeHostsAsync([], AbortToken);

        // then
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_purge_nothing_when_a_later_entry_is_invalid()
    {
        // given
        var urls = Enumerable.Range(0, 60).Select(i => $"https://www.example.com/page/{i}").ToList();
        urls[45] = "/relative/page";
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);

        // when
        var act = () => purger.PurgeUrlsAsync(urls, AbortToken);

        // then
        (await act.Should().ThrowExactlyAsync<ArgumentException>())
            .Which.Should()
            .Match<ArgumentException>(e =>
                e.ParamName == "urls" && e.Message.Contains("index 45", StringComparison.Ordinal)
            );
        handler.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData("urls", "ftp://www.example.com/file")]
    [InlineData("urls", "www.example.com/file")]
    [InlineData("urls", "")]
    [InlineData("tags", "")]
    [InlineData("tags", "   ")]
    [InlineData("tags", "a,b")]
    [InlineData("prefixes", "https://www.example.com/assets")]
    [InlineData("prefixes", "/assets")]
    [InlineData("prefixes", "www.example.com/assets?v=1")]
    [InlineData("prefixes", "www.example.com/assets#top")]
    [InlineData("prefixes", "www.example.com/my assets")]
    [InlineData("prefixes", " ")]
    [InlineData("hosts", "https://images.example.com")]
    [InlineData("hosts", "images example.com")]
    [InlineData("hosts", "10.0.0.1")]
    [InlineData("hosts", "")]
    public async Task should_reject_an_invalid_entry(string method, string entry)
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);
        string[] input = ["valid.example.com", entry];

        // when
        var act = method switch
        {
            "urls" => () => purger.PurgeUrlsAsync(["https://www.example.com/", entry], AbortToken),
            "tags" => () => purger.PurgeTagsAsync(input, AbortToken),
            "prefixes" => () => purger.PurgePrefixesAsync(input, AbortToken),
            _ => (Func<Task>)(() => purger.PurgeHostsAsync(input, AbortToken)),
        };

        // then
        (await act.Should().ThrowExactlyAsync<ArgumentException>()).Which.Message.Should().Contain("index 1");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_a_tag_longer_than_1024_characters_and_a_null_entry()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);

        // when
        var tooLong = () => purger.PurgeTagsAsync([new string('t', 1025)], AbortToken);
        var nullEntry = () => purger.PurgeUrlsAsync([null!], AbortToken);
        var nullFile = () => purger.PurgeFilesAsync([null!], AbortToken);
        var nullInput = () => purger.PurgeTagsAsync(null!, AbortToken);

        // then
        await tooLong.Should().ThrowExactlyAsync<ArgumentException>();
        await nullEntry.Should().ThrowExactlyAsync<ArgumentException>();
        await nullFile.Should().ThrowExactlyAsync<ArgumentException>();
        (await nullInput.Should().ThrowExactlyAsync<ArgumentNullException>()).Which.ParamName.Should().Be("tags");
        await purger.PurgeTagsAsync([new string('t', 1024)], AbortToken);
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task should_drop_duplicates_by_each_kinds_rules()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);

        // when
        await purger.PurgeTagsAsync(["Product-42", "product-42", "category-7"], AbortToken);
        await purger.PurgeHostsAsync(["Images.Example.com", "images.example.com"], AbortToken);
        await purger.PurgePrefixesAsync(
            ["www.example.com/assets", "www.example.com/assets", "www.example.com/Assets"],
            AbortToken
        );

        // then
        handler.Requests[0].Body.Should().Be("""{"tags":["Product-42","category-7"]}""");
        handler.Requests[1].Body.Should().Be("""{"hosts":["Images.Example.com"]}""");
        handler.Requests[2].Body.Should().Be("""{"prefixes":["www.example.com/assets","www.example.com/Assets"]}""");
    }

    [Fact]
    public async Task should_send_files_with_their_headers_and_drop_the_same_variant_twice()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);
        CloudflarePurgeFile[] files =
        [
            new()
            {
                Url = "https://www.example.com/",
                Headers = new Dictionary<string, string> { ["CF-Device-Type"] = "mobile", ["Accept-Language"] = "ar" },
            },
            new()
            {
                Url = "https://www.example.com/",
                Headers = new Dictionary<string, string> { ["accept-language"] = "ar", ["CF-Device-Type"] = "mobile" },
            },
            new()
            {
                Url = "https://www.example.com/",
                Headers = new Dictionary<string, string> { ["CF-Device-Type"] = "desktop" },
            },
            new() { Url = "https://www.example.com/" },
            new() { Url = "https://www.example.com/", Headers = new Dictionary<string, string>() },
        ];

        // when
        await purger.PurgeFilesAsync(files, AbortToken);

        // then
        handler
            .Requests.Single()
            .Body.Should()
            .Be(
                """{"files":[{"url":"https://www.example.com/","headers":{"CF-Device-Type":"mobile","Accept-Language":"ar"}},{"url":"https://www.example.com/","headers":{"CF-Device-Type":"desktop"}},{"url":"https://www.example.com/"}]}"""
            );
    }

    [Fact]
    public async Task should_reject_a_file_with_an_invalid_url()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);

        // when
        var act = () => purger.PurgeFilesAsync([new CloudflarePurgeFile { Url = "not a url" }], AbortToken);

        // then
        (await act.Should().ThrowExactlyAsync<ArgumentException>()).Which.ParamName.Should().Be("files");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_purge_everything_with_the_explicit_flag()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = _DefaultPurger(handler);

        // when
        await purger.PurgeEverythingAsync(AbortToken);

        // then
        handler.Requests.Single().Body.Should().Be("""{"purge_everything":true}""");
    }

    [Fact]
    public async Task should_stop_between_batches_when_cancelled()
    {
        // given
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var handler = new StubHttpMessageHandler(_ =>
        {
            cancellation.Cancel();
            return Success();
        });
        var purger = _DefaultPurger(handler);
        var urls = Enumerable.Range(0, 31).Select(i => $"https://www.example.com/{i}");

        // when
        var act = () => purger.PurgeUrlsAsync(urls, cancellation.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task should_retry_a_rate_limit_that_asks_for_a_short_wait()
    {
        // given
        var rateLimited = Json(HttpStatusCode.TooManyRequests, """{"success":false,"errors":[],"messages":[]}""");
        rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
        using var handler = StubHttpMessageHandler.FromSequence(rateLimited, Success());
        var purger = _DefaultPurger(handler);

        // when
        var purge = purger.PurgeUrlsAsync(["https://www.example.com/"], AbortToken);
        await Clock.WhenTimerCreated(TimeSpan.FromSeconds(2)).Bounded();
        Clock.Advance(TimeSpan.FromSeconds(2));
        await purge.Bounded();

        // then
        handler.CallCount.Should().Be(2);
        handler.Requests[1].Body.Should().Be("""{"files":["https://www.example.com/"]}""");
    }

    [Fact]
    public async Task should_send_to_a_base_url_without_a_trailing_slash_under_its_version_segment()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var purger = BuildProvider(
                setup =>
                    setup.UseCachePurge(o =>
                    {
                        DefaultZone(o);
                        o.ApiBaseUrl = "http://localhost:8787/client/v4";
                    }),
                handler
            )
            .GetRequiredService<ICloudflareCachePurger>();

        // when
        await purger.PurgeEverythingAsync(AbortToken);

        // then
        handler
            .Requests.Single()
            .RequestUri!.ToString()
            .Should()
            .Be($"http://localhost:8787/client/v4/zones/{ZoneId}/purge_cache");
    }

    [Fact]
    public async Task should_resolve_named_zones_without_a_default_zone()
    {
        // given
        const string otherZone = "9a7806061c88ada191ed06f989cc3dac";
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, SuccessBody);
        var services = BuildProvider(
            setup =>
                setup
                    .AddNamedZone("storefront", DefaultZone)
                    .AddNamedZone("media", o =>
                    {
                        o.ZoneId = otherZone;
                        o.ApiToken = "media-token";
                    }),
            handler
        );
        var zones = services.GetRequiredService<ICloudflareCachePurgerProvider>();

        // when
        await zones.GetPurger("media").PurgeEverythingAsync(AbortToken);
        await services.GetRequiredKeyedService<ICloudflareCachePurger>("storefront").PurgeEverythingAsync(AbortToken);

        // then
        zones.RegisteredNames.Should().BeEquivalentTo("storefront", "media");
        services.GetService<ICloudflareCachePurger>().Should().BeNull();
        zones.GetPurgerOrNull("missing").Should().BeNull();
        zones
            .Invoking(z => z.GetPurger("missing"))
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*'missing'*");
        handler.Requests[0].RequestUri!.ToString().Should().Contain(otherZone);
        handler.Requests[0].GetHeader("Authorization").Should().Be("Bearer media-token");
        handler.Requests[1].RequestUri!.ToString().Should().Be(_PurgeUri);
    }

    [Fact]
    public void should_not_hand_out_the_default_zone_or_a_foreign_keyed_purger_through_the_provider()
    {
        // given
        var services = BuildProvider(
            setup => setup.UseCachePurge(DefaultZone),
            configureServices: s =>
                s.AddKeyedSingleton<ICloudflareCachePurger>("foreign", (sp, _) =>
                    sp.GetRequiredService<ICloudflareCachePurger>()
                )
        );
        var zones = services.GetRequiredService<ICloudflareCachePurgerProvider>();

        // when
        var foreign = zones.GetPurgerOrNull("foreign");

        // then
        zones.RegisteredNames.Should().BeEmpty();
        foreign.Should().BeNull();
        services.GetRequiredService<ICloudflareCachePurger>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void should_retry_only_a_retry_after_of_at_most_five_seconds(int? seconds, bool exceeds)
    {
        // given
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (seconds is { } value)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(value));
        }

        // when
        var result = CloudflareCachePurgeResilience.ExceedsMaxRetryAfter(response);

        // then
        result.Should().Be(exceeds);
    }

    [Theory]
    [InlineData(3, true, false)]
    [InlineData(30, true, true)]
    [InlineData(3, false, true)]
    public void should_measure_a_date_retry_after_against_the_response_date(int seconds, bool withDate, bool exceeds)
    {
        // given
        var sentAt = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        using var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(sentAt.AddSeconds(seconds));
        if (withDate)
        {
            response.Headers.Date = sentAt;
        }

        // when
        var result = CloudflareCachePurgeResilience.ExceedsMaxRetryAfter(response);

        // then
        result.Should().Be(exceeds);
    }

    [Fact]
    public void should_report_a_past_retry_after_date_as_no_wait()
    {
        // given
        var now = Clock.GetUtcNow();

        // when
        var past = CloudflareCachePurger.GetRetryAfter(new RetryConditionHeaderValue(now.AddMinutes(-1)), now);
        var none = CloudflareCachePurger.GetRetryAfter(null, now);

        // then
        past.Should().Be(TimeSpan.Zero);
        none.Should().BeNull();
    }

    private ICloudflareCachePurger _DefaultPurger(HttpMessageHandler handler) =>
        BuildProvider(setup => setup.UseCachePurge(DefaultZone), handler).GetRequiredService<ICloudflareCachePurger>();

    private static string _FilesBody(IEnumerable<string> urls) =>
        "{\"files\":[" + string.Join(',', urls.Select(static u => $"\"{u}\"")) + "]}";
}
