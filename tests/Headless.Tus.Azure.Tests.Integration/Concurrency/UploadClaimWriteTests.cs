// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Headless.Tus.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Tests.TestSetup;
using tusdotnet.Models;

namespace Tests.Concurrency;

/// <summary>
/// A consumer's claim lives in the metadata of the upload's blob, which the deadline, the cleanup pass, and the
/// request that consumes the upload also read and write. These tests pin what each write costs and that none of them
/// loses another's.
/// </summary>
[Collection<TusAzureFixture>]
public sealed class UploadClaimWriteTests(TusAzureFixture fixture) : TestBase
{
    private static readonly DateTimeOffset _Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _Duration = TimeSpan.FromMinutes(5);

    private readonly HttpContextAccessor _accessor = new();
    private readonly FakeTimeProvider _clock = new(_Start);
    private readonly BlobRequestCounter _counter = new();
    private readonly BlobWriteGate _deletes = new(RequestMethod.Delete, comp: null);
    private readonly BlobWriteGate _metadataWrites = new(RequestMethod.Put, "metadata");
    private readonly BreakableConnection _connection = new();

    private readonly TusAzureStoreOptions _options = new()
    {
        ContainerName = "tusclaimwrites",
        BlobPrefix = $"{Guid.NewGuid():N}/",
    };

    private BlobServiceClient _client = null!;
    private TusAzureStore _store = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var clientOptions = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04);
        clientOptions.AddPolicy(_counter, HttpPipelinePosition.PerCall);
        clientOptions.AddPolicy(_deletes, HttpPipelinePosition.PerCall);
        clientOptions.AddPolicy(_metadataWrites, HttpPipelinePosition.PerCall);
        clientOptions.Transport = new HttpClientTransport(_connection);
        _client = new BlobServiceClient(fixture.Container.GetConnectionString(), clientOptions);
        await new TusAzureContainerProvisioner(_client, _options).ProvisionAsync(AbortToken);
        _store = new TusAzureStore(
            _client,
            _options,
            loggerFactory: LoggerFactory,
            timeProvider: _clock,
            httpContextAccessor: _accessor
        );
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _accessor.HttpContext = null;
        _deletes.Dispose();
        _metadataWrites.Dispose();
        _connection.Dispose();

        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_keep_an_upload_a_consumer_claims_after_the_pass_listed_it()
    {
        // given - an overdue upload
        var fileId = await _CreateFinishedAsync(_Start.AddMinutes(1));
        _clock.Advance(TimeSpan.FromMinutes(2));
        var token = Guid.NewGuid();
        var claimed = false;

        // when - it is claimed between the pass's listing and its delete
        var removed = await _store.RemoveExpiredUploadsAsync(
            async (_, cancellationToken) =>
                claimed = await _store.TryClaimAsync(fileId, token, _Duration, cancellationToken),
            AbortToken
        );

        // then
        claimed.Should().BeTrue();
        removed.Should().Be(0);
        (await _store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_clear_the_deadline_and_keep_the_claim_when_the_request_read_the_blob_before_a_renewal()
    {
        // given - a request that remembers the blob as it was before the claim was renewed beside it
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = Guid.NewGuid();
        (await _store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        _accessor.HttpContext = new DefaultHttpContext();
        (await _store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(_Start.AddDays(1));
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await _store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();

        // when
        var kept = await _store.SetRetentionDeadlineAsync(fileId, expiresAt: null, AbortToken);

        // then - both writes hold
        kept.Should().BeTrue();
        var metadata = await _ReadMetadataAsync(fileId);
        metadata.FinishedExpiresAt.Should().BeNull();
        metadata.ClaimToken.Should().Be(token);
        metadata.ClaimExpiresAt.Should().Be(_Start.AddMinutes(6));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_remove_an_upload_that_changed_meanwhile_only_while_it_is_still_the_consumers(bool isTaken)
    {
        // given - a removal that read the blob and is held at its delete
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = Guid.NewGuid();
        (await _store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        _deletes.Arm(fileId);
        var removal = _store.TryRemoveClaimedAsync(fileId, token, AbortToken);
        await _deletes.WaitForArrivalAsync(AbortToken);
        _deletes.Disarm();

        // when - its claim expires and another consumer takes the upload, or only the deadline moves
        if (isTaken)
        {
            _clock.Advance(_Duration);
            (await _store.TryClaimAsync(fileId, Guid.NewGuid(), _Duration, AbortToken)).Should().BeTrue();
        }
        else
        {
            (await _store.SetRetentionDeadlineAsync(fileId, _Start.AddDays(2), AbortToken)).Should().BeTrue();
        }

        _deletes.ReleaseOne();
        var removed = await removal;

        // then
        removed.Should().Be(!isTaken);
        (await _store.FileExistAsync(fileId, AbortToken)).Should().Be(isTaken);
    }

    [Fact]
    public async Task should_not_take_another_consumers_removal_for_its_own()
    {
        // given - a removal that read the blob and is held at its delete
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = Guid.NewGuid();
        (await _store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        _deletes.Arm(fileId);
        var removal = _store.TryRemoveClaimedAsync(fileId, token, AbortToken);
        await _deletes.WaitForArrivalAsync(AbortToken);
        _deletes.Disarm();

        // when - its claim expires, and another consumer takes the upload and removes it
        _clock.Advance(_Duration);
        var successor = Guid.NewGuid();
        (await _store.TryClaimAsync(fileId, successor, _Duration, AbortToken)).Should().BeTrue();
        (await _store.TryRemoveClaimedAsync(fileId, successor, AbortToken)).Should().BeTrue();
        _deletes.ReleaseOne();

        // then
        (await removal).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_take_another_consumers_release_for_its_own()
    {
        // given - a release that read the blob and is held at its write
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = Guid.NewGuid();
        (await _store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        _metadataWrites.Arm(fileId);
        var release = _store.TryReleaseClaimAsync(fileId, token, AbortToken);
        await _metadataWrites.WaitForArrivalAsync(AbortToken);
        _metadataWrites.Disarm();

        // when - its claim expires, and another consumer takes the upload and gives it back
        _clock.Advance(_Duration);
        var successor = Guid.NewGuid();
        (await _store.TryClaimAsync(fileId, successor, _Duration, AbortToken)).Should().BeTrue();
        (await _store.TryReleaseClaimAsync(fileId, successor, AbortToken)).Should().BeTrue();
        _metadataWrites.ReleaseOne();

        // then
        (await release).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_a_release_or_a_removal_that_landed_although_its_answer_was_lost(bool isRemoval)
    {
        // given - a storage client that never sees the answer to its first write and sends it again
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = Guid.NewGuid();
        (await _store.TryClaimAsync(fileId, token, _Duration, AbortToken)).Should().BeTrue();
        var method = isRemoval ? HttpMethod.Delete : HttpMethod.Put;
        _connection.LoseNextAnswer(request => request.Method == method);

        // when
        var ended = isRemoval
            ? await _store.TryRemoveClaimedAsync(fileId, token, AbortToken)
            : await _store.TryReleaseClaimAsync(fileId, token, AbortToken);

        // then - the caller is not told it lost the upload
        _connection.HasBroken.Should().BeTrue();
        ended.Should().BeTrue();
        (await _store.FileExistAsync(fileId, AbortToken)).Should().Be(!isRemoval);
    }

    [Fact]
    public async Task should_cost_one_read_and_one_write_for_a_claim_a_renewal_and_a_release()
    {
        // given
        var fileId = await _CreateFinishedAsync(_Start.AddDays(1));
        var token = Guid.NewGuid();

        // when, then
        await _ShouldCostOneReadAndOneWriteAsync(() => _store.TryClaimAsync(fileId, token, _Duration, AbortToken));
        await _ShouldCostOneReadAndOneWriteAsync(() => _store.TryRenewClaimAsync(fileId, token, _Duration, AbortToken));
        await _ShouldCostOneReadAndOneWriteAsync(() => _store.TryReleaseClaimAsync(fileId, token, AbortToken));
    }

    [Fact]
    public async Task should_claim_a_concatenated_upload_whose_metadata_is_as_large_as_the_store_accepts()
    {
        // given - the longest Upload-Metadata a final upload of 30 partials can carry
        var partials = new List<string>();

        for (var i = 0; i < 30; i++)
        {
            var partial = await _store.CreatePartialFileAsync(1, metadata: null, AbortToken);
            await _AppendAsync(partial, 1);
            partials.Add(partial);
        }

        const string prefix = "k ";
        var shortest = await _store.CreateFinalFileAsync([.. partials], prefix + "AAAA", AbortToken);
        var room =
            (8 * 1024)
            - _SizeOf(await _ReadMetadataAsync(shortest))
            - "tus_expirationtus_finished_expirationtus_claim_expirationtus_claim_token".Length
            - (33 * 3)
            - 32;
        // Base64 comes in groups of four characters.
        var longest = prefix + new string('A', 4 + (room / 4 * 4));
        var fileId = await _store.CreateFinalFileAsync([.. partials], longest, AbortToken);
        var tooLong = () => _store.CreateFinalFileAsync([.. partials], longest + "AAAA", AbortToken);
        await tooLong.Should().ThrowAsync<TusStoreException>().WithMessage("*too large*");
        var token = Guid.NewGuid();

        // when - the upload gets every entry a finished one can gain
        await _store.SetExpirationAsync(fileId, _Start.AddDays(1), AbortToken);
        var deadline = await _store.SetRetentionDeadlineAsync(fileId, _Start.AddDays(7), AbortToken);
        var claimed = await _store.TryClaimAsync(fileId, token, _Duration, AbortToken);

        // then
        deadline.Should().BeTrue();
        claimed.Should().BeTrue();
        _SizeOf(await _ReadMetadataAsync(fileId)).Should().BeInRange((8 * 1024) - 3, 8 * 1024);
        (await _store.TryRemoveClaimedAsync(fileId, token, AbortToken)).Should().BeTrue();
    }

    private async Task _ShouldCostOneReadAndOneWriteAsync(Func<Task<bool>> change)
    {
        _counter.Reset();
        (await change()).Should().BeTrue();
        _counter.Count(BlobRequestCounter.GetProperties).Should().Be(1);
        _counter.Count(BlobRequestCounter.SetMetadata).Should().Be(1);
        _counter.TotalRequests.Should().Be(2, "counts: {0}", _counter.Describe());
    }

    private static int _SizeOf(TusAzureMetadata metadata)
    {
        return metadata.ToAzure().Sum(static pair => pair.Key.Length + pair.Value.Length);
    }

    private async Task<TusAzureMetadata> _ReadMetadataAsync(string fileId)
    {
        var properties = await _client
            .GetBlobContainerClient(_options.ContainerName)
            .GetBlobClient(_options.BlobPrefix + fileId)
            .GetPropertiesAsync(cancellationToken: AbortToken);

        return TusAzureMetadata.FromAzure(properties.Value.Metadata);
    }

    private async Task<string> _CreateFinishedAsync(DateTimeOffset deadline)
    {
        var fileId = await _store.CreateFileAsync(300, metadata: null, AbortToken);
        await _AppendAsync(fileId, 300);
        (await _store.SetRetentionDeadlineAsync(fileId, deadline, AbortToken)).Should().BeTrue();

        return fileId;
    }

    private async Task _AppendAsync(string fileId, int length)
    {
        await using var stream = new MemoryStream(Faker.Random.Bytes(length));
        await _store.AppendDataAsync(fileId, stream, AbortToken);
    }
}
