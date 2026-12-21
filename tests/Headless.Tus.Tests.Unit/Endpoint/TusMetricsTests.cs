// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using System.Net;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace Tests.Endpoint;

/// <summary>
/// What the <c>Headless.Tus</c> meter records for requests to a mapped endpoint. Each host has its own meter factory,
/// and the capture listens to that factory only, so the tests in parallel never count into each other.
/// </summary>
public sealed class TusMetricsTests : TestBase
{
    private const string _VideosRoute = "/videos";

    private static TusMeterCapture _Capture(TusEndpointTestHost host)
    {
        return new TusMeterCapture(host.Services.GetRequiredService<IMeterFactory>());
    }

    [Fact]
    public async Task should_count_a_created_and_finished_upload_and_its_bytes_on_the_default_endpoint()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);
        using var capture = _Capture(host);
        var content = Faker.Random.Bytes(300);

        // when - one write of 100 bytes, then the remaining 200
        var location = await host.CreateUploadAsync(content.Length);
        (await host.PatchAsync(location, content[..100], offset: 0)).Dispose();
        (await host.PatchAsync(location, content[100..], offset: 100)).Dispose();

        // then
        var created = capture.Of(TusMetrics.UploadsCreatedName).Should().ContainSingle().Subject;
        created.Tag(TusMetrics.TagEndpoint).Should().Be(TusMetrics.DefaultEndpointTag);

        var finished = capture.Of(TusMetrics.UploadsFinishedName).Should().ContainSingle().Subject;
        finished.Tag(TusMetrics.TagEndpoint).Should().Be(TusMetrics.DefaultEndpointTag);

        capture.Of(TusMetrics.BytesReceivedName).Select(static m => m.Value).Should().Equal(100, 200);
    }

    [Fact]
    public async Task should_tag_each_measurement_with_the_name_the_endpoint_was_declared_with()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(
            new TusEndpointTestHostSetup
            {
                ConfigureTus = static (tus, store) =>
                    tus.UseStore(store)
                        .AddUploadEndpoint("videos", static options =>
                            options.MaxSize = TusEndpointTestHost.DefaultMaxSize
                        ),
                Map = static endpoints => endpoints.MapHeadlessTus(_VideosRoute, "videos"),
            },
            AbortToken
        );
        using var capture = _Capture(host);

        // when
        var location = await host.CreateUploadAsync(10, route: _VideosRoute);
        (await host.PatchAsync(location, Faker.Random.Bytes(10), offset: 0)).Dispose();

        // then
        capture.Of(TusMetrics.UploadsFinishedName).Should().ContainSingle();
        capture
            .All.Where(static m => m.Tags.ContainsKey(TusMetrics.TagEndpoint))
            .Should()
            .OnlyContain(static m => Equals(m.Tag(TusMetrics.TagEndpoint), "videos"));
    }

    [Fact]
    public async Task should_count_a_refused_create_without_counting_an_upload()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(
            new TusEndpointTestHostSetup
            {
                ConfigureTus = static (tus, store) =>
                    tus.UseStore(store)
                        .AddUploadEndpoint(static options =>
                        {
                            options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                            options.RequiredMetadata.Add("filename");
                        }),
            },
            AbortToken
        );
        using var capture = _Capture(host);

        // when - the creating request carries no file name
        using var response = await host.CreateAsync(10);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        capture.Of(TusMetrics.UploadsCreatedName).Should().BeEmpty();
        var refused = capture.Of(TusMetrics.UploadsRefusedName).Should().ContainSingle().Subject;
        refused.Tag(TusMetrics.TagStage).Should().Be(TusMetrics.StageCreate);
        refused.Tag(TusMetrics.TagEndpoint).Should().Be(TusMetrics.DefaultEndpointTag);
    }

    [Fact]
    public async Task should_count_a_creating_request_that_declares_more_than_the_maximum_size()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);
        using var capture = _Capture(host);

        // when
        using var response = await host.CreateAsync(TusEndpointTestHost.DefaultMaxSize + 1);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        capture.Of(TusMetrics.UploadsCreatedName).Should().BeEmpty();
        capture
            .Of(TusMetrics.UploadsRefusedName)
            .Should()
            .ContainSingle()
            .Which.Tag(TusMetrics.TagStage)
            .Should()
            .Be(TusMetrics.StageCreate);
    }

    [Fact]
    public async Task should_count_a_refused_write_when_the_first_bytes_are_not_an_allowed_format()
    {
        // given - the endpoint takes PNG images only
        await using var host = await TusEndpointTestHost.StartAsync(
            new TusEndpointTestHostSetup
            {
                ConfigureTus = static (tus, store) =>
                    tus.UseStore(store)
                        .AddUploadEndpoint(static options =>
                        {
                            options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                            options.AllowedContentTypes.Add("image/png");
                        }),
            },
            AbortToken
        );
        using var capture = _Capture(host);
        var location = await host.CreateUploadAsync(1024, _Metadata("cat.png", "image/png"));

        // when - the bytes are not a PNG
        using var response = await host.PatchAsync(location, new byte[1024], offset: 0);

        // then - the write is refused, and the endpoint removes the upload whose content it refused
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        capture
            .Of(TusMetrics.UploadsRefusedName)
            .Should()
            .ContainSingle()
            .Which.Tag(TusMetrics.TagStage)
            .Should()
            .Be(TusMetrics.StageWrite);
        capture
            .Of(TusMetrics.UploadsRemovedName)
            .Should()
            .ContainSingle()
            .Which.Tag(TusMetrics.TagReason)
            .Should()
            .Be("refused");
        capture.Of(TusMetrics.BytesReceivedName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_count_an_upload_its_client_deleted()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);
        using var capture = _Capture(host);
        var location = await host.CreateUploadAsync(10);

        // when
        using var response = await host.DeleteAsync(location);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        capture
            .Of(TusMetrics.UploadsRemovedName)
            .Should()
            .ContainSingle()
            .Which.Tag(TusMetrics.TagReason)
            .Should()
            .Be("client_deleted");
    }

    [Fact]
    public async Task should_time_each_request_with_its_method_and_status_code()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);
        using var capture = _Capture(host);

        // when
        var location = await host.CreateUploadAsync(10);
        (await host.HeadAsync(location)).Dispose();

        // then - the duration is recorded after the response is sent, so the client can read it first
        await Eventually.UntilAsync(
            () => capture.Of(TusMetrics.RequestDurationName).Count >= 2,
            cancellationToken: AbortToken
        );
        var durations = capture.Of(TusMetrics.RequestDurationName);
        durations
            .Should()
            .Contain(m => Equals(m.Tag(TusMetrics.TagMethod), "POST") && Equals(m.Tag(TusMetrics.TagStatusCode), 201));
        durations
            .Should()
            .Contain(m => Equals(m.Tag(TusMetrics.TagMethod), "HEAD") && Equals(m.Tag(TusMetrics.TagStatusCode), 200));
        durations.Should().OnlyContain(static m => m.Value >= 0);
    }

    [Fact]
    public async Task should_never_tag_a_measurement_with_a_file_id_owner_or_metadata()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(setup: null, AbortToken);
        using var capture = _Capture(host);

        // when
        var location = await host.CreateUploadAsync(10, _Metadata("secret-report.pdf", "application/pdf"));
        (await host.PatchAsync(location, Faker.Random.Bytes(10), offset: 0)).Dispose();
        var fileId = TusEndpointTestHost.FileIdOf(location);

        // then
        await Eventually.UntilAsync(
            () => capture.Of(TusMetrics.RequestDurationName).Count >= 2,
            cancellationToken: AbortToken
        );
        var values = capture.All.SelectMany(static m => m.Tags.Values).Select(static v => v?.ToString()).ToList();
        values.Should().NotContain(fileId);
        values.Should().NotContain(TusEndpointTestHost.DefaultUser);
        values.Should().NotContain(v => v != null && v.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public void should_subscribe_the_tus_meter_when_adding_tus_instrumentation()
    {
        // given
        var builder = new RecordingMeterProviderBuilder();

        // when
        var result = builder.AddTusInstrumentation();

        // then
        result.Should().BeSameAs(builder);
        builder.Meters.Should().Equal(TusDiagnostics.MeterName);
        TusDiagnostics.MeterName.Should().Be("Headless.Tus");
    }

    private sealed class RecordingMeterProviderBuilder : MeterProviderBuilder
    {
        public List<string> Meters { get; } = [];

        public override MeterProviderBuilder AddInstrumentation<TInstrumentation>(
            Func<TInstrumentation> instrumentationFactory
        ) => this;

        public override MeterProviderBuilder AddMeter(params string[] names)
        {
            Meters.AddRange(names);

            return this;
        }
    }

    private static string _Metadata(string fileName, string fileType)
    {
        return $"filename {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(fileName))},"
            + $"filetype {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(fileType))}";
    }
}
