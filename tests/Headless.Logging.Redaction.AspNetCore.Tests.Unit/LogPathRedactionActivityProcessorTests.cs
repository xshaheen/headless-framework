// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Headless.Logging;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Tests;

public sealed class LogPathRedactionActivityProcessorTests : TestBase
{
    private const string _SourceName = "Tests.LogPathRedaction";

    [Theory]
    [InlineData("url.full", "https://cdn.example.com/blobs/abc123?sig=1", "https://cdn.example.com/blobs/***")]
    [InlineData("http.target", "/blobs/abc123?x=1#f", "/blobs/***")]
    [InlineData("url.path", "/blobs/abc123", "/blobs/***")]
    public void should_replace_a_declared_path_in_every_path_tag_and_drop_its_query(
        string tag,
        string value,
        string expected
    )
    {
        // when
        var span = _Record(tag, value, new PrefixRedactor("/blobs"));

        // then
        span.GetTagItem(tag).Should().Be(expected);
    }

    [Theory]
    [InlineData("url.full", "https://cdn.example.com/files/abc123?sig=1")]
    [InlineData("url.path", "/files/abc123")]
    [InlineData("url.full", "not a url")]
    public void should_leave_a_path_no_redactor_declares_unchanged(string tag, string value)
    {
        // when
        var span = _Record(tag, value, new PrefixRedactor("/blobs"));

        // then
        span.GetTagItem(tag).Should().Be(value);
    }

    [Fact]
    public void should_leave_tags_unchanged_when_no_redactor_is_registered()
    {
        // when
        var span = _Record("url.path", "/blobs/abc123", redactor: null);

        // then
        span.GetTagItem("url.path").Should().Be("/blobs/abc123");
    }

    [Theory]
    [InlineData("api_key=sk_live_1&page=2&empty=", "api_key=Redacted&page=Redacted&empty=")]
    [InlineData("?api_key=sk_live_1", "?api_key=Redacted")]
    [InlineData("sk_live_1", "Redacted")]
    [InlineData("empty=", "empty=")]
    public void should_replace_every_query_value_without_a_registered_redactor(string value, string expected)
    {
        // when
        var span = _Record("url.query", value, redactor: null);

        // then
        span.GetTagItem("url.query").Should().Be(expected);
    }

    [Fact]
    public void should_register_each_request_hook_once_when_setup_runs_twice()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddHeadlessRequestLogRedaction();
        services.AddHeadlessRequestLogRedaction();

        // then
        services.Count(d => d.ServiceType == typeof(IStartupFilter)).Should().Be(1);
        services.Count(d => d.ServiceType == typeof(IHttpLoggingInterceptor)).Should().Be(1);
    }

    [Theory]
    [InlineData("", "url.path", "/blobs/abc123", "/blobs/***")]
    [InlineData("", "http.target", "/blobs/abc123?sig=1#f", "/blobs/***")]
    [InlineData("", "url.full", "https://cdn.example.com/blobs/abc123?sig=1#f", "https://cdn.example.com/blobs/***")]
    [InlineData("/app", "http.target", "/app/blobs/abc123?sig=1", "/app/blobs/***")]
    [InlineData(
        "/app",
        "url.full",
        "https://cdn.example.com/app/blobs/abc123?sig=1",
        "https://cdn.example.com/app/blobs/***"
    )]
    [InlineData(
        "",
        "url.full",
        "https://public.example.com/api/blobs/abc123?sig=1",
        "https://public.example.com/api/blobs/***"
    )]
    [InlineData("", "url.full", "https://cdn.example.com/other?next=/blobs/abc123", "https://cdn.example.com/other")]
    public async Task should_replace_a_declared_path_and_drop_query_and_fragment_on_the_request_span(
        string pathBase,
        string tag,
        string value,
        string expected
    )
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton<ILogPathRedactor>(new PrefixRedactor("/blobs"));
        services.AddHeadlessRequestLogRedaction();
        await using var provider = services.BuildServiceProvider();

        using var activity = new Activity("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        activity.SetTag(tag, value);

        var context = new DefaultHttpContext
        {
            RequestServices = provider,
            Request = { PathBase = pathBase, Path = "/blobs/abc123" },
        };
        context.Features.Set<IHttpActivityFeature>(new ActivityFeature(activity));

        var app = new ApplicationBuilder(provider);
        var pipeline = provider.GetRequiredService<IStartupFilter>().Configure(_ => { });
        pipeline(app);

        // when
        await app.Build()(context);

        // then
        activity.GetTagItem(tag).Should().Be(expected);
    }

    [Theory]
    [InlineData("http.target", "/files/abc123?sig=1")]
    [InlineData("url.full", "https://cdn.example.com/files/abc123?sig=1")]
    public async Task should_leave_non_matching_path_tags_unchanged_on_the_request_span(string tag, string value)
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton<ILogPathRedactor>(new PrefixRedactor("/blobs"));
        services.AddHeadlessRequestLogRedaction();
        await using var provider = services.BuildServiceProvider();

        using var activity = new Activity("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        activity.SetTag(tag, value);

        var context = new DefaultHttpContext { RequestServices = provider, Request = { Path = "/blobs/abc123" } };
        context.Features.Set<IHttpActivityFeature>(new ActivityFeature(activity));

        var app = new ApplicationBuilder(provider);
        var pipeline = provider.GetRequiredService<IStartupFilter>().Configure(_ => { });
        pipeline(app);

        // when
        await app.Build()(context);

        // then
        activity.GetTagItem(tag).Should().Be(value);
    }

    private sealed class ActivityFeature(Activity activity) : IHttpActivityFeature
    {
        public Activity Activity { get; set; } = activity;
    }

    private static Activity _Record(string tag, string value, ILogPathRedactor? redactor)
    {
        var spans = new List<Activity>();

        using (
            var provider = Sdk.CreateTracerProviderBuilder()
                .ConfigureServices(services =>
                {
                    if (redactor is not null)
                    {
                        services.AddSingleton(redactor);
                    }
                })
                .AddSource(_SourceName)
                .AddHeadlessLogPathRedaction()
                .AddInMemoryExporter(spans)
                .Build()
        )
        using (var source = new ActivitySource(_SourceName))
        using (var activity = source.StartActivity("request", ActivityKind.Client))
        {
            activity!.SetTag(tag, value);
        }

        return spans.Should().ContainSingle().Subject;
    }

    private sealed class PrefixRedactor(string prefix) : ILogPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            redacted = path.StartsWith(prefix + "/", StringComparison.Ordinal) ? prefix + "/***" : null;

            return redacted is not null;
        }
    }
}
