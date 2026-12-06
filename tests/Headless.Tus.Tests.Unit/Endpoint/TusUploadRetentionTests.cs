// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using tusdotnet.Stores;

namespace Tests.Endpoint;

/// <summary>
/// The removal deadline an endpoint gives a finished upload, and what the application does with it. The removal
/// itself is the subject of <see cref="TusExpiredUploadsCleanupServiceTests"/>.
/// </summary>
public sealed class TusUploadRetentionTests : TestBase
{
    private static readonly TimeSpan _Retention = TimeSpan.FromHours(6);

    private readonly FakeTimeProvider _clock = new();

    private TusEndpointTestHostSetup _Setup(TimeSpan? retention, bool retainingStore = true)
    {
        return new TusEndpointTestHostSetup
        {
            CreateStore = directory =>
                retainingStore ? new RetainingDiskStore(directory, _clock) : new TusDiskStore(directory),
            ConfigureServices = services => services.AddSingleton<TimeProvider>(_clock),
            ConfigureTus = (tus, store) =>
                tus.UseStore(store)
                    // The pass is not this class's subject, and a fake clock never starts one.
                    .ConfigureExpiredUploadsCleanup(static options => options.Enabled = false)
                    .AddUploadEndpoint(options =>
                    {
                        options.MaxSize = TusEndpointTestHost.DefaultMaxSize;
                        options.AllowEmptyUploads = true;
                        options.FinishedUploadRetention = retention;
                    }),
        };
    }

    private static async Task<TusUpload?> _FindAsync(TusEndpointTestHost host, string location)
    {
        return await host
            .Services.GetRequiredService<ITusUploads>()
            .FindUncheckedAsync(TusEndpointTestHost.FileIdOf(location), AbortToken);
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("creation-with-upload")]
    [InlineData("empty")]
    public async Task should_give_a_finished_upload_the_endpoints_retention_as_its_deadline(string finishedBy)
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(_Retention), AbortToken);
        var content = Faker.Random.Bytes(300);

        // when - the upload finishes with a later write, with the bytes its creating request carries, or as an
        // upload of no bytes
        string location;

        switch (finishedBy)
        {
            case "patch":
                location = await host.CreateUploadAsync(content.Length);
                (await host.PatchAsync(location, content, offset: 0)).Dispose();

                break;
            case "creation-with-upload":
                using (
                    var created = await host.CreateAsync(
                        content.Length,
                        configure: request =>
                        {
                            request.Content = new ByteArrayContent(content);
                            request.Content.Headers.ContentType = new MediaTypeHeaderValue(
                                "application/offset+octet-stream"
                            );
                        }
                    )
                )
                {
                    created.StatusCode.Should().Be(HttpStatusCode.Created);
                    location = created.Headers.Location!.ToString();
                }

                break;
            default:
                location = await host.CreateUploadAsync(uploadLength: 0);

                break;
        }

        // then - the application sees when the upload goes unless it keeps it
        var upload = await _FindAsync(host, location);
        upload.Should().NotBeNull();
        upload.ExpiresAt.Should().Be(_clock.GetUtcNow() + _Retention);
    }

    [Fact]
    public async Task should_give_an_unfinished_upload_no_deadline()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(_Retention), AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 300);

        // when - 100 of its 300 bytes arrive
        (await host.PatchAsync(location, Faker.Random.Bytes(100), offset: 0)).Dispose();

        // then
        var deadline = await ((ITusUploadLifecycleStore)host.Store).GetFinishedUploadExpirationAsync(
            TusEndpointTestHost.FileIdOf(location),
            AbortToken
        );
        deadline.Should().BeNull();
    }

    [Fact]
    public async Task should_give_a_finished_upload_no_deadline_when_the_endpoint_sets_no_retention()
    {
        // given
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(retention: null), AbortToken);
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length);

        // when
        (await host.PatchAsync(location, content, offset: 0)).Dispose();

        // then
        (await _FindAsync(host, location))!
            .ExpiresAt.Should()
            .BeNull();
    }

    [Fact]
    public async Task should_clear_the_deadline_when_the_application_keeps_the_upload()
    {
        // given - a finished upload with a deadline
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(_Retention), AbortToken);
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length);
        (await host.PatchAsync(location, content, offset: 0)).Dispose();
        var upload = await _FindAsync(host, location);

        // when
        await upload!.KeepAsync(AbortToken);

        // then - the next lookup reports none, and keeping it again changes nothing
        (await _FindAsync(host, location))!
            .ExpiresAt.Should()
            .BeNull();
        await upload.KeepAsync(AbortToken);
        (await _FindAsync(host, location))!.ExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task should_throw_when_the_application_keeps_an_upload_that_is_gone()
    {
        // given - an upload the application found and then deleted
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(_Retention), AbortToken);
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length);
        (await host.PatchAsync(location, content, offset: 0)).Dispose();
        var upload = await _FindAsync(host, location);
        await upload!.DeleteAsync(AbortToken);

        // when
        var act = () => upload.KeepAsync(AbortToken);

        // then - the application must not record as kept what it can no longer read
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_do_nothing_when_the_application_keeps_an_upload_on_a_store_that_holds_no_deadline()
    {
        // given - the disk store, which never removes a finished upload
        await using var host = await TusEndpointTestHost.StartAsync(
            _Setup(retention: null, retainingStore: false),
            AbortToken
        );
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length);
        (await host.PatchAsync(location, content, offset: 0)).Dispose();
        var upload = await _FindAsync(host, location);

        // when
        var act = () => upload!.KeepAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
        upload!.ExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task should_answer_the_client_and_keep_the_upload_when_the_deadline_cannot_be_recorded()
    {
        // given - a store that fails the write of the deadline
        await using var host = await TusEndpointTestHost.StartAsync(_Setup(_Retention), AbortToken);
        ((RetainingDiskStore)host.Store).FailSet = new IOException("storage is down");
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length);

        // when
        using var patch = await host.PatchAsync(location, content, offset: 0);

        // then - the upload is stored and its client is told so; with no deadline, nothing removes it
        patch.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _FindAsync(host, location))!.ExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task should_fail_to_map_an_endpoint_whose_retention_the_store_cannot_hold()
    {
        // given - a retention on tusdotnet's disk store
        var setup = _Setup(_Retention, retainingStore: false);

        // when
        var act = () => TusEndpointTestHost.StartAsync(setup, AbortToken);

        // then - the message names the option and the capability the store lacks
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*FinishedUploadRetention*TusDiskStore*ITusUploadLifecycleStore*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task should_fail_startup_when_the_retention_is_not_positive(int seconds)
    {
        // given
        var setup = _Setup(TimeSpan.FromSeconds(seconds));

        // when
        var act = () => TusEndpointTestHost.StartAsync(setup, AbortToken);

        // then
        var failure = (await act.Should().ThrowAsync<Microsoft.Extensions.Options.OptionsValidationException>()).Which;
        failure
            .Failures.Should()
            .ContainSingle()
            .Which.Should()
            .Contain(nameof(TusUploadEndpointOptions.FinishedUploadRetention));
    }
}
