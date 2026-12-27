// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Blobs.FileSystem;
using Headless.Serializer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class FileSystemBlobStorageTests : BlobStorageTestsBase
{
    private readonly string _baseDirectoryPath = Directory.CreateTempSubdirectory().FullName;

    private IOptions<FileSystemBlobStorageOptions> _Options =>
        new OptionsWrapper<FileSystemBlobStorageOptions>(
            new FileSystemBlobStorageOptions { BaseDirectoryPath = _baseDirectoryPath }
        );

    protected override IBlobStorage GetStorage()
    {
        return new FileSystemBlobStorage(
            _Options,
            new SystemJsonSerializer(new DefaultJsonOptionsProvider()),
            new CrossOsNamingNormalizer(),
            TimeProvider.System,
            NullLogger<FileSystemBlobStorage>.Instance
        );
    }

    // The file-system backend supports container lifecycle: a top-level container is a directory directly under the
    // base path. The capability is resolved (constructed), never cast from IBlobStorage.
    protected override IBlobContainerManager GetContainerManager()
    {
        return new FileSystemBlobContainerManager(_Options, new CrossOsNamingNormalizer());
    }

    protected override bool SupportsRefusedBlobDelete => !OperatingSystem.IsWindows();

    protected override ValueTask<IAsyncDisposable> RefuseBlobDeleteAsync(
        BlobLocation location,
        CancellationToken cancellationToken
    )
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Directory mode refusal is Unix-only.");
        }

        var (container, key) = BlobLocationResolver.Resolve(location, new CrossOsNamingNormalizer());
        var fullPath = Path.Combine(_baseDirectoryPath, container, key);
        var directory = Path.GetDirectoryName(fullPath)!;
        var originalMode = File.GetUnixFileMode(directory);
        const UnixFileMode readOnlyDirectory =
            UnixFileMode.UserRead
            | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead
            | UnixFileMode.OtherExecute;

        File.SetUnixFileMode(directory, readOnlyDirectory);

        return ValueTask.FromResult<IAsyncDisposable>(new DirectoryModeHandle(directory, originalMode));
    }

    private sealed class DirectoryModeHandle(string directory, UnixFileMode originalMode) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            if (!OperatingSystem.IsWindows() && Directory.Exists(directory))
            {
                File.SetUnixFileMode(directory, originalMode);
            }

            return ValueTask.CompletedTask;
        }
    }

    #region Container management capability

    [Fact]
    public async Task upload_to_missing_container_throws_until_container_manager_ensures_it()
    {
        await using var storage = GetStorage();
        var manager = GetContainerManager();
        var container = "missing-" + Guid.NewGuid().ToString("N");
        var location = new BlobLocation(container, "nested/file.txt");

        var act = async () => await storage.UploadContentAsync(location, "payload", AbortToken);

        await act.Should().ThrowAsync<DirectoryNotFoundException>();
        (await manager.ContainerExistsAsync(container, AbortToken)).Should().BeFalse();

        await manager.EnsureContainerAsync(container, AbortToken);
        await storage.UploadContentAsync(location, "payload", AbortToken);

        (await storage.GetBlobContentAsync(location, AbortToken)).Should().Be("payload");
    }

    [Fact]
    public async Task copy_to_missing_container_throws_instead_of_provisioning_it()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        var source = new BlobLocation(ContainerName, "copy-source.txt");
        await storage.UploadContentAsync(source, "payload", AbortToken);

        var missingContainer = "missing-" + Guid.NewGuid().ToString("N");
        var destination = new BlobLocation(missingContainer, "copy-target.txt");

        var act = async () => await storage.CopyAsync(source, destination, AbortToken);

        // Copy is a data-plane operation: like UploadAsync it must refuse — not silently provision — a destination
        // container that was never ensured through IBlobContainerManager.
        await act.Should().ThrowAsync<DirectoryNotFoundException>();
        Directory.Exists(Path.Combine(_baseDirectoryPath, missingContainer)).Should().BeFalse();
    }

    [Fact]
    public async Task container_manager_rejects_container_that_normalizes_to_storage_root()
    {
        var manager = GetContainerManager();

        Directory.Exists(_baseDirectoryPath).Should().BeTrue();

        var ensure = () => manager.EnsureContainerAsync(":", AbortToken).AsTask();
        var exists = () => manager.ContainerExistsAsync(":", AbortToken).AsTask();
        var delete = () => manager.DeleteContainerAsync(":", AbortToken).AsTask();

        await ensure.Should().ThrowAsync<ArgumentException>();
        await exists.Should().ThrowAsync<ArgumentException>();
        await delete.Should().ThrowAsync<ArgumentException>();

        Directory.Exists(_baseDirectoryPath).Should().BeTrue();
    }

    #endregion

    #region File-system specific behavior

    [Fact]
    public async Task directories_are_never_returned_in_listings_or_blob_info()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        // An empty directory under the container is a backing-store artifact, never a listable blob.
        var emptyDirectory = Path.Combine(_baseDirectoryPath, ContainerName, "EmptyDirectory");
        Directory.CreateDirectory(emptyDirectory);

        (await storage.GetBlobsListAsync(Container, cancellationToken: AbortToken)).Should().BeEmpty();
        (await storage.GetBlobInfoAsync(new BlobLocation(ContainerName, "EmptyDirectory"), AbortToken))
            .Should()
            .BeNull("a directory is not a blob");

        // A nested file is listed by its key; the directory that holds it is not a separate entry.
        await storage.UploadContentAsync(new BlobLocation(ContainerName, "folder", "file.txt"), "x", AbortToken);

        var listed = await storage.GetBlobsListAsync(Container, cancellationToken: AbortToken);
        listed.Should().ContainSingle();
        listed[0].BlobKey.Should().Be("folder/file.txt");
    }

    [Fact]
    public async Task should_scope_list_and_delete_all_to_the_prefix_directory_when_the_prefix_names_one()
    {
        // given
        await using var storage = GetStorage();
        await ResetAsync(storage);
        await storage.UploadContentAsync(new BlobLocation(ContainerName, "reports", "2026", "a.txt"), "a", AbortToken);
        await storage.UploadContentAsync(new BlobLocation(ContainerName, "reports", "2025", "b.txt"), "b", AbortToken);
        await storage.UploadContentAsync(new BlobLocation(ContainerName, "other", "c.txt"), "c", AbortToken);

        // when
        var partialSegment = await storage.GetBlobsListAsync(
            new BlobQuery(ContainerName, "reports/202"),
            cancellationToken: AbortToken
        );
        var missingDirectory = await storage.GetBlobsListAsync(
            new BlobQuery(ContainerName, "missing/"),
            cancellationToken: AbortToken
        );
        var deleted = await storage.DeleteAllAsync(new BlobQuery(ContainerName, "reports/2026/"), AbortToken);

        // then
        partialSegment.Select(x => x.BlobKey).Should().Equal("reports/2025/b.txt", "reports/2026/a.txt");
        missingDirectory.Should().BeEmpty();
        deleted.Should().Be(1);
        (await storage.GetBlobsListAsync(Container, cancellationToken: AbortToken))
            .Select(x => x.BlobKey)
            .Should()
            .Equal("other/c.txt", "reports/2025/b.txt");
    }

    [Fact]
    public async Task should_match_the_prefix_directory_ordinally_when_the_file_system_ignores_case()
    {
        // given - on a case-insensitive file system "Reports/" would open "reports"; keys still compare ordinally
        await using var storage = GetStorage();
        await ResetAsync(storage);
        await storage.UploadContentAsync(new BlobLocation(ContainerName, "reports", "a.txt"), "a", AbortToken);

        // when
        var listed = await storage.GetBlobsListAsync(
            new BlobQuery(ContainerName, "Reports/"),
            cancellationToken: AbortToken
        );
        var deleted = await storage.DeleteAllAsync(new BlobQuery(ContainerName, "Reports/"), AbortToken);

        // then
        listed.Should().BeEmpty();
        deleted.Should().Be(0);
        (await storage.GetBlobsListAsync(Container, cancellationToken: AbortToken)).Should().ContainSingle();
    }

    [Fact]
    public async Task delete_all_preserves_container_directory()
    {
        await using var storage = GetStorage();
        await ResetAsync(storage);

        await storage.UploadContentAsync(new BlobLocation(ContainerName, "sub", "a.txt"), "a", AbortToken);

        var containerDirectory = Path.Combine(_baseDirectoryPath, ContainerName);
        Directory.Exists(containerDirectory).Should().BeTrue();

        await storage.DeleteAllAsync(Container, AbortToken);

        // DeleteAll is a data-plane operation: it removes blobs (and their sidecars), not the container itself.
        // Container lifecycle belongs to FileSystemBlobContainerManager, so the container root survives a delete-all.
        Directory.Exists(containerDirectory).Should().BeTrue();
        (await storage.GetBlobsListAsync(Container, cancellationToken: AbortToken)).Should().BeEmpty();
    }

    #endregion

    #region Atomic replace

    [Fact]
    public async Task should_read_the_previous_blob_while_an_overwrite_is_streaming()
    {
        // given: an overwrite whose body has started but not finished
        await using var storage = GetStorage();
        await ResetAsync(storage);
        var location = new BlobLocation(ContainerName, "live.txt");
        await storage.UploadContentAsync(location, "original", AbortToken);

        await using var body = new GatedStream("replacement"u8.ToArray());
        var upload = storage.UploadAsync(location, body, cancellationToken: AbortToken).AsTask();
        await body.FirstReadServed.WaitAsync(AbortToken).Bounded();

        // when
        var duringWrite = await storage.GetBlobContentAsync(location, AbortToken);
        body.Release();
        await upload;

        // then
        duringWrite.Should().Be("original");
        (await storage.GetBlobContentAsync(location, AbortToken)).Should().Be("replacement");
        Directory
            .EnumerateFiles(Path.Combine(_baseDirectoryPath, ContainerName))
            .Select(Path.GetFileName)
            .Should()
            .BeEquivalentTo("live.txt", "live.txt" + BlobStorageHelpers.SidecarSuffix);
    }

    [Fact]
    public async Task should_leave_no_temporary_file_when_an_overwrite_is_cancelled()
    {
        // given
        await using var storage = GetStorage();
        await ResetAsync(storage);
        var location = new BlobLocation(ContainerName, "cancelled.txt");
        await storage.UploadContentAsync(location, "original", AbortToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await using var body = new GatedStream("replacement"u8.ToArray());
        var upload = storage.UploadAsync(location, body, cancellationToken: cancellation.Token).AsTask();
        await body.FirstReadServed.WaitAsync(AbortToken).Bounded();

        // when
        await cancellation.CancelAsync();
        var act = async () => await upload;

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await storage.GetBlobContentAsync(location, AbortToken)).Should().Be("original");
        Directory
            .EnumerateFiles(Path.Combine(_baseDirectoryPath, ContainerName))
            .Select(Path.GetFileName)
            .Should()
            .BeEquivalentTo("cancelled.txt", "cancelled.txt" + BlobStorageHelpers.SidecarSuffix);
    }

    [Fact]
    public async Task should_drop_the_destination_metadata_when_copying_a_blob_without_a_sidecar()
    {
        // given: a source written out-of-band (no sidecar) and a destination that carries metadata
        await using var storage = GetStorage();
        await ResetAsync(storage);
        var destination = new BlobLocation(ContainerName, "copy-target.txt");
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["version"] = "1" };

        await using (var body = new MemoryStream("original"u8.ToArray()))
        {
            await storage.UploadAsync(destination, body, metadata: metadata, cancellationToken: AbortToken);
        }

        var containerDirectory = Path.Combine(_baseDirectoryPath, ContainerName);
        await File.WriteAllTextAsync(Path.Combine(containerDirectory, "copy-source.txt"), "replacement", AbortToken);

        // when
        var copied = await storage.CopyAsync(
            new BlobLocation(ContainerName, "copy-source.txt"),
            destination,
            AbortToken
        );

        // then
        copied.Should().BeTrue();
        (await storage.GetBlobContentAsync(destination, AbortToken)).Should().Be("replacement");
        (await storage.GetBlobInfoAsync(destination, AbortToken))!.Metadata.Should().BeNull();
        Directory
            .EnumerateFiles(containerDirectory)
            .Select(Path.GetFileName)
            .Should()
            .BeEquivalentTo("copy-source.txt", "copy-target.txt");
    }

    [Fact]
    public async Task should_keep_the_previous_blob_and_metadata_when_a_copy_faults_midway()
    {
        // given: a destination with its own content and metadata, and a source whose sidecar cannot be read
        await using var storage = GetStorage();
        await ResetAsync(storage);
        var source = new BlobLocation(ContainerName, "copy-source.txt");
        var destination = new BlobLocation(ContainerName, "copy-target.txt");
        var sourceMetadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["version"] = "2" };
        var destinationMetadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["version"] = "1" };

        await using (var body = new MemoryStream("replacement"u8.ToArray()))
        {
            await storage.UploadAsync(source, body, metadata: sourceMetadata, cancellationToken: AbortToken);
        }

        await using (var body = new MemoryStream("original"u8.ToArray()))
        {
            await storage.UploadAsync(destination, body, metadata: destinationMetadata, cancellationToken: AbortToken);
        }

        var containerDirectory = Path.Combine(_baseDirectoryPath, ContainerName);
        var sourceSidecar = Path.Combine(containerDirectory, "copy-source.txt" + BlobStorageHelpers.SidecarSuffix);

        // An exclusive handle makes every other open fail, including a root process's, once the content is copied.
        var act = async () => await storage.CopyAsync(source, destination, AbortToken);

        await using (new FileStream(sourceSidecar, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // when
            await act.Should().ThrowAsync<IOException>();
        }

        // then
        (await storage.GetBlobContentAsync(destination, AbortToken)).Should().Be("original");
        (await storage.GetBlobInfoAsync(destination, AbortToken))!.Metadata.Should().Contain("version", "1");
        Directory
            .EnumerateFiles(containerDirectory)
            .Select(Path.GetFileName)
            .Should()
            .BeEquivalentTo(
                "copy-source.txt",
                "copy-source.txt" + BlobStorageHelpers.SidecarSuffix,
                "copy-target.txt",
                "copy-target.txt" + BlobStorageHelpers.SidecarSuffix
            );
    }

    /// <summary>
    /// A non-seekable body that returns its bytes on the first read, then holds the second read until
    /// <see cref="Release"/> is called or the read is cancelled.
    /// </summary>
    private sealed class GatedStream(byte[] content) : Stream
    {
        private readonly TaskCompletionSource _firstReadServed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private bool _served;

        public Task FirstReadServed => _firstReadServed.Task;

        public void Release()
        {
            _released.TrySetResult();
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (!_served)
            {
                _served = true;
                content.CopyTo(buffer);
                _firstReadServed.TrySetResult();

                return content.Length;
            }

            await _released.Task.WaitAsync(cancellationToken);

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    #endregion
}
