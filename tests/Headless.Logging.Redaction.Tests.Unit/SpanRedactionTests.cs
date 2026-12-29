// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Headless.Logging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Trace;

namespace Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PropagatorStaticsCollection
{
    public const string Name = "Propagator statics";
}

// A worker host with no ASP.NET Core reference. Building its tracer installs the baggage filter on the process-wide
// propagators, which each test saves and restores. Classified keys cannot be cleared, so each test uses its own.
[Collection(PropagatorStaticsCollection.Name)]
public sealed class SpanRedactionTests : TestBase
{
    private const string _SourceName = "Tests.WorkerSpans";

    private readonly DistributedContextPropagator _runtime = DistributedContextPropagator.Current;

    // Saved before the test builds a tracer, and after the SDK's static constructor, which would replace a no-op.
    private readonly TextMapPropagator _textMap = _RunSdkStaticConstructor();
    private readonly string _key = "user.email." + Guid.NewGuid().ToString("N");

    protected override ValueTask DisposeAsyncCore()
    {
        DistributedContextPropagator.Current = _runtime;
        Sdk.SetDefaultTextMapPropagator(_textMap);

        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_redact_classified_tags_and_text_on_a_worker_span()
    {
        // given
        var spans = new SpanCollector();
        using var host = _BuildWorker(spans);
        await host.StartAsync(AbortToken);
        using var source = new ActivitySource(_SourceName);

        // when
        using (var activity = source.StartActivity("job"))
        {
            activity!.SetTag(_key, "jane@example.test");
            activity.SetTag("exception.message", "no account for 29001011234567");
            activity.SetStatus(ActivityStatusCode.Error, "no account for 29001011234567");
        }

        // then
        var span = spans.Ended.Should().ContainSingle().Subject;
        span.GetTagItem(_key).Should().Be("");
        span.GetTagItem("exception.message").Should().Be("no account for ***");
        span.StatusDescription.Should().Be("no account for ***");
    }

    [Fact]
    public async Task should_redact_a_declared_path_and_query_values_on_a_worker_client_span()
    {
        // given
        var spans = new SpanCollector();
        using var host = _BuildWorker(spans);
        await host.StartAsync(AbortToken);
        using var source = new ActivitySource(_SourceName);

        // when
        using (var activity = source.StartActivity("call", ActivityKind.Client))
        {
            activity!.SetTag("url.full", "https://files.example.test/blobs/token-1?sig=abc");
            activity.SetTag("url.query", "api_key=abc&page=2");
        }

        // then
        var span = spans.Ended.Should().ContainSingle().Subject;
        span.GetTagItem("url.full").Should().Be("https://files.example.test/blobs/***");
        span.GetTagItem("url.query").Should().Be("api_key=Redacted&page=Redacted");
    }

    [Fact]
    public async Task should_keep_classified_baggage_out_of_a_workers_outgoing_calls_and_messages()
    {
        // given
        using var host = _BuildWorker(new SpanCollector());
        await host.StartAsync(AbortToken);
        using var activity = new Activity("outgoing").SetIdFormat(ActivityIdFormat.W3C);
        activity.AddBaggage("leak.marker", "m-1").AddBaggage(_key, "jane@example.test").Start();
        var httpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var messageHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // when
        DistributedContextPropagator.Current.Inject(activity, httpHeaders, static (carrier, name, value) =>
            ((Dictionary<string, string>)carrier!)[name] = value
        );
        Propagators.DefaultTextMapPropagator.Inject(
            new PropagationContext(
                activity.Context,
                Baggage.Create().SetBaggage("leak.marker", "m-1").SetBaggage(_key, "jane@example.test")
            ),
            messageHeaders,
            static (carrier, name, value) => carrier[name] = value
        );

        // then
        httpHeaders["baggage"].Should().Contain("m-1").And.NotContain("jane");
        messageHeaders["baggage"].Should().Be("leak.marker=m-1");
    }

    [Fact]
    public void should_not_reference_aspnetcore()
    {
        // when: the host's resolved closure, which includes a shared framework a project reference brings in
        var assemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(Path.GetFileName);

        // then
        assemblies.Should().NotContain(x => x!.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal));
    }

    private IHost _BuildWorker(SpanCollector spans)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHeadlessRedaction(setup =>
            setup.ClassifyProperty(_key, HeadlessDataClassifications.Private).MaskText(@"\b\d{14}\b")
        );
        builder.Services.AddSingleton<ILogPathRedactor, BlobPathRedactor>();
        builder
            .Services.AddOpenTelemetry()
            .WithTracing(tracing =>
                tracing
                    .AddSource(_SourceName)
                    .AddHeadlessLogPathRedaction()
                    .AddHeadlessTextRedaction()
                    .AddProcessor(spans)
            );

        return builder.Build();
    }

    private static TextMapPropagator _RunSdkStaticConstructor()
    {
        RuntimeHelpers.RunClassConstructor(typeof(Sdk).TypeHandle);

        return Propagators.DefaultTextMapPropagator;
    }

    private sealed class SpanCollector : BaseProcessor<Activity>
    {
        public List<Activity> Ended { get; } = [];

        public override void OnEnd(Activity data) => Ended.Add(data);
    }

    private sealed class BlobPathRedactor : ILogPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            redacted = path.StartsWith("/blobs/", StringComparison.Ordinal) ? "/blobs/***" : null;

            return redacted is not null;
        }
    }
}
