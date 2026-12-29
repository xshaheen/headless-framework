// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Api.ServiceDefaults.Internal;
using Headless.Context;
using Headless.Http;
using Headless.Logging;
using Headless.Primitives;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Enrichment;
using Microsoft.Extensions.Logging;

namespace Tests.Logging;

public sealed class RequestLogEnricherTests : TestBase
{
    [Fact]
    public void should_add_user_account_correlation_ip_and_headers_inside_a_request()
    {
        // given
        var context = _Context(
            userId: "u-1",
            accountId: "a-1",
            correlationId: "corr-1",
            ip: "203.0.113.7",
            headers: new() { ["User-Agent"] = "agent/1.0", ["X-Client-Version"] = "2.3" }
        );

        // when
        var tags = _Enrich(context);

        // then
        tags.Should()
            .BeEquivalentTo(
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["UserId"] = "u-1",
                    ["AccountId"] = "a-1",
                    ["CorrelationId"] = "corr-1",
                    ["ClientIp"] = "203.0.113.7",
                    ["UserAgent"] = "agent/1.0",
                    ["XClientVersion"] = "2.3",
                }
            );
    }

    [Fact]
    public void should_add_nothing_for_an_anonymous_request_without_ip_or_headers()
    {
        // given
        var context = _Context();

        // when
        var tags = _Enrich(context);

        // then
        tags.Should().BeEmpty();
    }

    [Fact]
    public void should_add_nothing_and_not_throw_outside_a_request()
    {
        // given
        var enricher = new RequestLogEnricher(new HttpContextAccessor(), new HeadlessLoggingOptions());
        var collector = new Collector();

        // when
        var act = () => enricher.Enrich(collector);

        // then
        act.Should().NotThrow();
        collector.Tags.Should().BeEmpty();
    }

    [Fact]
    public void should_truncate_a_long_header_to_the_configured_length()
    {
        // given
        var context = _Context(headers: new() { ["User-Agent"] = new string('a', 2000) });

        // when
        var tags = _Enrich(context, new HeadlessLoggingOptions { MaxHeaderLength = 64 });

        // then
        ((string)tags["UserAgent"]).Should().HaveLength(64);
    }

    [Fact]
    public void should_strip_line_breaks_escape_characters_and_unicode_separators_from_a_header()
    {
        // given
        var context = _Context(headers: new() { ["User-Agent"] = "agent\r\nInjected: yes\u001b[31m\u2028\u202eend" });

        // when
        var tags = _Enrich(context);

        // then: the ESC that activates an ANSI sequence goes, and its printable rest stays as inert text
        tags["UserAgent"].Should().Be("agentInjected: yes[31mend");
    }

    [Fact]
    public void should_sanitize_and_truncate_the_correlation_id()
    {
        // given
        var context = _Context(correlationId: "corr\r\nInjected: yes" + new string('a', 2000));

        // when
        var tags = _Enrich(context, new HeadlessLoggingOptions { MaxHeaderLength = 64 });

        // then
        var correlationId = (string)tags["CorrelationId"];
        correlationId.Should().HaveLength(64).And.StartWith("corrInjected: yes").And.NotContainAny("\r", "\n");
    }

    [Fact]
    public void should_read_the_client_ip_on_each_entry_so_forwarded_headers_later_in_the_request_show()
    {
        // given: the first entry is written before the forwarded-headers middleware rewrites the remote address
        var webClient = Substitute.For<IWebClientInfoProvider>();
        webClient.IpAddress.Returns("10.0.0.1");
        var context = _Context(webClient: webClient);
        _Enrich(context)["ClientIp"].Should().Be("10.0.0.1");

        // when
        webClient.IpAddress.Returns("203.0.113.7");
        var tags = _Enrich(context);

        // then
        tags["ClientIp"].Should().Be("203.0.113.7");
    }

    [Fact]
    public void should_read_the_user_on_each_entry_so_authentication_later_in_the_request_shows()
    {
        // given: the first entry is written before authentication sets the user
        var user = Substitute.For<ICurrentUser>();
        var context = _Context(user: user);
        _Enrich(context).Should().NotContainKey("UserId");

        // when
        user.UserId.Returns(new UserId("u-late"));
        var tags = _Enrich(context);

        // then
        tags["UserId"].Should().Be("u-late");
    }

    [Fact]
    public void should_not_mutate_http_context_items_when_caching_headers()
    {
        // given
        var context = _Context(headers: new() { ["User-Agent"] = "agent/1.0", ["X-Client-Version"] = "2.3" });

        // when
        var tags = _Enrich(context);

        // then
        tags["UserAgent"].Should().Be("agent/1.0");
        tags["XClientVersion"].Should().Be("2.3");
        context.Items.Should().BeEmpty();
    }

    [Fact]
    public void should_still_enrich_request_tags_when_request_services_is_disposed()
    {
        // given: a disposed request scope (as occurs when a scoped service logs inside Dispose/DisposeAsync)
        var rootServices = new ServiceCollection().BuildServiceProvider();
        var scope = rootServices.CreateScope();
        var context = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(
                new ClaimsIdentity(
                    [
                        new Claim(UserClaimTypes.UserId, "u-disposing"),
                        new Claim(UserClaimTypes.AccountId, "a-disposing"),
                    ],
                    authenticationType: "Test"
                )
            ),
        };
        context.Request.Headers[HttpHeaderNames.CorrelationId] = "corr-disposing";
        context.Request.Headers[HttpHeaderNames.UserAgent] = "agent/2.0";
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.9");
        scope.Dispose();
        rootServices.Dispose();

        // when
        var tags = _Enrich(context);

        // then
        tags.Should()
            .BeEquivalentTo(
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["UserId"] = "u-disposing",
                    ["AccountId"] = "a-disposing",
                    ["CorrelationId"] = "corr-disposing",
                    ["ClientIp"] = "203.0.113.9",
                    ["UserAgent"] = "agent/2.0",
                }
            );
    }

    [Fact]
    public void should_enrich_multi_identity_principal_and_handle_null_user_when_request_services_is_disposed()
    {
        // given
        var rootServices = new ServiceCollection().BuildServiceProvider();
        var scope = rootServices.CreateScope();
        var multiIdentityContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal([
                new ClaimsIdentity(),
                new ClaimsIdentity([new Claim(UserClaimTypes.UserId, "u-secondary")], authenticationType: "Test"),
            ]),
        };
        var nullUserContext = Substitute.For<HttpContext>();
        nullUserContext.RequestServices.Returns(scope.ServiceProvider);
        nullUserContext.User.Returns((ClaimsPrincipal)null!);
        nullUserContext.Request.Returns(new DefaultHttpContext().Request);
        nullUserContext.Connection.Returns(new DefaultHttpContext().Connection);
        scope.Dispose();
        rootServices.Dispose();

        // when
        var multiTags = _Enrich(multiIdentityContext);
        var nullTags = _Enrich(nullUserContext);

        // then
        multiTags.Should().ContainKey("UserId").WhoseValue.Should().Be("u-secondary");
        nullTags.Should().NotContainKey("UserId");
    }

    [Fact]
    public async Task should_enrich_concurrent_calls_on_one_http_context_without_mutating_items()
    {
        // given
        var context = _Context(
            userId: "u-concurrent",
            headers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [HttpHeaderNames.UserAgent] = "agent/3.0",
            }
        );
        var enricher = new RequestLogEnricher(
            new HttpContextAccessor { HttpContext = context },
            new HeadlessLoggingOptions()
        );

        // when
        var tasks = Enumerable
            .Range(0, 16)
            .Select(_ =>
                Task.Run(
                    () =>
                    {
                        var collector = new Collector();
                        enricher.Enrich(collector);
                        return collector.Tags;
                    },
                    AbortToken
                )
            );
        var results = await Task.WhenAll(tasks);

        // then
        results.Should().AllSatisfy(tags => tags["UserAgent"].Should().Be("agent/3.0"));
        context.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task should_carry_request_fields_on_an_entry_written_by_an_endpoint_of_an_add_headless_host()
    {
        // given
        using var sink = new CapturingProvider();

        // when
        await _LogInsideAuthenticatedRequestAsync(sink, logger => logger.LogWarning("inside the request"));

        // then
        var (_, properties) = sink.Entries.Should().ContainSingle(e => e.Message == "inside the request").Subject;
        properties.Should().Contain(new KeyValuePair<string, object?>("UserAgent", "probe/9.9"));
        properties.Should().Contain(new KeyValuePair<string, object?>("XClientVersion", "2.3"));
        properties.Should().Contain(new KeyValuePair<string, object?>("UserId", "u-request"));
        properties.Should().Contain(new KeyValuePair<string, object?>("AccountId", "a-request"));
        properties.Should().Contain(new KeyValuePair<string, object?>("CorrelationId", "corr-request"));
        properties.Select(p => p.Key).Should().Contain(["ClientIp", "service.name", "process.pid"]);
        properties.Should().OnlyHaveUniqueItems(p => p.Key);
    }

    [Fact]
    public async Task should_keep_the_template_value_and_add_no_second_key_when_the_message_has_a_hole_named_like_a_request_field()
    {
        // given
        using var sink = new CapturingProvider();

        // when
        await _LogInsideAuthenticatedRequestAsync(sink, logger =>
            logger.LogWarning(
                "Reset {UserId} {AccountId} {CorrelationId} {ClientIp} {UserAgent} {XClientVersion}",
                "u-template",
                "a-template",
                "corr-template",
                "ip-template",
                "agent-template",
                "client-template"
            )
        );

        // then: a duplicate key is invalid OTLP and leaves a log query to pick either value
        var (_, properties) = sink.Entries.Should().ContainSingle(e => e.Message.StartsWith("Reset ")).Subject;
        properties.Should().OnlyHaveUniqueItems(p => p.Key);
        properties.Should().Contain(new KeyValuePair<string, object?>("UserId", "u-template"));
        properties.Should().Contain(new KeyValuePair<string, object?>("AccountId", "a-template"));
        properties.Should().Contain(new KeyValuePair<string, object?>("CorrelationId", "corr-template"));
        properties.Should().Contain(new KeyValuePair<string, object?>("ClientIp", "ip-template"));
        properties.Should().Contain(new KeyValuePair<string, object?>("UserAgent", "agent-template"));
        properties.Should().Contain(new KeyValuePair<string, object?>("XClientVersion", "client-template"));
    }

    private static async Task _LogInsideAuthenticatedRequestAsync(CapturingProvider sink, Action<ILogger> log)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.AddHeadless(options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.Validation.RequireUseHeadless = false;
            options.Validation.RequireMapHeadlessEndpoints = false;
            options.Validation.RequireStatusCodesRewriter = false;
            options.OpenApi.Enabled = false;
        });
        builder.Logging.AddProvider(sink);

        await using var app = builder.Build();

        // Stands in for authentication, so the request has a user and an account.
        app.Use(
            (context, next) =>
            {
                context.User = new ClaimsPrincipal(
                    new ClaimsIdentity(
                        [
                            new Claim(UserClaimTypes.UserId, "u-request"),
                            new Claim(UserClaimTypes.AccountId, "a-request"),
                        ],
                        authenticationType: "Test"
                    )
                );

                return next(context);
            }
        );
        app.MapGet("/log", (ILoggerFactory factory) =>
        {
            log(factory.CreateLogger("Tests.Endpoint"));
            return "ok";
        });
        await app.StartAsync(AbortToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("probe/9.9");
        client.DefaultRequestHeaders.Add(HttpHeaderNames.CorrelationId, "corr-request");
        client.DefaultRequestHeaders.Add(HttpHeaderNames.ClientVersion, "2.3");

        using var response = await client.GetAsync("/log", AbortToken);

        response.EnsureSuccessStatusCode();
    }

    private static Dictionary<string, object> _Enrich(HttpContext context, HeadlessLoggingOptions? options = null)
    {
        var enricher = new RequestLogEnricher(
            new HttpContextAccessor { HttpContext = context },
            options ?? new HeadlessLoggingOptions()
        );
        var collector = new Collector();
        enricher.Enrich(collector);

        return collector.Tags;
    }

    private static DefaultHttpContext _Context(
        string? userId = null,
        string? accountId = null,
        string? correlationId = null,
        string? ip = null,
        Dictionary<string, string>? headers = null,
        ICurrentUser? user = null,
        IWebClientInfoProvider? webClient = null
    )
    {
        if (user is null)
        {
            user = Substitute.For<ICurrentUser>();
            user.UserId.Returns(userId is null ? null : new UserId(userId));
            user.AccountId.Returns(accountId is null ? null : new AccountId(accountId));
        }

        if (webClient is null)
        {
            webClient = Substitute.For<IWebClientInfoProvider>();
            webClient.IpAddress.Returns(ip);
        }

        var requestContext = Substitute.For<IRequestContext>();
        requestContext.User.Returns(user);
        requestContext.CorrelationId.Returns(correlationId);
        requestContext.WebClient.Returns(webClient);

        var services = new ServiceCollection();
        services.AddSingleton(requestContext);

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        foreach (var (name, value) in headers ?? [])
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }

    private sealed class Collector : IEnrichmentTagCollector
    {
        public Dictionary<string, object> Tags { get; } = [with(StringComparer.Ordinal)];

        public void Add(string tagName, object tagValue) => Tags[tagName] = tagValue;
    }

    private sealed class CapturingProvider : ILoggerProvider
    {
        private readonly Lock _lock = new();

        // A list, not a dictionary, so an entry that carries a key twice shows both.
        public List<(string Message, List<KeyValuePair<string, object?>> Properties)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CapturingProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                List<KeyValuePair<string, object?>> properties = state
                    is IEnumerable<KeyValuePair<string, object?>> values
                    ? [.. values]
                    : [];

                lock (owner._lock)
                {
                    owner.Entries.Add((formatter(state, exception), properties));
                }
            }
        }
    }
}
