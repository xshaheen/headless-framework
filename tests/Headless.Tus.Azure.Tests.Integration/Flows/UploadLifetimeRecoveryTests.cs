// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Cryptography;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Models;
using Microsoft.Extensions.Time.Testing;
using Tests.TestSetup;

namespace Tests.Flows;

/// <summary>
/// An endpoint's process stops right after one write. The upload that write finished must already have its removal
/// deadline, whichever of the store's writes it was, and an unfinished one must have none.
/// </summary>
[Collection<TusAzureFixture>]
public sealed class UploadLifetimeRecoveryTests(TusAzureFixture fixture) : TestBase
{
    private static readonly TimeSpan _Retention = TimeSpan.FromDays(1);

    // wall-clock: tusdotnet reads the system clock for the expiry it judges a request by
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly BlobProcessStop _process = new();

    private readonly TusAzureStoreOptions _options = new()
    {
        ContainerName = "tuslifetimes",
        BlobPrefix = $"{Guid.NewGuid():N}/",
    };

    [Theory]
    [InlineData("last-write")]
    [InlineData("checksum-header")]
    [InlineData("checksum-trailer")]
    [InlineData("declared-length")]
    [InlineData("empty-upload")]
    public async Task should_have_its_deadline_when_the_process_stops_right_after_the_write_that_finished_it(
        string finishedBy
    )
    {
        // given - an endpoint with a retention
        await using var host = await _StartHostAsync(_process, _Retention);
        var content = Faker.Random.Bytes(300);
        var checksum = $"sha256 {Convert.ToBase64String(SHA256.HashData(content))}";
        string? location = null;

        if (finishedBy is "declared-length")
        {
            location = await host.CreateUploadAsync(uploadLength: null, AbortToken);
            using var stored = await host.PatchAsync(location, content, 0, AbortToken);
            stored.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        else if (finishedBy is not "empty-upload")
        {
            location = await host.CreateUploadAsync(content.Length, AbortToken);
        }

        // when - the process stops as soon as the write that finishes the upload lands
        _process.StopAfter(
            finishedBy switch
            {
                "empty-upload" => BlobProcessStop.IsUpload,
                "declared-length" => BlobProcessStop.IsMetadataWrite,
                // The chunk is committed first, and counts once the write that accepts its checksum lands.
                "checksum-trailer" => static request =>
                    BlobProcessStop.IsMetadataWrite(request)
                    && !request.Headers.Contains("x-ms-meta-" + TusAzureMetadata.VerifiedOffsetKey),
                _ => BlobProcessStop.IsBlockListCommit,
            }
        );
        using var response = finishedBy switch
        {
            "checksum-header" => await host.PatchAsync(location!, content, 0, AbortToken, checksum: checksum),
            "checksum-trailer" => await host.PatchAsync(location!, content, 0, AbortToken, checksumTrailer: checksum),
            "declared-length" => await host.PatchAsync(
                location!,
                [],
                content.Length,
                AbortToken,
                uploadLength: content.Length
            ),
            "empty-upload" => await host.CreateAsync(uploadLength: 0, AbortToken),
            _ => await host.PatchAsync(location!, content, 0, AbortToken),
        };
        _process.HasStopped.Should().BeTrue();

        // then - the upload is finished and has the deadline
        var store = _CreateStore();
        var (fileId, metadata) = await _ReadOnlyUploadAsync();
        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(metadata.UploadLength);
        metadata.FinishedExpiresAt.Should().Be(_clock.GetUtcNow() + _Retention);

        // and a pass keeps it until then, and removes it afterwards
        _clock.Advance(_Retention - TimeSpan.FromSeconds(1));
        (await store.RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken)).Should().Be(0);
        _clock.Advance(TimeSpan.FromSeconds(1));
        (await store.RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_have_no_deadline_while_a_chunk_waits_for_its_checksum_trailer()
    {
        // given - a chunk that reaches the upload's length
        await using var host = await _StartHostAsync(_process, _Retention);
        var content = Faker.Random.Bytes(300);
        var checksum = $"sha256 {Convert.ToBase64String(SHA256.HashData(content))}";
        var location = await host.CreateUploadAsync(content.Length, AbortToken);

        // when - the process stops after the chunk is committed and before its checksum is verified
        _process.StopAfter(BlobProcessStop.IsBlockListCommit);
        using var response = await host.PatchAsync(location, content, 0, AbortToken, checksumTrailer: checksum);

        // then
        _process.HasStopped.Should().BeTrue();
        var (_, metadata) = await _ReadOnlyUploadAsync();
        metadata.VerifiedOffset.Should().Be(0);
        metadata.FinishedExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task should_have_no_deadline_when_the_checksum_trailer_does_not_match()
    {
        // given
        await using var host = await _StartHostAsync(_process, _Retention);
        var content = Faker.Random.Bytes(300);
        var wrong = $"sha256 {Convert.ToBase64String(SHA256.HashData(Faker.Random.Bytes(300)))}";
        var location = await host.CreateUploadAsync(content.Length, AbortToken);

        // when
        using var response = await host.PatchAsync(location, content, 0, AbortToken, checksumTrailer: wrong);

        // then - the chunk is gone, and the upload is unfinished and expires as one
        ((int)response.StatusCode).Should().Be(460);
        var (fileId, metadata) = await _ReadOnlyUploadAsync();
        (await _CreateStore().GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(0);
        metadata.FinishedExpiresAt.Should().BeNull();
        metadata.ExpiresAt.Should().NotBeNull();
    }

    [Fact]
    public async Task should_have_no_deadline_when_the_endpoint_keeps_finished_uploads()
    {
        // given - an endpoint without a retention
        await using var host = await _StartHostAsync(_process, retention: null);
        var content = Faker.Random.Bytes(300);
        var location = await host.CreateUploadAsync(content.Length, AbortToken);

        // when
        using var response = await host.PatchAsync(location, content, 0, AbortToken);

        // then - no pass ever removes the upload
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var (_, metadata) = await _ReadOnlyUploadAsync();
        metadata.FinishedExpiresAt.Should().BeNull();
        _clock.Advance(TimeSpan.FromDays(3650));
        var removed = await _CreateStore()
            .RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken);
        removed.Should().Be(0);
    }

    [Fact]
    public async Task should_finish_an_upload_with_a_retention_in_as_many_requests_as_without_one()
    {
        // given
        var requests = new BlobRequestCounter();
        var content = Faker.Random.Bytes(300);
        var counts = new List<string>();

        foreach (var retention in new TimeSpan?[] { null, _Retention })
        {
            await using var host = await _StartHostAsync(requests, retention);
            var location = await host.CreateUploadAsync(content.Length, AbortToken);
            requests.Reset();

            // when
            using var response = await host.PatchAsync(location, content, 0, AbortToken);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
            counts.Add(requests.Describe());
        }

        // then - the deadline travels with the write that finishes the upload
        counts[1].Should().Be(counts[0]);
    }

    private Task<TusAzureUploadEndpointHost> _StartHostAsync(HttpPipelinePolicy requests, TimeSpan? retention)
    {
        return TusAzureUploadEndpointHost.StartAsync(
            fixture,
            _options,
            LoggerProvider,
            _clock,
            requests,
            retention,
            AbortToken
        );
    }

    /// <summary>The store another process opens over the same blobs.</summary>
    private TusAzureStore _CreateStore()
    {
        return new TusAzureStore(
            fixture.CreateBlobServiceClient(),
            _options,
            loggerFactory: LoggerFactory,
            timeProvider: _clock
        );
    }

    /// <summary>What storage holds of the one upload the test made, read past the store.</summary>
    private async Task<(string FileId, TusAzureMetadata Metadata)> _ReadOnlyUploadAsync()
    {
        var container = fixture.CreateBlobServiceClient().GetBlobContainerClient(_options.ContainerName);
        var blobs = new List<BlobItem>();

        await foreach (
            var blob in container.GetBlobsAsync(
                traits: BlobTraits.Metadata,
                states: BlobStates.None,
                prefix: _options.BlobPrefix,
                cancellationToken: AbortToken
            )
        )
        {
            blobs.Add(blob);
        }

        var upload = blobs.Should().ContainSingle().Which;

        return (upload.Name[_options.BlobPrefix.Length..], TusAzureMetadata.FromAzure(upload.Metadata));
    }
}
