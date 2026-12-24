// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Cloudflare;
using Headless.Http;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.Enrichment;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Tests;

public sealed class CloudflareTelemetryTests : TestBase
{
    [Fact]
    public void should_copy_the_cloudflare_tags_from_the_parent_span_to_spans_started_under_it()
    {
        // A source of its own, so spans other tests start never reach this provider.
        using var source = new ActivitySource($"Tests.Cloudflare.{Guid.NewGuid():N}");
        using var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(source.Name)
            .AddCloudflareInstrumentation()
            .Build();

        using var request = source.StartActivity("request");
        request!.SetTag(CloudflareTelemetry.RayIdTag, "8f1a2b3c4d5e6f70");
        request.SetTag(CloudflareTelemetry.ColoTag, "CDG");
        using var query = source.StartActivity("query");
        using var nested = source.StartActivity("nested");

        query!.GetTagItem(CloudflareTelemetry.RayIdTag).Should().Be("8f1a2b3c4d5e6f70");
        query.GetTagItem(CloudflareTelemetry.ColoTag).Should().Be("CDG");
        nested!.GetTagItem(CloudflareTelemetry.RayIdTag).Should().Be("8f1a2b3c4d5e6f70");
    }

    [Fact]
    public void should_leave_a_root_span_and_a_child_of_an_untagged_parent_untouched()
    {
        using var processor = new CloudflareActivityProcessor();
        using var root = new Activity("root");
        root.Start();
        using var child = new Activity("child");
        child.Start();

        processor.OnStart(root);
        processor.OnStart(child);

        root.TagObjects.Should().BeEmpty();
        child.TagObjects.Should().BeEmpty();
    }

    [Fact]
    public void should_keep_a_tag_the_child_span_already_has()
    {
        using var processor = new CloudflareActivityProcessor();
        using var parent = new Activity("parent");
        parent.Start();
        parent.SetTag(CloudflareTelemetry.RayIdTag, "parent-ray");
        using var child = new Activity("child");
        child.Start();
        child.SetTag(CloudflareTelemetry.RayIdTag, "child-ray");

        processor.OnStart(child);

        child.GetTagItem(CloudflareTelemetry.RayIdTag).Should().Be("child-ray");
    }

    [Fact]
    public void should_enrich_entries_of_a_verified_request_with_sanitized_ray_and_data_center()
    {
        var tags = _Enrich(_Verified(rayId: "8f1a2b3c\r\nforged=1", colo: "CDG"));

        tags.Should().ContainKey(CloudflareLogEnricher.CfRay);
        ((string)tags[CloudflareLogEnricher.CfRay]).Should().NotContain("\r").And.NotContain("\n");
        tags[CloudflareLogEnricher.CfColo].Should().Be("CDG");
        tags.Should().NotContainKey(CloudflareLogEnricher.CorrelationId);
    }

    [Fact]
    public void should_add_nothing_outside_a_request_for_an_unverified_one_or_when_turned_off()
    {
        _Enrich(context: null).Should().BeEmpty();
        _Enrich(_WithFeature(CloudflareRequestFeature.Unverified)).Should().BeEmpty();
        _Enrich(new DefaultHttpContext()).Should().BeEmpty();
        _Enrich(_Verified("8f1a2b3c4d5e6f70", "CDG"), new CloudflareProxyOptions { EnableLogEnrichment = false })
            .Should()
            .BeEmpty();
        _Enrich(_Verified(rayId: null, colo: null)).Should().BeEmpty();
    }

    [Fact]
    public void should_log_the_ray_id_as_the_correlation_id_only_when_opted_in_and_the_request_has_none()
    {
        var optedIn = new CloudflareProxyOptions { UseRayIdAsCorrelationId = true };
        var withHeader = _Verified("8f1a2b3c4d5e6f70", "CDG");
        withHeader.Request.Headers[HttpHeaderNames.CorrelationId] = "from-client";

        _Enrich(_Verified("8f1a2b3c4d5e6f70", "CDG"), optedIn)[CloudflareLogEnricher.CorrelationId]
            .Should()
            .Be("8f1a2b3c4d5e6f70");
        _Enrich(withHeader, optedIn).Should().NotContainKey(CloudflareLogEnricher.CorrelationId);
        _Enrich(_Verified("8f1a2b3c4d5e6f70", "CDG")).Should().NotContainKey(CloudflareLogEnricher.CorrelationId);
    }

    private static Dictionary<string, object> _Enrich(HttpContext? context, CloudflareProxyOptions? options = null)
    {
        var enricher = new CloudflareLogEnricher(
            new HttpContextAccessor { HttpContext = context },
            Options.Create(options ?? new CloudflareProxyOptions())
        );
        var collector = new Collector();
        enricher.Enrich(collector);

        return collector.Tags;
    }

    private static DefaultHttpContext _Verified(string? rayId, string? colo) =>
        _WithFeature(
            new CloudflareRequestFeature
            {
                IsFromCloudflare = true,
                RayId = rayId,
                Colo = colo,
            }
        );

    private static DefaultHttpContext _WithFeature(ICloudflareRequestFeature feature)
    {
        var context = new DefaultHttpContext();
        context.Features.Set(feature);

        return context;
    }

    private sealed class Collector : IEnrichmentTagCollector
    {
        public Dictionary<string, object> Tags { get; } = [with(StringComparer.Ordinal)];

        public void Add(string tagName, object tagValue) => Tags[tagName] = tagValue;
    }
}
