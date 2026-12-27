// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Xml.Linq;
using Headless;
using Headless.Blobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Tests;

/// <summary>
/// Cross-provider conformance suite for <see cref="IBlobStorage"/>. Every scenario carries <c>[Fact]</c> directly on
/// the base so concrete provider suites inherit all conformance cases automatically; provider-specific capability gaps
/// opt out via the <c>Supports*</c> properties.
/// </summary>
public abstract class BlobStorageTestsBase : TestBase
{
    // Only names the dated archive folder, so any fixed day serves.
    private static readonly DateTime _ArchivedAt = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The store under test. Each call returns a fresh, disposable instance.</summary>
    protected abstract IBlobStorage GetStorage();

    /// <summary>The top-level container every conformance scenario writes to.</summary>
    protected virtual string ContainerName => "storage";

    /// <summary>A query enumerating the whole <see cref="ContainerName"/> container.</summary>
    protected virtual BlobQuery Container => new(ContainerName);

    /// <summary>
    /// Container name used by the normalization round-trip scenario. Leaves whose <see cref="IBlobNamingNormalizer"/>
    /// transforms container names override this to a form their normalizer maps onto <see cref="ContainerName"/>'s
    /// backing container, so the test proves upload and bulk-delete/info route through the same resolve seam (H1/H2).
    /// Defaults to <see cref="ContainerName"/> (a safe no-op that still exercises the bulk/info round-trip).
    /// </summary>
    protected virtual string NormalizationSensitiveContainer => ContainerName;

    /// <summary>
    /// Whether the store under test exposes container lifecycle management. Capable leaves leave this <see langword="true"/>
    /// and override <see cref="GetContainerManager"/>; backends without lifecycle support (for example Cloudflare R2,
    /// whose buckets are provisioned out-of-band) set it <see langword="false"/> and return <see langword="null"/> from
    /// <see cref="GetContainerManager"/>.
    /// </summary>
    protected virtual bool SupportsContainerManagement => true;

    /// <summary>
    /// The <see cref="IBlobContainerManager"/> for the store under test, resolved by the leaf (constructed directly or
    /// via <c>GetKeyedService&lt;IBlobContainerManager&gt;</c>). Returns <see langword="null"/> when the backend has no
    /// lifecycle capability. The capability is resolved, never cast from <see cref="IBlobStorage"/>.
    /// </summary>
    protected virtual IBlobContainerManager? GetContainerManager()
    {
        return null;
    }

    /// <summary>
    /// The value the leaf expects <see cref="IBlobStorage.RequiresContainerProvisioning"/> to report for its backend.
    /// Defaults to <see langword="true"/> (most backends demand a provisioned container before data-plane writes);
    /// lazily-materializing backends (Redis) override to <see langword="false"/>.
    /// </summary>
    protected virtual bool ExpectedRequiresContainerProvisioning => true;

    /// <summary>
    /// Whether <see cref="IBlobStorage.ListAsync"/> guarantees page-bounded ordinal ordering across continuation
    /// tokens. Backends backed by unordered cursors (for example Redis <c>HSCAN</c>) override to <see langword="false"/>.
    /// </summary>
    protected virtual bool SupportsOrderedPaging => true;

    /// <summary>
    /// Whether <see cref="IBlobStorage.BulkDeleteAsync"/> reports <c>Ok(false)</c> for already-absent blobs against
    /// this test backend. Azurite reports deleting an absent blob in a batch as success, so the Azure integration suite
    /// overrides to <see langword="false"/> and pins the 404-to-<c>Ok(false)</c> mapping in unit tests.
    /// </summary>
    protected virtual bool SupportsBulkDeleteAbsentReporting => true;

    /// <summary>
    /// Whether this test backend can make deleting a single blob fail while leaving sibling blobs deletable. Backends
    /// that support this override to <see langword="true"/> and implement <see cref="RefuseBlobDeleteAsync"/>.
    /// </summary>
    protected virtual bool SupportsRefusedBlobDelete => false;

    /// <summary>
    /// Makes deleting <paramref name="location"/> fail on the backend until the returned handle is disposed.
    /// </summary>
    protected virtual ValueTask<IAsyncDisposable> RefuseBlobDeleteAsync(
        BlobLocation location,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Override RefuseBlobDeleteAsync when SupportsRefusedBlobDelete is true.");
    }

    /// <summary>Builds a <see cref="BlobLocation"/> in <see cref="ContainerName"/> from the given path segments.</summary>
    private BlobLocation _Loc(params string[] segments) => new(ContainerName, segments);

    #region List / Round-trip

    [Fact]
    public virtual async Task default_storage_without_public_base_urls_does_not_expose_public_url_capability()
    {
        await using var storage = GetStorage();

        storage.Should().NotBeAssignableTo<IPublicUrlBlobStorage>();
    }

    [Fact]
    public virtual async Task can_get_empty_file_list_on_missing_directory()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var list = await storage.GetBlobsListAsync(new BlobQuery(ContainerName, $"{Guid.NewGuid()}/"));

        list.Should().BeEmpty();
    }

    [Fact]
    public virtual async Task can_get_file_list_for_single_folder()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await _UploadAllAsync(
            storage,
            (_Loc("archived", "archived.txt"), "archived"),
            (_Loc("q", "new.txt"), "new"),
            (_Loc("long", "path", "in", "here", "1.hey.stuff-2.json"), "archived")
        );

        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(3);
        (await storage.GetBlobsListAsync(Container, limit: 1)).Should().ContainSingle();
        (await _GlobListAsync(storage, "long/path/in/here/*stuff*.json")).Should().ContainSingle();
        (await storage.GetBlobsListAsync(new BlobQuery(ContainerName, "archived/"))).Should().ContainSingle();
        (await storage.GetBlobsListAsync(new BlobQuery(ContainerName, "q/"))).Should().ContainSingle();
        (await storage.GetBlobContentAsync(_Loc("archived", "archived.txt"), AbortToken)).Should().Be("archived");
        (await storage.GetBlobContentAsync(_Loc("q", "new.txt"), AbortToken)).Should().Be("new");
    }

    [Fact]
    public virtual async Task can_get_file_list_for_single_file()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await _UploadAllAsync(
            storage,
            (_Loc("archived", "archived.txt"), "archived"),
            (_Loc("archived", "archived.csv"), "archived"),
            (_Loc("q", "new.txt"), "new"),
            (_Loc("long", "path", "in", "here", "1.hey.stuff-2.json"), "archived")
        );

        var list = await _GlobListAsync(storage, "archived/archived.txt");

        list.Should().ContainSingle();
        list[0].BlobKey.Should().Be("archived/archived.txt");
        list[0].Size.Should().BePositive();
        list[0].Created.Should().BeAfter(DateTimeOffset.MinValue);
    }

    [Fact]
    public virtual async Task can_get_file_info()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        (await storage.GetBlobInfoAsync(_Loc(Guid.NewGuid().ToString()), AbortToken)).Should().BeNull();
        (await storage.GetBlobInfoAsync(_Loc("folder", Guid.NewGuid().ToString()), AbortToken)).Should().BeNull();

        // The store stamps Modified, so its own stamp on an earlier blob is the lower bound for the later ones. The fixed
        // floor rejects a provider that returns a default or epoch stamp for every blob.
        var probeLoc = _Loc("folder", $"{Guid.NewGuid()}-probe.txt");
        await storage.UploadContentAsync(probeLoc, "test", AbortToken);
        var probe = await storage.GetBlobInfoAsync(probeLoc, AbortToken);
        probe.Should().NotBeNull();
        probe.Modified.Should().BeAfter(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var startTime = probe.Modified;

        var firstName = $"{Guid.NewGuid()}-nested.txt";
        var firstLoc = _Loc("folder", firstName);
        await storage.UploadContentAsync(firstLoc, "test", AbortToken);
        _AssertBlobInfo(
            await storage.GetBlobInfoAsync(firstLoc, AbortToken),
            firstName,
            $"folder/{firstName}",
            startTime,
            exactKey: true
        );

        var secondName = $"{Guid.NewGuid()}-test.txt";
        var secondLoc = _Loc("folder", secondName);
        await storage.UploadContentAsync(secondLoc, "test", AbortToken);
        _AssertBlobInfo(
            await storage.GetBlobInfoAsync(secondLoc, AbortToken),
            secondName,
            $"folder/{secondName}",
            startTime,
            exactKey: false
        );
    }

    [Fact]
    public virtual async Task can_manage_files()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await storage.UploadContentAsync(_Loc("test.txt"), "test", AbortToken);

        var file = (await storage.GetBlobsListAsync(Container)).Single();
        file.Should().NotBeNull();
        file.BlobKey.Should().Be("test.txt");
        (await storage.GetBlobContentAsync(_Loc("test.txt"), AbortToken)).Should().Be("test");

        (await storage.MoveAsync(_Loc("test.txt"), _Loc("new.txt"), AbortToken)).Should().BeTrue();
        (await storage.GetBlobsListAsync(Container)).Should().ContainSingle(x => x.BlobKey == "new.txt");
        (await storage.DeleteAsync(_Loc("new.txt"), AbortToken)).Should().BeTrue();
        (await storage.GetBlobsListAsync(Container)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task can_move_files()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await storage.UploadContentAsync(_Loc("test.txt"), "test", AbortToken);
        (await storage.MoveAsync(_Loc("test.txt"), _Loc("archive", "new.txt"), AbortToken)).Should().BeTrue();
        (await storage.GetBlobContentAsync(_Loc("archive", "new.txt"), AbortToken)).Should().Be("test");
        (await storage.GetBlobsListAsync(Container)).Should().ContainSingle();

        // Move rejects an occupied destination (never overwrites): both blobs stay intact.
        await storage.UploadContentAsync(_Loc("test2.txt"), "test2", AbortToken);
        (await storage.MoveAsync(_Loc("test2.txt"), _Loc("archive", "new.txt"), AbortToken)).Should().BeFalse();
        (await storage.GetBlobContentAsync(_Loc("archive", "new.txt"), AbortToken)).Should().Be("test");
        (await storage.GetBlobContentAsync(_Loc("test2.txt"), AbortToken)).Should().Be("test2");
        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(2);
    }

    [Fact]
    public virtual async Task can_round_trip_seekable_stream()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var location = _Loc("user.xml");
        var element = XElement.Parse("<user>Blake</user>");
        await using var memoryStream = new MemoryStream();
        await element.SaveAsync(memoryStream, SaveOptions.DisableFormatting, AbortToken);
        memoryStream.Seek(0, SeekOrigin.Begin);

        await storage.UploadAsync(location, memoryStream, cancellationToken: AbortToken);

        await using var downloadResult = await storage.OpenReadStreamAsync(location, AbortToken);
        downloadResult.Should().NotBeNull();
        var actual = await XElement.LoadAsync(downloadResult.Stream, LoadOptions.None, AbortToken);
        actual.ToString(SaveOptions.DisableFormatting).Should().Be(element.ToString(SaveOptions.DisableFormatting));
    }

    [Fact]
    public virtual async Task will_reset_stream_position()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        const string content = "EricBlake";
        var location = _Loc("test.txt");
        await using var memoryStream = new MemoryStream();

        await using (var writer = new StreamWriter(memoryStream, StringHelper.Utf8WithoutBom, 1024, true))
        {
            await writer.WriteAsync(content);
            await writer.FlushAsync(AbortToken);
        }

        // Upload must rewind a seekable stream positioned mid-stream and store the full content.
        memoryStream.Seek(4, SeekOrigin.Begin);
        await storage.UploadAsync(location, memoryStream, cancellationToken: AbortToken);

        (await storage.GetBlobContentAsync(location, AbortToken)).Should().Be(content);
    }

    [Fact]
    public virtual async Task can_save_over_existing_stored_content()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var location = _Loc("test.json");
        var longIdPost = new Post { ProjectId = "1234567890" };
        await storage.UploadContentAsync(location, longIdPost, AbortToken);
        (await storage.GetBlobContentAsync<Post>(location, cancellationToken: AbortToken))
            .Should()
            .BeEquivalentTo(longIdPost);

        var shortIdPost = new Post { ProjectId = "123" };
        await storage.UploadContentAsync(location, shortIdPost, AbortToken);
        (await storage.GetBlobContentAsync<Post>(location, cancellationToken: AbortToken))
            .Should()
            .BeEquivalentTo(shortIdPost);
    }

    [Fact]
    public virtual async Task failed_overwrite_keeps_the_previous_blob_and_metadata()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var location = _Loc("kept", "report.txt");
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["version"] = "1" };
        await _UploadBytesAsync(storage, location, "original"u8.ToArray(), metadata);

        await using var failing = new FaultingStream("partial replacement"u8.ToArray());
        var act = () => storage.UploadAsync(location, failing, cancellationToken: AbortToken).AsTask();

        await act.Should().ThrowAsync<Exception>();
        (await storage.GetBlobContentAsync(location, AbortToken)).Should().Be("original");
        (await storage.GetBlobInfoAsync(location, AbortToken))!.Metadata.Should().Contain("version", "1");
        (await storage.GetBlobsListAsync(Container, limit: 100))
            .Select(blob => blob.BlobKey)
            .Should()
            .Equal("kept/report.txt");
    }

    [Fact]
    public virtual async Task can_concurrently_manage_files()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        (await storage.GetBlobInfoAsync(_Loc("nope"), AbortToken)).Should().BeNull();

        using var queueItems = new BlockingCollection<int>();

        await Parallel.ForEachAsync(Enumerable.Range(1, 10), async (i, cancellationToken) =>
        {
            var projectId = i.ToString(CultureInfo.InvariantCulture);
            var post = new Post
            {
                ApiVersion = 2,
                CharSet = "utf8",
                ContentEncoding = "application/json",
                Data = "{}"u8.ToArray(),
                IpAddress = "127.0.0.1",
                MediaType = "gzip",
                ProjectId = projectId,
                UserAgent = "test",
            };

            await storage.UploadContentAsync(
                new BlobLocation(ContainerName, "q", $"{projectId}.json"),
                post,
                cancellationToken
            );
            queueItems.Add(i, cancellationToken);
        });

        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(10);

        await Parallel.ForEachAsync(Enumerable.Range(1, 10), async (_, _) =>
        {
            var blobName = Random.Shared.GetItem(queueItems).ToString(CultureInfo.InvariantCulture) + ".json";
            var eventPost = await _GetPostAndSetWorkMarkAsync(
                storage,
                Faker.Random.Int(0, 25).ToString(CultureInfo.InvariantCulture) + ".json"
            );

            if (eventPost is null)
            {
                return;
            }

            if (Faker.Random.Bool())
            {
                await _CompletePostAsync(storage, blobName, eventPost.ProjectId, _ArchivedAt);
            }
            else
            {
                await _DeleteWorkMarkerAsync(storage, blobName);
            }
        });
    }

    #endregion

    #region Token Paging

    [Fact]
    public virtual async Task token_paging_round_trips_across_serialization()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        const int total = 5;
        var expected = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < total; i++)
        {
            var key = "page/file-" + i.ToString("00", CultureInfo.InvariantCulture) + ".txt";
            expected.Add(key);
            await storage.UploadContentAsync(new BlobLocation(ContainerName, key), "x", AbortToken);
        }

        var seen = await _DrainPagesAsync(storage, "page/", pageSize: 2, maxPages: total + 5);

        // Tolerate the documented duplicate-across-rescan behaviour of emulated cursors (e.g. Redis HSCAN).
        seen.Distinct(StringComparer.Ordinal).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public virtual async Task token_paging_returns_every_key_once_in_ordinal_order_when_uploads_are_unsorted()
    {
        Assert.SkipUnless(
            SupportsOrderedPaging,
            "The backend does not guarantee page-bounded ordinal ordering across continuation tokens."
        );

        await using var storage = GetStorage();
        await ResetAsync(storage);

        const int total = 50;
        const int pageSize = 7;

        string[] keys =
        [
            .. Enumerable
                .Range(0, total)
                .Select(i => "window/file-" + i.ToString("00", CultureInfo.InvariantCulture) + ".txt"),
        ];

        foreach (var index in Enumerable.Range(0, total).Select(i => i * 17 % total))
        {
            await storage.UploadContentAsync(new BlobLocation(ContainerName, keys[index]), "x", AbortToken);
        }

        var seen = await _DrainPagesAsync(storage, "window/", pageSize, maxPages: total, assertPageSize: true);

        seen.Should().Equal(keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public virtual async Task list_rejects_malformed_continuation_token()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await storage.UploadContentAsync(_Loc("page", "seed.txt"), "x", AbortToken);
        var query = new BlobQuery(ContainerName, pageSize: 10, continuationToken: "###not-a-token###");

        var list = () => storage.ListAsync(query, AbortToken).AsTask();

        await list.Should().ThrowAsync<ArgumentException>();
    }

    #endregion

    #region Delete by prefix / glob

    [Fact]
    public virtual async Task delete_by_prefix_removes_only_matching_blobs()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["k"] = "v" };
        await storage.UploadContentAsync(_Loc("keep", "a.txt"), "a", AbortToken);
        await _UploadBytesAsync(storage, _Loc("drop", "b.txt"), "b"u8.ToArray(), metadata);
        await _UploadBytesAsync(storage, _Loc("drop", "nested", "c.txt"), "c"u8.ToArray(), metadata);

        (await storage.DeleteAllAsync(new BlobQuery(ContainerName, "drop/"), AbortToken)).Should().Be(2);

        var remaining = await storage.GetBlobsListAsync(Container);
        remaining.Should().ContainSingle().Which.BlobKey.Should().Be("keep/a.txt");
    }

    [Fact]
    public virtual async Task delete_all_tries_every_blob_and_reports_the_refused_one()
    {
        Assert.SkipUnless(
            SupportsRefusedBlobDelete,
            "The test backend cannot refuse deleting a single blob while leaving sibling blobs deletable."
        );

        await using var storage = GetStorage();
        await ResetAsync(storage);

        // Place the refused blob on the first page (page size 2) inside its own directory so directory-mode refusals
        // leave the other blobs deletable.
        var refused = _Loc("partial", "01-locked", "refused.txt");
        BlobLocation[] deletable =
        [
            _Loc("partial", "00-ok.txt"),
            _Loc("partial", "02-ok.txt"),
            _Loc("partial", "03-ok.txt"),
            _Loc("partial", "04-ok.txt"),
        ];

        await _UploadAllAsync(
            storage,
            (deletable[0], "0"),
            (refused, "locked"),
            (deletable[1], "2"),
            (deletable[2], "3"),
            (deletable[3], "4")
        );

        await using (await RefuseBlobDeleteAsync(refused, AbortToken))
        {
            var act = () =>
                storage.DeleteAllAsync(new BlobQuery(ContainerName, "partial/", pageSize: 2), AbortToken).AsTask();

            var assertion = await act.Should().ThrowAsync<AggregateException>();
            assertion.Which.InnerExceptions.Should().ContainSingle();
            await _AssertExistenceAsync(storage, present: [refused], absent: deletable);
        }

        // Release the lock and verify cleanup succeeds.
        (await storage.DeleteAsync(refused, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task can_delete_entire_folder()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await _UploadAllAsync(
            storage,
            (_Loc("x", "hello.txt"), "hello"),
            (_Loc("x", "nested", "world.csv"), "nested world")
        );

        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(2);
        (await storage.DeleteAllAsync(new BlobQuery(ContainerName, "x/"), AbortToken)).Should().Be(2);
        (await storage.GetBlobsListAsync(Container)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task can_delete_entire_folder_with_wildcard()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await _UploadAllAsync(
            storage,
            (_Loc("x", "hello.txt"), "hello"),
            (_Loc("x", "nested", "world.csv"), "nested world")
        );

        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(2);
        (await storage.GetBlobsListAsync(Container, limit: 1)).Should().ContainSingle();
        (await _GlobListAsync(storage, "x/*")).Should().HaveCount(2);
        (await _GlobListAsync(storage, "x/nested/*")).Should().ContainSingle();
        (await _GlobDeleteAsync(storage, "x/*")).Should().Be(2);
        (await storage.GetBlobsListAsync(Container)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task can_delete_folder_with_multi_folder_wildcards()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        const int filesPerMonth = 2;

        for (var year = 2020; year <= 2021; year++)
        {
            for (var month = 1; month <= 12; month++)
            {
                for (var index = 0; index < filesPerMonth; index++)
                {
                    await storage.UploadContentAsync(
                        new BlobLocation(
                            ContainerName,
                            "archive",
                            $"year-{year.ToString("00", CultureInfo.InvariantCulture)}",
                            $"month-{month.ToString("00", CultureInfo.InvariantCulture)}",
                            $"file-{index.ToString("00", CultureInfo.InvariantCulture)}.txt"
                        ),
                        "hello",
                        AbortToken
                    );
                }
            }
        }

        (await _GlobListAsync(storage, "archive/*")).Should().HaveCount(2 * 12 * filesPerMonth);
        (await _GlobListAsync(storage, "archive/*month-01*")).Should().HaveCount(2 * filesPerMonth);
        (await _GlobListAsync(storage, "archive/year-2020/*month-01*")).Should().HaveCount(filesPerMonth);
        (await _GlobDeleteAsync(storage, "archive/*month-01*")).Should().Be(2 * filesPerMonth);
        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(2 * 11 * filesPerMonth);
    }

    [Fact]
    public virtual async Task can_delete_specific_files()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await _UploadAllAsync(
            storage,
            (_Loc("x", "hello.txt"), "hello"),
            (_Loc("x", "nested", "world.csv"), "nested world"),
            (_Loc("x", "nested", "hello.txt"), "nested hello")
        );

        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(3);
        (await _GlobListAsync(storage, "x/*")).Should().HaveCount(3);
        (await _GlobListAsync(storage, "x/nested/*")).Should().HaveCount(2);
        (await _GlobListAsync(storage, "x/*.txt")).Should().HaveCount(2);

        (await _GlobDeleteAsync(storage, "x/*.txt")).Should().Be(2);

        (await storage.GetBlobsListAsync(Container)).Should().ContainSingle();
        await _AssertExistenceAsync(
            storage,
            present: [_Loc("x", "nested", "world.csv")],
            absent: [_Loc("x", "hello.txt"), _Loc("x", "nested", "hello.txt")]
        );
    }

    [Fact]
    public virtual async Task can_delete_nested_folder()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await _UploadAllAsync(
            storage,
            (_Loc("x", "hello.txt"), "hello"),
            (_Loc("x", "nested", "world.csv"), "nested world"),
            (_Loc("x", "nested", "hello.txt"), "nested hello")
        );

        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(3);
        (await storage.DeleteAllAsync(new BlobQuery(ContainerName, "x/nested/"), AbortToken)).Should().Be(2);
        (await storage.GetBlobsListAsync(Container)).Should().ContainSingle();
        await _AssertExistenceAsync(
            storage,
            present: [_Loc("x", "hello.txt")],
            absent: [_Loc("x", "nested", "hello.txt"), _Loc("x", "nested", "world.csv")]
        );
    }

    [Fact]
    public virtual async Task can_delete_specific_files_in_nested_folder()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await _UploadAllAsync(
            storage,
            (_Loc("x", "hello.txt"), "hello"),
            (_Loc("x", "world.csv"), "world"),
            (_Loc("x", "nested", "world.csv"), "nested world"),
            (_Loc("x", "nested", "hello.txt"), "nested hello"),
            (_Loc("x", "nested", "again.txt"), "nested again")
        );

        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(5);
        (await _GlobListAsync(storage, "x/*")).Should().HaveCount(5);
        (await _GlobListAsync(storage, "x/nested/*")).Should().HaveCount(3);
        (await _GlobListAsync(storage, "x/*.txt")).Should().HaveCount(3);

        (await _GlobDeleteAsync(storage, "x/nested/*.txt")).Should().Be(2);

        (await storage.GetBlobsListAsync(Container)).Should().HaveCount(3);
        await _AssertExistenceAsync(
            storage,
            present: [_Loc("x", "hello.txt"), _Loc("x", "world.csv"), _Loc("x", "nested", "world.csv")],
            absent: [_Loc("x", "nested", "hello.txt"), _Loc("x", "nested", "again.txt")]
        );
    }

    #endregion

    #region Metadata / Move with metadata

    [Fact]
    public virtual async Task metadata_round_trips_and_sidecar_is_hidden()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var location = _Loc("meta", "doc.txt");
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["author"] = "blake",
            ["category"] = "report",
        };
        await _UploadBytesAsync(storage, location, "hello"u8.ToArray(), metadata);

        var info = await storage.GetBlobInfoAsync(location, AbortToken);
        info.Should().NotBeNull();
        info.Metadata.Should().NotBeNull();
        info.Metadata!.Should().ContainKey("author");
        info.Metadata!["author"].Should().Be("blake");
        info.Metadata!["category"].Should().Be("report");

        await using (var download = await storage.OpenReadStreamAsync(location, AbortToken))
        {
            download.Should().NotBeNull();
            download.FileName.Should().Be("meta/doc.txt");
            download.Metadata.Should().NotBeNull();
            download.Metadata!["author"].Should().Be("blake");

            if (download.ContentLength is { } contentLength)
            {
                contentLength.Should().Be(5);
            }
        }

        // Listings never surface a sidecar companion as a blob.
        var listed = await storage.GetBlobsListAsync(Container);
        listed.Should().ContainSingle().Which.BlobKey.Should().Be("meta/doc.txt");
        listed.Should().NotContain(b => b.BlobKey.EndsWith(BlobStorageHelpers.SidecarSuffix, StringComparison.Ordinal));

        // Deleting removes the sidecar; re-uploading without metadata resurrects nothing.
        (await storage.DeleteAsync(location, AbortToken)).Should().BeTrue();
        await _UploadBytesAsync(storage, location, "world"u8.ToArray(), metadata: null);

        var info2 = await storage.GetBlobInfoAsync(location, AbortToken);
        info2.Should().NotBeNull();
        (info2.Metadata is null || info2.Metadata.Count == 0)
            .Should()
            .BeTrue("re-uploading without metadata must not resurrect the deleted sidecar");
    }

    [Fact]
    public virtual async Task list_metadata_is_opt_in()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["author"] = "blake" };
        await _UploadBytesAsync(storage, _Loc("doc.txt"), "payload"u8.ToArray(), metadata);

        var defaultList = await storage.GetBlobsListAsync(new BlobQuery(ContainerName));
        defaultList
            .Should()
            .ContainSingle()
            .Which.Metadata.Should()
            .BeNull("listings omit metadata unless BlobQuery.IncludeMetadata is set");

        var withMetadata = await storage.GetBlobsListAsync(new BlobQuery(ContainerName, includeMetadata: true));
        withMetadata.Should().ContainSingle();
        withMetadata[0].Metadata.Should().NotBeNull();
        withMetadata[0].Metadata!["author"].Should().Be("blake");

        // IncludeMetadata survives continuation-token query cloning across pages.
        await _UploadBytesAsync(storage, _Loc("doc2.txt"), "payload2"u8.ToArray(), metadata);

        List<BlobInfo> streamed = [];
        await foreach (
            var blob in storage.GetBlobsAsync(
                new BlobQuery(ContainerName, pageSize: 1, includeMetadata: true),
                AbortToken
            )
        )
        {
            streamed.Add(blob);
        }

        streamed.Should().HaveCount(2);
        streamed.Should().OnlyContain(blob => blob.Metadata != null && blob.Metadata!["author"] == "blake");
    }

    [Fact]
    public virtual async Task move_relocates_blob_and_metadata()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var source = _Loc("src", "doc.txt");
        var destination = _Loc("dst", "moved.txt");
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["k"] = "v" };
        await _UploadBytesAsync(storage, source, "payload"u8.ToArray(), metadata);

        (await storage.MoveAsync(source, destination, AbortToken)).Should().BeTrue();
        (await storage.ExistsAsync(source, AbortToken)).Should().BeFalse("the source is gone after a move");
        (await storage.ExistsAsync(destination, AbortToken)).Should().BeTrue();
        (await storage.GetBlobContentAsync(destination, AbortToken)).Should().Be("payload");

        var info = await storage.GetBlobInfoAsync(destination, AbortToken);
        info.Should().NotBeNull();
        info.Metadata.Should().NotBeNull();
        info.Metadata!["k"].Should().Be("v");

        // Self-move / self-copy must be a no-op that preserves the blob.
        (await storage.MoveAsync(destination, destination, AbortToken)).Should().BeTrue();
        (await storage.ExistsAsync(destination, AbortToken)).Should().BeTrue("a self-move must not delete the blob");
        (await storage.GetBlobContentAsync(destination, AbortToken)).Should().Be("payload");
        (await storage.CopyAsync(destination, destination, AbortToken)).Should().BeTrue();
        (await storage.GetBlobContentAsync(destination, AbortToken))
            .Should()
            .Be("payload", "a self-copy must not truncate the blob");
    }

    #endregion

    #region Normalization round-trip

    [Fact]
    public virtual async Task normalization_round_trips_through_bulk_and_info()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var container = NormalizationSensitiveContainer;
        var location = new BlobLocation(container, "norm.txt");

        await storage.UploadContentAsync(location, "data", AbortToken);
        (await storage.GetBlobInfoAsync(location, AbortToken)).Should().NotBeNull();

        var results = await storage.BulkDeleteAsync(container, ["norm.txt"], AbortToken);
        results.Should().ContainSingle();
        results[0]
            .Outcome.Should()
            .Be(BlobBulkOutcome.Succeeded, "bulk delete must normalize the container the same way the upload did (H1)");
        (await storage.ExistsAsync(location, AbortToken)).Should().BeFalse();
    }

    #endregion

    #region Bulk operations

    [Fact]
    public virtual async Task bulk_upload_reports_per_blob_results()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await using var stream1 = new MemoryStream("one"u8.ToArray());
        await using var stream2 = new MemoryStream("two"u8.ToArray());
        IReadOnlyCollection<BlobUploadRequest> blobs = [new("one.txt", stream1), new("two.txt", stream2)];

        var results = await storage.BulkUploadAsync(ContainerName, blobs, AbortToken);

        results.Should().HaveCount(2);
        results.Should().OnlyContain(r => r.Outcome == BlobBulkOutcome.Succeeded);
        results.Select(r => r.Path).Should().BeEquivalentTo(["one.txt", "two.txt"]);
        (await storage.GetBlobContentAsync(_Loc("one.txt"), AbortToken)).Should().Be("one");
        (await storage.GetBlobContentAsync(_Loc("two.txt"), AbortToken)).Should().Be("two");
    }

    [Fact]
    public virtual async Task bulk_upload_failure_does_not_abort_batch()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await using var ok1 = new MemoryStream("a"u8.ToArray());
        await using var bad = new MemoryStream("b"u8.ToArray());
        await using var ok2 = new MemoryStream("c"u8.ToArray());
        IReadOnlyCollection<BlobUploadRequest> blobs =
        [
            new("good-1.txt", ok1),
            new("../escape.txt", bad),
            new("good-2.txt", ok2),
        ];

        var results = await storage.BulkUploadAsync(ContainerName, blobs, AbortToken);

        results.Should().HaveCount(3);
        results.Count(r => r.Outcome is BlobBulkOutcome.Succeeded).Should().Be(2);
        results.Count(r => r.IsFailed).Should().Be(1, "a path-traversal entry must fail without aborting the batch");
        (await storage.GetBlobContentAsync(_Loc("good-1.txt"), AbortToken)).Should().Be("a");
        (await storage.GetBlobContentAsync(_Loc("good-2.txt"), AbortToken)).Should().Be("c");
    }

    [Fact]
    public virtual async Task bulk_delete_reports_per_entry_results()
    {
        Assert.SkipUnless(
            SupportsBulkDeleteAbsentReporting,
            "The backend emulator does not distinguish deleting an already-absent blob in a batch."
        );

        await using var storage = GetStorage();
        await ResetAsync(storage);

        await storage.UploadContentAsync(_Loc("present.txt"), "present", AbortToken);

        var results = await storage.BulkDeleteAsync(ContainerName, ["present.txt", "absent.txt"], AbortToken);

        results.Should().HaveCount(2);
        var byPath = results.ToDictionary(r => r.Path, r => r.Outcome, StringComparer.Ordinal);
        byPath["present.txt"].Should().Be(BlobBulkOutcome.Succeeded, "the blob existed and was deleted");
        byPath["absent.txt"].Should().Be(BlobBulkOutcome.NotFound, "the blob did not exist");
        (await storage.ExistsAsync(_Loc("present.txt"), AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task bulk_delete_reports_each_blob_by_identity()
    {
        Assert.SkipUnless(
            SupportsBulkDeleteAbsentReporting,
            "The backend emulator does not distinguish deleting an already-absent blob in a batch."
        );

        await using var storage = GetStorage();
        await ResetAsync(storage);

        const int count = 12;
        var names = new string[count];

        for (var i = 0; i < count; i++)
        {
            names[i] = "entry-" + i.ToString("00", CultureInfo.InvariantCulture) + ".txt";

            if (i % 2 == 0)
            {
                await storage.UploadContentAsync(_Loc(names[i]), "x", AbortToken);
            }
        }

        var results = await storage.BulkDeleteAsync(ContainerName, names, AbortToken);

        results.Should().HaveCount(count);
        var byPath = results.ToDictionary(r => r.Path, r => r.Outcome, StringComparer.Ordinal);

        for (var i = 0; i < count; i++)
        {
            var expected = i % 2 == 0 ? BlobBulkOutcome.Succeeded : BlobBulkOutcome.NotFound;
            byPath.Should().ContainKey(names[i]);
            byPath[names[i]].Should().Be(expected, "result for {0} must reflect whether it existed", names[i]);
        }
    }

    #endregion

    #region Container management capability

    [Fact]
    public virtual async Task container_management_capability_matches_support_flag()
    {
        await using var storage = GetStorage();

        if (!SupportsContainerManagement)
        {
            GetContainerManager().Should().BeNull("the backend does not support container management");
            return;
        }

        var manager = GetContainerManager();
        manager.Should().NotBeNull("SupportsContainerManagement is true");

        await manager.EnsureContainerAsync(ContainerName, AbortToken);
        await manager.EnsureContainerAsync(ContainerName, AbortToken);
        (await manager.ContainerExistsAsync(ContainerName, AbortToken)).Should().BeTrue();

        await ResetAsync(storage);
        await storage.UploadContentAsync(_Loc("ensure.txt"), "ok", AbortToken);
        (await storage.GetBlobContentAsync(_Loc("ensure.txt"), AbortToken)).Should().Be("ok");
    }

    [Fact]
    public virtual async Task container_manager_rejects_traversal_container()
    {
        if (!SupportsContainerManagement)
        {
            GetContainerManager().Should().BeNull("the backend does not support container management");
            return;
        }

        var manager = GetContainerManager();
        manager.Should().NotBeNull("SupportsContainerManagement is true");

        var ensure = () => manager!.EnsureContainerAsync("../escape", AbortToken).AsTask();
        var exists = () => manager!.ContainerExistsAsync("../escape", AbortToken).AsTask();
        var delete = () => manager!.DeleteContainerAsync("../escape", AbortToken).AsTask();

        await ensure.Should().ThrowAsync<ArgumentException>();
        await exists.Should().ThrowAsync<ArgumentException>();
        await delete.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual async Task requires_container_provisioning_reflects_backend_reality()
    {
        await using var storage = GetStorage();

        storage.RequiresContainerProvisioning.Should().Be(ExpectedRequiresContainerProvisioning);

        if (storage.RequiresContainerProvisioning)
        {
            return;
        }

        var container = "lazy-" + Guid.NewGuid().ToString("N");
        var location = new BlobLocation(container, "probe.txt");

        await storage.UploadContentAsync(location, "payload", AbortToken);
        (await storage.GetBlobContentAsync(location, AbortToken)).Should().Be("payload");
        await storage.DeleteAllAsync(new BlobQuery(container), AbortToken);
    }

    #endregion

    #region Empty / missing container (no throw)

    [Fact]
    public virtual async Task operations_on_missing_container_do_not_throw()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        string missingContainer() => Faker.Random.String2(5, 25);
        BlobLocation missingLocation() => new(missingContainer(), Faker.Random.String2(5, 25));

        (string Operation, Func<Task> Action)[] operations =
        [
            ("DeleteAllAsync", async () =>
                _ = await storage.DeleteAllAsync(new BlobQuery(missingContainer()), AbortToken)
            ),
            ("DeleteAsync", async () => _ = await storage.DeleteAsync(missingLocation(), AbortToken)),
            ("BulkDeleteAsync", async () =>
                _ = await storage.BulkDeleteAsync(missingContainer(), [Faker.Random.String2(5, 25)], AbortToken)
            ),
            ("MoveAsync", async () => _ = await storage.MoveAsync(missingLocation(), missingLocation(), AbortToken)),
            ("CopyAsync", async () => _ = await storage.CopyAsync(missingLocation(), missingLocation(), AbortToken)),
            ("ExistsAsync", async () => _ = await storage.ExistsAsync(missingLocation(), AbortToken)),
            ("OpenReadStreamAsync", async () => _ = await storage.OpenReadStreamAsync(missingLocation(), AbortToken)),
            ("GetBlobInfoAsync", async () => _ = await storage.GetBlobInfoAsync(missingLocation(), AbortToken)),
            ("ListAsync", async () => _ = await storage.ListAsync(new BlobQuery(missingContainer()), AbortToken)),
        ];

        foreach (var (operation, action) in operations)
        {
            await action.Should().NotThrowAsync("{0} on a missing container should not throw", operation);
        }
    }

    [Fact]
    public virtual async Task operations_throw_operation_canceled_when_token_is_already_cancelled()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var existing = _Loc("cancel", "existing.txt");
        var occupied = _Loc("cancel", "occupied.txt");
        var missing = _Loc("cancel", "missing.txt");
        var missingContainer = "missing-" + Guid.NewGuid().ToString("N");

        await _UploadAllAsync(storage, (existing, "existing"), (occupied, "occupied"));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var cancelled = cts.Token;

        (string Operation, Func<Task> Action)[] operations = [("UploadAsync", async () =>
            {
                await using var stream = new MemoryStream("x"u8.ToArray());
                await storage.UploadAsync(missing, stream, cancellationToken: cancelled);
            }), ("BulkUploadAsync (non-empty)", async () =>
            {
                await using var stream = new MemoryStream("x"u8.ToArray());
                _ = await storage.BulkUploadAsync(ContainerName, [new("cancel/bulk.txt", stream)], cancelled);
            }), ("BulkUploadAsync (empty)", async () => _ = await storage.BulkUploadAsync(ContainerName, [], cancelled)), ("DeleteAsync", async () => _ = await storage.DeleteAsync(existing, cancelled)), ("BulkDeleteAsync (non-empty)", async () => _ = await storage.BulkDeleteAsync(ContainerName, ["cancel/existing.txt"], cancelled)), ("BulkDeleteAsync (empty)", async () => _ = await storage.BulkDeleteAsync(ContainerName, [], cancelled)), ("DeleteAllAsync", async () => _ = await storage.DeleteAllAsync(Container, cancelled)), ("DeleteAllAsync (missing container)", async () => _ = await storage.DeleteAllAsync(new BlobQuery(missingContainer), cancelled)), ("CopyAsync", async () => _ = await storage.CopyAsync(existing, missing, cancelled)), ("CopyAsync (self)", async () => _ = await storage.CopyAsync(existing, existing, cancelled)), ("MoveAsync", async () => _ = await storage.MoveAsync(existing, missing, cancelled)), ("MoveAsync (occupied)", async () => _ = await storage.MoveAsync(existing, occupied, cancelled)), ("MoveAsync (self)", async () => _ = await storage.MoveAsync(existing, existing, cancelled)), ("ExistsAsync", async () => _ = await storage.ExistsAsync(existing, cancelled)), ("OpenReadStreamAsync", async () => _ = await storage.OpenReadStreamAsync(existing, cancelled)), ("GetBlobInfoAsync (existing)", async () => _ = await storage.GetBlobInfoAsync(existing, cancelled)), ("GetBlobInfoAsync (missing)", async () => _ = await storage.GetBlobInfoAsync(missing, cancelled)), ("ListAsync", async () => _ = await storage.ListAsync(Container, cancelled)), ("ListAsync (missing container)", async () => _ = await storage.ListAsync(new BlobQuery(missingContainer), cancelled))];

        foreach (var (operation, action) in operations)
        {
            await action
                .Should()
                .ThrowAsync<OperationCanceledException>("{0} must honor an already-cancelled token", operation);
        }
    }

    #endregion

    #region Path Traversal & Construction Security Tests

    [Fact]
    public virtual async Task bulk_delete_with_traversal_path_reports_failure()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await storage.UploadContentAsync(_Loc("ok.txt"), "ok", AbortToken);

        var results = await storage.BulkDeleteAsync(ContainerName, ["ok.txt", "../escape.txt"], AbortToken);

        results.Should().HaveCount(2);
        results.Count(r => r.Outcome is BlobBulkOutcome.Succeeded).Should().Be(1, "the valid entry is deleted");
        results.Count(r => r.IsFailed).Should().Be(1, "the path-traversal entry fails without aborting the batch");
    }

    #endregion

    protected async Task ResetAsync(IBlobStorage? storage)
    {
        if (storage is null)
        {
            return;
        }

        var manager = GetContainerManager();

        if (manager is not null)
        {
            await manager.EnsureContainerAsync(ContainerName);
        }

        Logger.LogInformation("Deleting all files...");
        await storage.DeleteAllAsync(Container);

        Logger.LogInformation("Asserting empty files...");
        var list = await storage.GetBlobsListAsync(Container, limit: 10000);

        list.Should().BeEmpty();
    }

    #region Helpers

    /// <summary>A non-seekable body that returns <paramref name="prefix"/> once, then throws <see cref="IOException"/>.</summary>
    protected sealed class FaultingStream(byte[] prefix) : Stream
    {
        private bool _served;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_served)
            {
                throw new IOException("The upload body faulted midway.");
            }

            _served = true;
            var length = Math.Min(buffer.Length, prefix.Length);
            prefix.AsSpan(0, length).CopyTo(buffer);

            return length;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task _UploadBytesAsync(
        IBlobStorage storage,
        BlobLocation location,
        byte[] bytes,
        IReadOnlyDictionary<string, string>? metadata
    )
    {
        await using var stream = new MemoryStream(bytes);
        await storage.UploadAsync(location, stream, metadata: metadata, cancellationToken: AbortToken);
    }

    private static async Task _UploadAllAsync(
        IBlobStorage storage,
        params (BlobLocation Location, string Content)[] files
    )
    {
        foreach (var (location, content) in files)
        {
            await storage.UploadContentAsync(location, content, AbortToken);
        }
    }

    private static void _AssertBlobInfo(
        BlobInfo? fileInfo,
        string blobName,
        string expectedKey,
        DateTimeOffset startTime,
        bool exactKey
    )
    {
        fileInfo.Should().NotBeNull();

        if (exactKey)
        {
            fileInfo.BlobKey.Should().Be(expectedKey);
            fileInfo.Created.Should().BeAfter(DateTimeOffset.MinValue);
        }
        else
        {
            fileInfo.BlobKey.Should().EndWith(expectedKey, "Incorrect file");
            fileInfo.Created.Should().BeOnOrAfter(DateTimeOffset.MinValue);
        }

        fileInfo.Size.Should().BePositive("Should have file size");
        fileInfo.Modified.Offset.Should().Be(TimeSpan.Zero, "Modified is a UTC instant");
        fileInfo
            .Modified.Should()
            .BeOnOrAfter(
                startTime,
                $"File {blobName} modified time {fileInfo.Modified:O} should be newer than the start time {startTime:O}."
            );
    }

    private static async Task _AssertExistenceAsync(IBlobStorage storage, BlobLocation[] present, BlobLocation[] absent)
    {
        foreach (var location in present)
        {
            (await storage.ExistsAsync(location, AbortToken)).Should().BeTrue();
        }

        foreach (var location in absent)
        {
            (await storage.ExistsAsync(location, AbortToken)).Should().BeFalse();
        }
    }

    private async Task<List<string>> _DrainPagesAsync(
        IBlobStorage storage,
        string prefix,
        int pageSize,
        int maxPages,
        bool assertPageSize = false
    )
    {
        List<string> seen = [];
        string? token = null;
        var guard = 0;

        do
        {
            var query = new BlobQuery(ContainerName, prefix: prefix, pageSize: pageSize, continuationToken: token);
            var page = await storage.ListAsync(query, AbortToken);

            if (assertPageSize)
            {
                page.Items.Count.Should().BeLessThanOrEqualTo(pageSize);
            }

            seen.AddRange(page.Items.Select(b => b.BlobKey));
            token = page.ContinuationToken;

            guard++;
            guard.Should().BeLessThanOrEqualTo(maxPages, "token paging must terminate");
        } while (token is not null);

        token.Should().BeNull("the final page returns a null continuation token");

        return seen;
    }

    private async Task<IReadOnlyList<BlobInfo>> _GlobListAsync(IBlobStorage storage, string globPattern)
    {
        List<BlobInfo> files = [];

        await foreach (var blob in storage.GetBlobsAsync(new BlobQuery(ContainerName), globPattern, AbortToken))
        {
            files.Add(blob);
        }

        return files;
    }

    private async Task<int> _GlobDeleteAsync(IBlobStorage storage, string globPattern)
    {
        List<string> keys = [];

        await foreach (var blob in storage.GetBlobsAsync(new BlobQuery(ContainerName), globPattern, AbortToken))
        {
            keys.Add(blob.BlobKey);
        }

        if (keys.Count == 0)
        {
            return 0;
        }

        var results = await storage.BulkDeleteAsync(ContainerName, keys, AbortToken);

        return results.Count(r => r.Outcome is BlobBulkOutcome.Succeeded);
    }

    private async Task _AddWorkMarkerIfNotExistAsync(IBlobStorage storage, string path)
    {
        var marker = _Loc(path + ".x");

        if (!await storage.ExistsAsync(marker, AbortToken))
        {
            await storage.UploadContentAsync(marker, string.Empty, AbortToken);
        }
    }

    private async Task _DeleteWorkMarkerAsync(IBlobStorage storage, string path)
    {
        try
        {
            _ = await storage.DeleteAsync(_Loc(path + ".x"), AbortToken);
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Error deleting work marker {Path}", path);
        }
    }

    private async Task<Post?> _GetPostAndSetWorkMarkAsync(IBlobStorage storage, string path)
    {
        try
        {
            var eventPost = await storage.GetBlobContentAsync<Post?>(_Loc(path), cancellationToken: AbortToken);

            if (eventPost is null)
            {
                return null;
            }

            await _AddWorkMarkerIfNotExistAsync(storage, path);

            return eventPost;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Error retrieving event post data {Path}", path);

            return null;
        }
    }

    private async Task _CompletePostAsync(IBlobStorage storage, string path, string? projectId, DateTime created)
    {
        if (path.StartsWith("archive", StringComparison.Ordinal))
        {
            return;
        }

        var archivePath =
            $"archive/{projectId}/{created.ToString("yy/MM/dd", CultureInfo.InvariantCulture)}/{Path.GetFileName(path)}";

        try
        {
            if (!await storage.MoveAsync(_Loc(path), _Loc(archivePath), AbortToken))
            {
                return;
            }
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Error archiving event post data {Path}", path);

            return;
        }

        await _DeleteWorkMarkerAsync(storage, path);
    }

    private sealed record Post
    {
        public int ApiVersion { get; init; }
        public string? CharSet { get; init; }
        public string? ContentEncoding { get; init; }
        public byte[]? Data { get; init; }
        public string? IpAddress { get; init; }
        public string? MediaType { get; init; }
        public string? ProjectId { get; init; }
        public string? UserAgent { get; init; }
    }

    #endregion
}
