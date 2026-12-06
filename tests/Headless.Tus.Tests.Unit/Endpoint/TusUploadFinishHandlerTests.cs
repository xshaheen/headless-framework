// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Endpoint;

/// <summary>
/// What an application's <see cref="ITusUploadFinishHandler"/> gets in the request that stores an upload's last byte,
/// what it can hand the client, and what the request does when it fails.
/// </summary>
public sealed class TusUploadFinishHandlerTests : TestBase
{
    private const string _PngMetadata = "filename Y2F0LnBuZw==,filetype aW1hZ2UvcG5n";
    private const string _RecordHeader = "X-Record-Id";

    private static TusEndpointTestHostSetup _Setup(FinishLog log, bool secondHandler = false)
    {
        return new TusEndpointTestHostSetup
        {
            RegisterCurrentTenant = true,
            ConfigureServices = services => services.AddSingleton(log),
            ConfigureTus = (tus, store) =>
            {
                var endpoint = tus.UseStore(store)
                    .AddUploadEndpoint(static options =>
                    {
                        options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                        options.AllowEmptyUploads = true;
                    })
                    .OnFinishWith<RecordingFinishHandler>();

                if (secondHandler)
                {
                    endpoint.OnFinishWith<SecondFinishHandler>();
                }
            },
        };
    }

    [Fact]
    public async Task should_call_the_handler_once_when_the_last_write_finishes_the_upload()
    {
        // given - alice's upload of 300 bytes in the acme tenant
        var log = new FinishLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        host.Tenant = "acme";
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length, _PngMetadata);

        // when - a first write that does not finish it, then the one that does
        using var first = await host.PatchAsync(location, content[..100], offset: 0);
        log.Calls.Should().BeEmpty();
        using var last = await host.PatchAsync(location, content[100..], offset: 100);

        // then - the handler saw the finished upload, its content, and the upload's tenant
        last.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var call = log.Calls.Should().ContainSingle().Which;
        call.FileId.Should().Be(TusEndpointTestHost.FileIdOf(location));
        call.Length.Should().Be(300);
        call.FileName.Should().Be("cat.png");
        call.OwnerKey.Should().Be(TusEndpointTestHost.DefaultUser);
        call.TenantId.Should().Be("acme");
        call.AmbientTenant.Should().Be("acme");
        call.Content.Should().Equal(content);
    }

    [Fact]
    public async Task should_send_the_header_the_handler_adds_with_the_finishing_response()
    {
        // given
        var log = new FinishLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        var location = await host.CreateUploadAsync(10);

        // when
        using var response = await host.PatchAsync(location, Faker.Random.Bytes(10), offset: 0);

        // then - tusdotnet's own headers are there beside it
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        response.Headers.GetValues(_RecordHeader).Should().Equal($"record-{TusEndpointTestHost.FileIdOf(location)}");
        response.Headers.GetValues("Upload-Offset").Should().Equal("10");
    }

    [Fact]
    public async Task should_call_the_handler_when_the_creating_request_carries_every_byte()
    {
        // given
        var log = new FinishLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        var content = Faker.Random.Bytes(10);

        // when
        using var response = await host.CreateAsync(
            content.Length,
            configure: request =>
            {
                request.Content = new ByteArrayContent(content);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
            }
        );

        // then - the client gets the header with the 201 that created the upload
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var fileId = TusEndpointTestHost.FileIdOf(response.Headers.Location!.ToString());
        log.Calls.Should().ContainSingle().Which.FileId.Should().Be(fileId);
        response.Headers.GetValues(_RecordHeader).Should().Equal($"record-{fileId}");
    }

    [Fact]
    public async Task should_call_the_handler_for_an_empty_upload_when_it_is_created()
    {
        // given
        var log = new FinishLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);

        // when
        var location = await host.CreateUploadAsync(0);

        // then
        var call = log.Calls.Should().ContainSingle().Which;
        call.FileId.Should().Be(TusEndpointTestHost.FileIdOf(location));
        call.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_answer_500_keep_the_upload_finished_and_skip_later_handlers_when_a_handler_throws()
    {
        // given - the first handler cannot record the upload
        var log = new FinishLog { Failure = new InvalidOperationException("database is down") };
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log, secondHandler: true), AbortToken);
        var location = await host.CreateUploadAsync(10);

        // when
        using var response = await host.PatchAsync(location, Faker.Random.Bytes(10), offset: 0);

        // then - the bytes are stored, so the client's retry finds the upload complete and the handler does not run
        // again; the application's own claim through ITusUploads still finds it
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Headers.GetValues("Tus-Resumable").Should().Equal("1.0.0");
        response.Headers.Contains(_RecordHeader).Should().BeFalse();
        log.Calls.Should().ContainSingle();
        log.SecondHandlerCalled.Should().BeFalse();

        using var head = await host.HeadAsync(location);
        head.Headers.GetValues("Upload-Offset").Should().Equal("10");

        var found = await host
            .Services.GetRequiredService<ITusUploads>()
            .FindUncheckedAsync(TusEndpointTestHost.FileIdOf(location), AbortToken);
        found.Should().NotBeNull();
    }

    [Fact]
    public async Task should_run_every_handler_in_declaration_order()
    {
        // given
        var log = new FinishLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log, secondHandler: true), AbortToken);
        var location = await host.CreateUploadAsync(10);

        // when
        using var response = await host.PatchAsync(location, Faker.Random.Bytes(10), offset: 0);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        log.Order.Should().Equal(nameof(RecordingFinishHandler), nameof(SecondFinishHandler));
    }

    private sealed record FinishCall(
        string FileId,
        long Length,
        string? FileName,
        string OwnerKey,
        string? TenantId,
        string? AmbientTenant,
        byte[] Content
    );

    private sealed class FinishLog
    {
        private readonly ConcurrentQueue<FinishCall> _calls = new();
        private readonly ConcurrentQueue<string> _order = new();

        public IReadOnlyList<FinishCall> Calls => [.. _calls];

        public IReadOnlyList<string> Order => [.. _order];

        public Exception? Failure { get; init; }

        public bool SecondHandlerCalled => _order.Contains(nameof(SecondFinishHandler));

        public void Add(FinishCall call)
        {
            _calls.Enqueue(call);
            _order.Enqueue(nameof(RecordingFinishHandler));
        }

        public void AddSecond()
        {
            _order.Enqueue(nameof(SecondFinishHandler));
        }
    }

    private sealed class RecordingFinishHandler(FinishLog log, IServiceProvider services) : ITusUploadFinishHandler
    {
        public async ValueTask OnFinishedAsync(TusFinishedUpload finished, CancellationToken cancellationToken)
        {
            var upload = finished.Upload;
            var content = new MemoryStream();

            await using (var stream = await upload.OpenContentAsync(cancellationToken))
            {
                await stream.CopyToAsync(content, cancellationToken);
            }

            log.Add(
                new FinishCall(
                    upload.FileId,
                    upload.Length,
                    upload.FileName,
                    upload.OwnerKey,
                    upload.TenantId,
                    services.GetService<ICurrentTenant>()?.Id,
                    content.ToArray()
                )
            );

            if (log.Failure is { } failure)
            {
                throw failure;
            }

            finished.HttpContext.Response.Headers[_RecordHeader] = $"record-{upload.FileId}";
        }
    }

    private sealed class SecondFinishHandler(FinishLog log) : ITusUploadFinishHandler
    {
        public ValueTask OnFinishedAsync(TusFinishedUpload finished, CancellationToken cancellationToken)
        {
            log.AddSecond();

            return ValueTask.CompletedTask;
        }
    }
}
