// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Endpoint;

/// <summary>
/// What an application's <see cref="ITusUploadObserver"/> is told when a request removes an upload, and what the
/// request does when the observer fails. The removals a cleanup pass makes are the subject of
/// <see cref="TusExpiredUploadsCleanupServiceTests"/>.
/// </summary>
public sealed class TusUploadObserverTests : TestBase
{
    private const string _PngMetadata = "filename Y2F0LnBuZw==,filetype aW1hZ2UvcG5n";

    private static TusEndpointTestHostSetup _Setup(ObserverLog log, bool observe = true)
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
                        options.AllowedContentTypes.Add("image/png");
                    });

                if (observe)
                {
                    endpoint.ObserveWith<RecordingObserver>();
                }

                // A second endpoint nobody observes, over the same store.
                tus.AddUploadEndpoint("drafts", static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize);
            },
            Map = static endpoints =>
            {
                endpoints.MapHeadlessTus(TusEndpointTestHost.Route);
                endpoints.MapHeadlessTus("/drafts", "drafts");
            },
        };
    }

    [Fact]
    public async Task should_tell_the_observer_before_a_clients_delete_removes_the_upload()
    {
        // given - alice's unfinished upload in the acme tenant
        var log = new ObserverLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        host.Tenant = "acme";
        var location = await host.CreateUploadAsync(uploadLength: 300, _PngMetadata);

        // when
        using var delete = await host.DeleteAsync(location);

        // then - the observer was told once, with who the upload belonged to and what its client sent
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var observed = log.Removals.Should().ContainSingle().Which;
        observed.Removal.FileId.Should().Be(TusEndpointTestHost.FileIdOf(location));
        observed.Removal.Reason.Should().Be(TusUploadRemovalReason.ClientDeleted);
        observed.Removal.EndpointName.Should().BeEmpty();
        observed.Removal.OwnerKey.Should().Be("alice");
        observed.Removal.TenantId.Should().Be("acme");
        observed
            .Removal.Metadata.Should()
            .BeEquivalentTo(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["filename"] = "cat.png",
                    ["filetype"] = "image/png",
                }
            );
        observed.AmbientTenant.Should().Be("acme");

        // and the upload is gone
        using var head = await host.HeadAsync(location);
        head.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_fail_a_clients_delete_and_keep_the_upload_when_the_observer_throws()
    {
        // given - an observer that cannot record the removal
        var log = new ObserverLog { Failure = new InvalidOperationException("database is down") };
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 300, _PngMetadata);

        // when
        using var delete = await host.DeleteAsync(location);

        // then - the client is told the delete failed, with nothing of the application's failure
        delete.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await delete.Content.ReadAsStringAsync(AbortToken)).Should().NotContain("database");

        // and the upload is still there to delete again
        using var head = await host.HeadAsync(location);
        head.StatusCode.Should().Be(HttpStatusCode.OK);

        // when - the observer works again
        log.Failure = null;
        using var retried = await host.DeleteAsync(location);

        // then
        retried.StatusCode.Should().Be(HttpStatusCode.NoContent);
        log.Removals.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_not_tell_the_observer_about_a_delete_the_endpoint_refuses()
    {
        // given - alice's unfinished upload
        var log = new ObserverLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 300, _PngMetadata);

        // when - bob asks to delete it
        host.User = "bob";
        using var delete = await host.DeleteAsync(location);

        // then
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        log.Removals.Should().BeEmpty();
    }

    [Fact]
    public async Task should_tell_the_observer_before_a_refused_upload_is_removed()
    {
        // given - an upload that declares a PNG
        var log = new ObserverLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        var executable = new byte[1024];
        "MZ"u8.CopyTo(executable);
        var location = await host.CreateUploadAsync(executable.Length, _PngMetadata);

        // when - its first bytes are a Windows executable's
        using var response = await host.PatchAsync(location, executable, offset: 0);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var observed = log.Removals.Should().ContainSingle().Which;
        observed.Removal.FileId.Should().Be(TusEndpointTestHost.FileIdOf(location));
        observed.Removal.Reason.Should().Be(TusUploadRemovalReason.Refused);
        observed.Removal.OwnerKey.Should().Be("alice");
        Directory.EnumerateFileSystemEntries(host.Directory).Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_a_refused_upload_and_still_refuse_the_write_when_the_observer_throws()
    {
        // given
        var log = new ObserverLog { Failure = new InvalidOperationException("database is down") };
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        var executable = new byte[1024];
        "MZ"u8.CopyTo(executable);
        var location = await host.CreateUploadAsync(executable.Length, _PngMetadata);

        // when
        using var response = await host.PatchAsync(location, executable, offset: 0);

        // then - the refusal is the answer, and the empty upload stays for the cleanup to expire
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        using var head = await host.HeadAsync(location);
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Headers.GetValues("Upload-Offset").Should().ContainSingle().Which.Should().Be("0");
    }

    [Fact]
    public async Task should_not_tell_the_observer_when_the_application_deletes_the_upload_itself()
    {
        // given - a finished upload the application found
        var log = new ObserverLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        var png = new byte[300];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        var location = await host.CreateUploadAsync(png.Length, _PngMetadata);
        (await host.PatchAsync(location, png, offset: 0)).Dispose();
        var upload = await host
            .Services.GetRequiredService<ITusUploads>()
            .FindUncheckedAsync(TusEndpointTestHost.FileIdOf(location), AbortToken);
        upload.Should().NotBeNull();

        // when
        await upload.DeleteAsync(AbortToken);

        // then - the application knows what it deleted
        log.Removals.Should().BeEmpty();
    }

    [Fact]
    public async Task should_tell_only_the_observers_of_the_uploads_own_endpoint()
    {
        // given - an upload on the endpoint nobody observes
        var log = new ObserverLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log), AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 300, route: "/drafts");

        // when
        using var delete = await host.DeleteAsync(location);

        // then
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        log.Removals.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_without_reading_the_upload_when_no_endpoint_has_an_observer()
    {
        // given
        var log = new ObserverLog();
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(log, observe: false), AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 300, _PngMetadata);

        // when
        using var delete = await host.DeleteAsync(location);

        // then
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        log.Removals.Should().BeEmpty();
    }

    [Fact]
    public async Task should_propagate_cancellation_when_client_disconnects_during_delete_metadata_read()
    {
        // given - an endpoint with an observer, and a store whose metadata read throws OCE on a cancelled token
        var log = new ObserverLog();
        var store = Substitute.For<tusdotnet.Interfaces.ITusStore, tusdotnet.Interfaces.ITusCreationStore>();
        using var cts = new CancellationTokenSource();
        store.GetUploadLengthAsync("upload-1", Arg.Any<CancellationToken>()).Returns(100L);
        store.GetUploadOffsetAsync("upload-1", Arg.Any<CancellationToken>()).Returns(10L);
        ((tusdotnet.Interfaces.ITusCreationStore)store)
            .GetUploadMetadataAsync("upload-1", Arg.Any<CancellationToken>())
            .Returns<Task<string?>>(async ci =>
            {
                await cts.CancelAsync();
                ci.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return null;
            });

        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = services => services.AddSingleton(log),
            ConfigureTus = (tus, _) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .ObserveWith<RecordingObserver>(),
        };

        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var authorizer = host.Services.GetRequiredService<Headless.Tus.Internal.TusUploadAuthorizer>();
        var context = new tusdotnet.Models.Configuration.BeforeDeleteContext
        {
            FileId = "upload-1",
            Store = store,
            CancellationToken = cts.Token,
        };

        // when
        var act = async () => await authorizer.AuthorizeDeleteAsync(context);

        // then - client disconnect propagates as OperationCanceledException instead of failing with 500
        await act.Should().ThrowAsync<OperationCanceledException>();
        context.HasFailed.Should().BeFalse();
    }
}
