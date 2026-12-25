// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Tests.TestSetup;

namespace Tests.RequestCounts;

/// <summary>
/// Pins what an upload with an expiry and a removal deadline costs through an upload endpoint: both travel in writes
/// the upload needs anyway, so only the deadline's marker is a request of its own.
/// </summary>
public abstract class UploadLifetimeRequestCountTestsBase(IS3TestBackend backend) : TestBase
{
    private readonly S3TestClient _client = backend.CreateClient();

    private readonly TusS3StoreOptions _options = new()
    {
        Bucket = TusS3StoreFactory.Bucket,
        Prefix = $"lifetime-counts-{Guid.NewGuid():N}/",
    };

    private TusS3UploadEndpointHost _host = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _options.Provider = _client.Provider;
        await new TusS3BucketProvisioner(_client.S3, _options, LoggerFactory).ProvisionAsync(AbortToken);
        _host = await TusS3UploadEndpointHost.StartAsync(
            _client,
            _options,
            LoggerProvider,
            timeProvider: null,
            static options => options.FinishedUploadRetention = TimeSpan.FromDays(1),
            AbortToken
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _host.DisposeAsync();
        _client.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public virtual async Task should_create_an_upload_with_its_expiry_in_one_request()
    {
        // when
        _client.Gate.Reset();
        await _host.CreateUploadAsync(300, AbortToken);

        // then
        _client.Gate.TotalRequests.Should().Be(1, "counts: {0}", _Describe());
        _client.Gate.Count(S3Operation.PutObject).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_store_the_first_of_two_writes_without_an_expiry_write()
    {
        // given
        var location = await _host.CreateUploadAsync(300, AbortToken);
        _client.Gate.Reset();

        // when
        using var patch = await _host.PatchAsync(location, Faker.Random.Bytes(100), 0, AbortToken);

        // then - read the state before the lock and again under it, write the segment, commit
        patch.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _client.Gate.TotalRequests.Should().Be(4, "counts: {0}", _Describe());
    }

    [Fact]
    public virtual async Task should_finish_an_upload_with_its_deadline_for_one_marker_write()
    {
        // given
        var location = await _host.CreateUploadAsync(300, AbortToken);
        _client.Gate.Reset();

        // when
        using var patch = await _host.PatchAsync(location, Faker.Random.Bytes(300), 0, AbortToken);

        // then - the append reads the state before the lock and again under it, writes the segment, and commits; the
        // completion reads the segment and writes the object, the marker, the committing state, the record, and the
        // committed state, then deletes the state and the segment
        patch.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _client.Gate.TotalRequests.Should().Be(12, "counts: {0}", _Describe());
        _client.Gate.Count(S3Operation.GetObject).Should().Be(3);
        _client.Gate.Count(S3Operation.PutObject).Should().Be(6);
        _client.Gate.Count(S3Operation.CopyObject).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_finish_an_empty_upload_in_seven_requests()
    {
        // when
        _client.Gate.Reset();
        await _host.CreateUploadAsync(uploadLength: 0, AbortToken);

        // then - the state, the object, the marker, the committing state, the record, the committed state, and the
        // delete of the state
        _client.Gate.TotalRequests.Should().Be(7, "counts: {0}", _Describe());
        _client.Gate.Count(S3Operation.PutObject).Should().Be(5);
        _client.Gate.Count(S3Operation.CopyObject).Should().Be(1);
        _client.Gate.Count(S3Operation.DeleteObject).Should().Be(1);
    }

    private string _Describe()
    {
        return string.Join(", ", _client.Gate.Counts.Select(pair => $"{pair.Key}={pair.Value}"));
    }
}

[Collection<TusS3RustFsFixture>]
public sealed class RustFsUploadLifetimeRequestCountTests(TusS3RustFsFixture fixture)
    : UploadLifetimeRequestCountTestsBase(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackUploadLifetimeRequestCountTests(TusS3LocalStackFixture fixture)
    : UploadLifetimeRequestCountTestsBase(fixture);
