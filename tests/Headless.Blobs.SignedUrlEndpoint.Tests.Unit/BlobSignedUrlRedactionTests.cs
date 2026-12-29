// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Blobs;
using Headless.Hosting;
using Headless.Logging;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class BlobSignedUrlRedactionTests : TestBase
{
    private const string _Token = "CfDJ8live-token_value";
    private const string _HostingCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";
    private const string _DefaultBaseUrl = "https://api.example.com";

    [Theory]
    [InlineData(_DefaultBaseUrl, "/blobs", "", "/blobs/" + _Token, "/blobs/***")]
    [InlineData(_DefaultBaseUrl, "/blobs/", "", "/BLOBS/" + _Token, "/BLOBS/***")]
    [InlineData(_DefaultBaseUrl, "/blobs", "", "/blobs/" + _Token + "/extra", "/blobs/***")]
    [InlineData("https://example.com/app/", "/files", "", "/app/files/" + _Token, "/app/files/***")]
    [InlineData("https://example.com/app/", "/files", "/app", "/files/" + _Token, "/files/***")]
    [InlineData("https://example.com/my%20app/", "/blobs", "", "/my app/blobs/" + _Token, "/my app/blobs/***")]
    [InlineData("https://example.com/caf%C3%A9/", "/blobs", "", "/café/blobs/" + _Token, "/café/blobs/***")]
    public async Task should_log_the_path_with_the_token_replaced_when_http_logging_sees_a_signed_url(
        string baseUrl,
        string routePrefix,
        string pathBase,
        string path,
        string expectedPath
    )
    {
        await using var provider = _BuildProvider(baseUrl, routePrefix);
        var logContext = _LogContext(pathBase, path, HttpLoggingFields.All);

        await _Interceptor(provider).OnRequestAsync(logContext);

        logContext.IsAnyEnabled(HttpLoggingFields.RequestPath).Should().BeFalse();
        logContext
            .Parameters.Should()
            .Equal(
                new KeyValuePair<string, object?>("PathBase", new PathString(pathBase)),
                new KeyValuePair<string, object?>("Path", new PathString(expectedPath))
            );
        logContext.Parameters.Select(p => p.Value?.ToString()).Should().NotContain(v => v!.Contains(_Token));
    }

    [Theory]
    [InlineData("/blobs")]
    [InlineData("/blobs/")]
    [InlineData("/blobsx/" + _Token)]
    [InlineData("/api/blobs/" + _Token)]
    [InlineData("/app/blobs/" + _Token)]
    public async Task should_leave_http_logging_alone_when_path_is_not_a_signed_url(string path)
    {
        await using var provider = _BuildProvider(_DefaultBaseUrl, "/blobs");
        var logContext = _LogContext(pathBase: "", path, HttpLoggingFields.All);

        await _Interceptor(provider).OnRequestAsync(logContext);

        logContext.LoggingFields.Should().Be(HttpLoggingFields.All);
        logContext.Parameters.Should().BeEmpty();
    }

    [Fact]
    public async Task should_add_no_path_when_http_logging_does_not_log_the_path()
    {
        await using var provider = _BuildProvider(_DefaultBaseUrl, "/blobs");
        var logContext = _LogContext(pathBase: "", "/blobs/" + _Token, HttpLoggingFields.RequestMethod);

        await _Interceptor(provider).OnRequestAsync(logContext);
        await _Interceptor(provider).OnResponseAsync(logContext);

        logContext.LoggingFields.Should().Be(HttpLoggingFields.RequestMethod);
        logContext.Parameters.Should().BeEmpty();
    }

    [Fact]
    public async Task should_replace_the_token_in_every_path_tag_when_the_request_activity_carries_a_signed_url()
    {
        await using var provider = _BuildProvider(_DefaultBaseUrl, "/blobs");
        using var serverActivity = new Activity("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        serverActivity.SetTag("url.path", "/blobs/" + _Token);
        serverActivity.SetTag("http.target", "/blobs/" + _Token + "?download=1");
        serverActivity.SetTag("url.full", _DefaultBaseUrl + "/blobs/" + _Token);
        serverActivity.SetTag("http.request.method", "GET");

        await _RunPipelineAsync(provider, _HttpContext(pathBase: "", "/blobs/" + _Token, serverActivity));

        serverActivity.GetTagItem("url.path").Should().Be("/blobs/***");
        serverActivity.GetTagItem("http.target").Should().Be("/blobs/***");
        serverActivity.GetTagItem("url.full").Should().Be(_DefaultBaseUrl + "/blobs/***");
        serverActivity.GetTagItem("http.request.method").Should().Be("GET");
    }

    [Fact]
    public async Task should_replace_the_token_in_activity_tags_and_hosting_logs_when_base_url_has_encoded_segment()
    {
        using var logs = new RecordingLoggerProvider();
        await using var provider = _BuildProvider("https://example.com/my%20app", "/blobs", logs);
        using var serverActivity = new Activity("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        // ASP.NET Core sets url.path from (PathBase + Path).ToString(), which is percent-encoded, while
        // HttpRequest.Path.Value is decoded ("/my app/blobs/...").
        serverActivity.SetTag("url.path", "/my%20app/blobs/" + _Token);
        serverActivity.SetTag("http.target", "/my%20app/blobs/" + _Token + "?download=1");
        serverActivity.SetTag("url.full", "https://example.com/my%20app/blobs/" + _Token);

        await _RunPipelineAsync(provider, _HttpContext(pathBase: "", "/my app/blobs/" + _Token, serverActivity));

        serverActivity.GetTagItem("url.path").Should().Be("/my app/blobs/***");
        serverActivity.GetTagItem("http.target").Should().Be("/my app/blobs/***");
        serverActivity.GetTagItem("url.full").Should().Be("https://example.com/my app/blobs/***");

        // Direct ILogPathRedactor callers (such as LogPathTags for outgoing url.full) preserve encoded paths without
        // double-escaping '%' into '%25'.
        var redactor = provider.GetRequiredService<BlobSignedUrlPathRedactor>();
        ((ILogPathRedactor)redactor).TryRedact("/my%20app/blobs/" + _Token, out var encodedRedacted).Should().BeTrue();
        encodedRedacted.Should().Be("/my%20app/blobs/***");

        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);

        using (logger.BeginScope(new HostingState(("RequestPath", "/my%20app/blobs/" + _Token))))
        {
            logger.Log(
                LogLevel.Information,
                default,
                new HostingState(("Path", "/my app/blobs/" + _Token)),
                null,
                static (state, _) => "Request starting " + state.Get("Path")
            );
        }

        _Captured(logs)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(("Request starting /my app/blobs/***", "/my app/blobs/***", "/my%20app/blobs/***"));
    }

    [Fact]
    public async Task should_replace_the_token_on_the_current_activity_when_instrumentation_started_a_sibling()
    {
        await using var provider = _BuildProvider("https://example.com/app", "/blobs");
        using var serverActivity = new Activity("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        serverActivity.SetTag("url.path", "/app/blobs/" + _Token);
        using var sibling = new Activity("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        sibling.Start();
        sibling.SetTag("url.path", "/app/blobs/" + _Token);

        await _RunPipelineAsync(provider, _HttpContext(pathBase: "/app", "/blobs/" + _Token, serverActivity));

        serverActivity.GetTagItem("url.path").Should().Be("/app/blobs/***");
        sibling.GetTagItem("url.path").Should().Be("/app/blobs/***");
    }

    [Fact]
    public async Task should_keep_activity_tags_and_call_the_next_middleware_when_path_is_not_a_signed_url()
    {
        await using var provider = _BuildProvider(_DefaultBaseUrl, "/blobs");
        using var serverActivity = new Activity("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        serverActivity.SetTag("url.path", "/api/blobs/" + _Token);

        var reachedNext = await _RunPipelineAsync(
            provider,
            _HttpContext(pathBase: "", "/api/blobs/" + _Token, serverActivity)
        );

        reachedNext.Should().BeTrue();
        serverActivity.GetTagItem("url.path").Should().Be("/api/blobs/" + _Token);
    }

    [Fact]
    public async Task should_skip_tags_when_the_request_has_no_activity()
    {
        await using var provider = _BuildProvider(_DefaultBaseUrl, "/blobs");

        var reachedNext = await _RunPipelineAsync(
            provider,
            _HttpContext(pathBase: "", "/blobs/" + _Token, activity: null)
        );

        reachedNext.Should().BeTrue();
    }

    [Fact]
    public async Task should_register_redaction_hooks_and_decorate_logger_factory_once_when_setup_runs_twice()
    {
        var services = _CreateServices(registerTwice: true);
        await using var provider = services.BuildServiceProvider();

        provider.GetServices<IHttpLoggingInterceptor>().Should().ContainSingle();
        provider.GetServices<IStartupFilter>().Should().ContainSingle();
        services
            .Where(d => d.ServiceType == typeof(ILoggerFactory))
            .Select(d => d.ImplementationFactory?.Method.ReturnType.Name ?? d.ImplementationType?.Name)
            .Should()
            .Equal("LoggerFactory", "RedactingLoggerFactory");
        provider.GetRequiredService<ILoggerFactory>().GetType().Name.Should().Be("RedactingLoggerFactory");
    }

    [Fact]
    public async Task should_warn_at_startup_when_a_logger_factory_registered_later_replaces_the_redacting_one()
    {
        using var logs = new RecordingLoggerProvider();
        var services = _CreateServices();
        services.AddSingleton<ILoggerFactory>(_ => new LoggerFactory([logs]));
        await using var provider = services.BuildServiceProvider();

        await _ValidateAllAsync(provider);

        logs.Entries.Select(static e => e.EventId.Name).Should().Contain("LogRedactionFactoryReplaced");
    }

    [Fact]
    public async Task should_redact_again_when_log_redaction_is_added_after_the_later_logger_factory()
    {
        using var logs = new RecordingLoggerProvider();
        var services = _CreateServices();
        services.AddSingleton<ILoggerFactory>(_ => new LoggerFactory([logs]));
        services.AddHeadlessRedaction();
        await using var provider = services.BuildServiceProvider();

        provider
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger(_HostingCategory)
            .Log(LogLevel.Information, default, new HostingState(("Path", "/blobs/" + _Token)), null, static (_, _) =>
                "line"
            );
        await _ValidateAllAsync(provider);

        _Captured(logs).Should().ContainSingle().Which.Path.Should().Be("/blobs/***");
        logs.Entries.Select(static e => e.EventId.Name).Should().NotContain("LogRedactionFactoryReplaced");
    }

    [Theory]
    [InlineData("/blobs/" + _Token, "/blobs/***")]
    [InlineData("/BLOBS/" + _Token, "/BLOBS/***")]
    public void should_rewrite_the_path_in_the_hosting_scope_and_request_lines(string path, string expectedPath)
    {
        using var logs = new RecordingLoggerProvider();
        using var provider = _BuildProvider(_DefaultBaseUrl, "/blobs", logs);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);

        using (logger.BeginScope(new HostingState(("RequestPath", path), ("RequestId", "0HN"))))
        {
            logger.Log(
                LogLevel.Information,
                default,
                new HostingState(("PathBase", ""), ("Path", path), ("{OriginalFormat}", "Request starting {Path}")),
                null,
                static (state, _) => "Request starting " + state.Get("Path")
            );
        }

        _Captured(logs)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(("Request starting " + expectedPath, expectedPath, expectedPath));
    }

    [Fact]
    public void should_leave_other_categories_and_other_paths_untouched()
    {
        using var logs = new RecordingLoggerProvider();
        using var provider = _BuildProvider(_DefaultBaseUrl, "/blobs", logs);
        var factory = provider.GetRequiredService<ILoggerFactory>();

        factory
            .CreateLogger(_HostingCategory)
            .Log(LogLevel.Information, default, new HostingState(("Path", "/orders/7")), null, static (_, _) => "line");
        factory
            .CreateLogger("App.Orders")
            .Log(LogLevel.Information, default, new HostingState(("Path", "/blobs/" + _Token)), null, static (_, _) =>
                "x"
            );

        _Captured(logs).Should().Equal(("line", "/orders/7", null), ("x", "/blobs/" + _Token, null));
    }

    private static ServiceCollection _CreateServices(
        string baseUrl = _DefaultBaseUrl,
        string? routePrefix = null,
        ILoggerProvider? loggerProvider = null,
        bool registerTwice = false
    )
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (loggerProvider is not null)
            {
                logging.AddProvider(loggerProvider);
            }
        });
        services.AddHeadlessBlobs(setup =>
        {
            setup.RegisterDefaultProvider(s => s.AddSingleton(Substitute.For<IBlobStorage>()));

            void Configure(BlobSignedUrlOptions options)
            {
                options.BaseUrl = new Uri(baseUrl);

                if (routePrefix is not null)
                {
                    options.RoutePrefix = routePrefix;
                }
            }

            setup.UseSignedUrlEndpoint(Configure);

            if (registerTwice)
            {
                setup.UseSignedUrlEndpoint(Configure);
            }
        });

        return services;
    }

    private static ServiceProvider _BuildProvider(
        string baseUrl,
        string routePrefix,
        ILoggerProvider? loggerProvider = null
    ) => _CreateServices(baseUrl, routePrefix, loggerProvider).BuildServiceProvider();

    private static async Task _ValidateAllAsync(IServiceProvider provider)
    {
        foreach (var validator in provider.GetServices<IHeadlessStartupValidator>())
        {
            await validator.ValidateAsync(AbortToken);
        }
    }

    private static IHttpLoggingInterceptor _Interceptor(IServiceProvider provider) =>
        provider.GetServices<IHttpLoggingInterceptor>().Should().ContainSingle().Subject;

    private static HttpLoggingInterceptorContext _LogContext(string pathBase, string path, HttpLoggingFields fields) =>
        new() { HttpContext = _HttpContext(pathBase, path, activity: null), LoggingFields = fields };

    private static DefaultHttpContext _HttpContext(string pathBase, string path, Activity? activity)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.PathBase = new PathString(pathBase);
        context.Request.Path = new PathString(path);

        if (activity is not null)
        {
            context.Features.Set<IHttpActivityFeature>(new ActivityFeature(activity));
        }

        return context;
    }

    /// <summary>Builds the pipeline the registered startup filter produces and sends one request through it.</summary>
    private static async Task<bool> _RunPipelineAsync(IServiceProvider provider, HttpContext context)
    {
        var filter = provider.GetServices<IStartupFilter>().Should().ContainSingle().Subject;
        var reachedNext = false;
        var app = new ApplicationBuilder(provider);

        filter.Configure(builder =>
            builder.Run(_ =>
            {
                reachedNext = true;

                return Task.CompletedTask;
            })
        )(app);

        await app.Build()(context);

        return reachedNext;
    }

    private sealed class ActivityFeature(Activity activity) : IHttpActivityFeature
    {
        public Activity Activity { get; set; } = activity;
    }

    /// <summary>A structured log state shaped like ASP.NET Core's hosting scope and request lines.</summary>
    private sealed class HostingState(params (string Key, object? Value)[] values)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => values.Length;

        public KeyValuePair<string, object?> this[int index] => new(values[index].Key, values[index].Value);

        public object? Get(string key) => values.First(v => string.Equals(v.Key, key, StringComparison.Ordinal)).Value;

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            for (var i = 0; i < values.Length; i++)
            {
                yield return this[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Each entry's message, its state's Path value, and the RequestPath of the scope around it.</summary>
    private static List<(string Message, string? Path, string? ScopePath)> _Captured(RecordingLoggerProvider logs) =>
        [.. logs.Entries.Select(static e => (e.Message, e["Path"] as string, e.Scope("RequestPath") as string))];
}
