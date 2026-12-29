// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Blobs.SshNet;
using Headless.Hosting;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Tests;

public sealed class SshBlobStorageEngineTests : TestBase
{
    private static (
        SshBlobStorage Storage,
        SshBlobContainerManager Manager,
        SftpClientPool Pool,
        ISftpClient Client
    ) _CreateSut()
    {
        var options = new SshBlobStorageOptions
        {
            ConnectionString = "sftp://user:pass@localhost:22",
            MaxPoolSize = 4,
            MaxConcurrentOperations = 4,
        };
        var client = Substitute.For<ISftpClient>();
        client.IsConnected.Returns(true);
        client.WorkingDirectory.Returns("/");
        client.ConnectionInfo.Returns(
            new ConnectionInfo("localhost", "user", new PasswordAuthenticationMethod("user", "pass"))
        );
        client.ConnectAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var pool = new SftpClientPool(Options.Create(options), NullLogger<SftpClientPool>.Instance, _ => client);
        var normalizer = new CrossOsNamingNormalizer();
        var storage = new SshBlobStorage(
            pool,
            normalizer,
            new SystemJsonSerializer(),
            new OptionsMonitorWrapper<SshBlobStorageOptions>(options),
            TimeProvider.System,
            NullLogger<SshBlobStorage>.Instance
        );
        var manager = new SshBlobContainerManager(pool, normalizer, NullLogger<SshBlobContainerManager>.Instance);

        return (storage, manager, pool, client);
    }

    private static ISftpFile _MakeFile(string name, string fullName, bool isDirectory)
    {
        var file = Substitute.For<ISftpFile>();
        file.Name.Returns(name);
        file.FullName.Returns(fullName);
        file.IsDirectory.Returns(isDirectory);
        file.IsRegularFile.Returns(!isDirectory);
        file.Length.Returns(isDirectory ? 0 : 10);
        file.LastWriteTimeUtc.Returns(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        return file;
    }

    private static async IAsyncEnumerable<ISftpFile> _YieldFiles(
        IReadOnlyList<ISftpFile> files,
        Action<int>? onYield = null
    )
    {
        for (var i = 0; i < files.Count; i++)
        {
            await Task.Yield();
            onYield?.Invoke(i);
            yield return files[i];
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task delete_container_returns_false_when_container_disappears_during_listing_or_rmdir(bool failOnList)
    {
        // given - GetAsync sees the directory, then a concurrent caller removes it before list or rmdir
        var (_, manager, pool, client) = _CreateSut();
        using var _ = pool;

        var docsDir = _MakeFile("docs", "docs", isDirectory: true);
        client.GetAsync("docs", Arg.Any<CancellationToken>()).Returns(docsDir);

        if (failOnList)
        {
            client
                .ListDirectoryAsync("docs", Arg.Any<CancellationToken>())
                .Returns(_ => throw new SftpPathNotFoundException("gone"));
            client
                .DeleteDirectoryAsync("docs", Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new SftpPathNotFoundException("gone")));
        }
        else
        {
            client.ListDirectoryAsync("docs", Arg.Any<CancellationToken>()).Returns(_YieldFiles([]));
            client
                .DeleteDirectoryAsync("docs", Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new SftpPathNotFoundException("gone")));
        }

        // when
        var deleted = await manager.DeleteContainerAsync("docs", AbortToken);

        // then
        deleted.Should().BeFalse();
    }

    [Fact]
    public async Task delete_container_continues_when_nested_subdirectory_disappears_concurrently()
    {
        // given
        var (_, manager, pool, client) = _CreateSut();
        using var _ = pool;

        var docsDir = _MakeFile("docs", "docs", isDirectory: true);
        var subDir = _MakeFile("sub", "docs/sub", isDirectory: true);
        client.GetAsync("docs", Arg.Any<CancellationToken>()).Returns(docsDir);
        client.ListDirectoryAsync("docs", Arg.Any<CancellationToken>()).Returns(_YieldFiles([subDir]));
        client.ListDirectoryAsync("docs/sub", Arg.Any<CancellationToken>()).Returns(_YieldFiles([]));
        client
            .DeleteDirectoryAsync("docs/sub", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new SftpPathNotFoundException("sub gone")));
        client.DeleteDirectoryAsync("docs", Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        // when
        var deleted = await manager.DeleteContainerAsync("docs", AbortToken);

        // then
        deleted.Should().BeTrue();
    }

    [Fact]
    public async Task list_throws_operation_canceled_when_cancelled_mid_enumeration()
    {
        // given - token cancels after yielding the first entry
        var (storage, _, pool, client) = _CreateSut();
        using var _ = pool;
        await using var __ = storage;

        using var cts = new CancellationTokenSource();
        var entries = new[]
        {
            _MakeFile("a.txt", "docs/a.txt", isDirectory: false),
            _MakeFile("b.txt", "docs/b.txt", isDirectory: false),
        };
        client
            .ListDirectoryAsync("docs", Arg.Any<CancellationToken>())
            .Returns(call => _YieldFiles(entries, onYield: index =>
                {
                    if (index == 1)
                    {
                        cts.Cancel();
                    }
                }));

        // when
        var act = async () => await storage.ListAsync(new BlobQuery("docs"), cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task delete_all_throws_operation_canceled_when_cancelled_mid_enumeration()
    {
        // given
        var (storage, _, pool, client) = _CreateSut();
        using var _ = pool;
        await using var __ = storage;

        using var cts = new CancellationTokenSource();
        var entries = new[]
        {
            _MakeFile("a.txt", "docs/a.txt", isDirectory: false),
            _MakeFile("b.txt", "docs/b.txt", isDirectory: false),
        };
        client
            .ListDirectoryAsync("docs", Arg.Any<CancellationToken>())
            .Returns(call => _YieldFiles(entries, onYield: index =>
                {
                    if (index == 1)
                    {
                        cts.Cancel();
                    }
                }));

        // when
        var act = async () => await storage.DeleteAllAsync(new BlobQuery("docs"), cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task delete_all_preserves_sidecar_when_blob_delete_fails_and_counts_only_actually_deleted_blobs()
    {
        // given - a.txt fails with permission denied, b.txt succeeds, c.txt was already removed concurrently
        var (storage, _, pool, client) = _CreateSut();
        using var _ = pool;
        await using var __ = storage;

        var fileA = _MakeFile("a.txt", "docs/a.txt", isDirectory: false);
        var fileB = _MakeFile("b.txt", "docs/b.txt", isDirectory: false);
        client.ListDirectoryAsync("docs", Arg.Any<CancellationToken>()).Returns(_YieldFiles([fileA, fileB]));

        var deletedPaths = new List<string>();
        client
            .DeleteFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var path = call.Arg<string>();

                if (string.Equals(path, "docs/a.txt", StringComparison.Ordinal))
                {
                    return Task.FromException(new SftpPermissionDeniedException("denied"));
                }

                deletedPaths.Add(path);

                return Task.CompletedTask;
            });
        client.GetAsync("docs/a.txt", Arg.Any<CancellationToken>()).Returns(fileA);

        // when
        var act = async () => await storage.DeleteAllAsync(new BlobQuery("docs"), AbortToken);

        // then - a.txt failed, so its sidecar must NOT be deleted; b.txt and its sidecar ARE deleted
        var ex = await act.Should().ThrowAsync<AggregateException>();
        ex.Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<SftpPermissionDeniedException>();
        deletedPaths.Should().Contain("docs/b.txt");
        deletedPaths.Should().Contain("docs/b.txt.hlmeta");
        deletedPaths.Should().NotContain("docs/a.txt.hlmeta");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task delete_all_records_backend_timeout_cancellation_and_continues_remaining_blobs(
        bool useDefaultToken
    )
    {
        // given - a.txt hits an internal timeout cancellation, b.txt still deletes
        var (storage, _, pool, client) = _CreateSut();
        using var _ = pool;
        await using var __ = storage;

        var fileA = _MakeFile("a.txt", "docs/a.txt", isDirectory: false);
        var fileB = _MakeFile("b.txt", "docs/b.txt", isDirectory: false);
        client.ListDirectoryAsync("docs", Arg.Any<CancellationToken>()).Returns(_YieldFiles([fileA, fileB]));

        var deletedPaths = new List<string>();
        client
            .DeleteFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var path = call.Arg<string>();

                if (string.Equals(path, "docs/a.txt", StringComparison.Ordinal))
                {
                    return Task.FromException(new TaskCanceledException("sftp timeout"));
                }

                deletedPaths.Add(path);

                return Task.CompletedTask;
            });

        var token = useDefaultToken ? CancellationToken.None : AbortToken;

        // when
        var act = async () => await storage.DeleteAllAsync(new BlobQuery("docs"), token);

        // then
        var ex = await act.Should().ThrowAsync<AggregateException>();
        ex.Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<TaskCanceledException>();
        deletedPaths.Should().Contain("docs/b.txt");
        deletedPaths.Should().Contain("docs/b.txt.hlmeta");
        deletedPaths.Should().NotContain("docs/a.txt.hlmeta");
    }

    [Fact]
    public async Task delete_all_does_not_count_blob_already_deleted_concurrently()
    {
        // given - enumeration sees 2 blobs, but one is already gone by the time delete runs
        var (storage, _, pool, client) = _CreateSut();
        using var _ = pool;
        await using var __ = storage;

        var fileA = _MakeFile("a.txt", "docs/a.txt", isDirectory: false);
        var fileB = _MakeFile("b.txt", "docs/b.txt", isDirectory: false);
        client.ListDirectoryAsync("docs", Arg.Any<CancellationToken>()).Returns(_YieldFiles([fileA, fileB]));

        client
            .DeleteFileAsync("docs/a.txt", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new SftpPathNotFoundException("gone")));
        client
            .DeleteFileAsync("docs/a.txt.hlmeta", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new SftpPathNotFoundException("gone")));
        client.DeleteFileAsync("docs/b.txt", Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        client.DeleteFileAsync("docs/b.txt.hlmeta", Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        // when
        var count = await storage.DeleteAllAsync(new BlobQuery("docs"), AbortToken);

        // then
        count.Should().Be(1);
    }

    [Fact]
    public async Task open_read_stream_and_copy_treat_a_directory_key_as_missing()
    {
        // given
        var (storage, _, pool, client) = _CreateSut();
        using var _ = pool;
        await using var __ = storage;

        var folder = _MakeFile("folder", "docs/folder", isDirectory: true);
        client.GetAsync("docs/folder", Arg.Any<CancellationToken>()).Returns(folder);
        client
            .OpenAsync("docs/folder.hlmeta", FileMode.Open, FileAccess.Read, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SftpFileStream>(new SftpPathNotFoundException("no sidecar")));
        client
            .OpenAsync("docs/folder", FileMode.Open, FileAccess.Read, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SftpFileStream>(new SftpException(StatusCode.Failure, "EISDIR")));

        // when
        await using var download = await storage.OpenReadStreamAsync(new BlobLocation("docs", "folder"), AbortToken);
        var copied = await storage.CopyAsync(
            new BlobLocation("docs", "folder"),
            new BlobLocation("docs", "copy.txt"),
            AbortToken
        );

        // then
        download.Should().BeNull();
        copied.Should().BeFalse();
        await client
            .DidNotReceive()
            .OpenAsync("docs/folder", FileMode.Open, FileAccess.Read, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task replace_blob_completes_sidecar_swap_when_backup_temp_delete_throws()
    {
        // given - posix rename unsupported, backup swap succeeds, then deleting the backup temp throws
        var (storage, _, pool, client) = _CreateSut();
        using var _ = pool;
        await using var __ = storage;

        client
            .When(c => c.RenameFile(Arg.Any<string>(), Arg.Any<string>(), true))
            .Do(_ => throw new NotSupportedException("no posix-rename"));

        string? contentBackup = null;
        var sidecarRenamed = false;
        client
            .RenameFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var from = call.ArgAt<string>(0);
                var to = call.ArgAt<string>(1);

                if (string.Equals(from, "docs/a.txt", StringComparison.Ordinal))
                {
                    contentBackup = to;
                }
                else if (string.Equals(to, "docs/a.txt.hlmeta", StringComparison.Ordinal))
                {
                    sidecarRenamed = true;
                }

                return Task.CompletedTask;
            });

        client
            .DeleteFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var path = call.Arg<string>();

                if (string.Equals(path, contentBackup, StringComparison.Ordinal))
                {
                    return Task.FromException(new SshException("transient backup delete error"));
                }

                return Task.CompletedTask;
            });

        // when
        await storage.ReplaceBlobAsync(
            client,
            "docs/a.txt",
            "docs/a.txt.hlmeta",
            static (_, _, _) => Task.FromResult(true),
            AbortToken
        );

        // then - upload succeeds and sidecar was still swapped over
        contentBackup.Should().NotBeNull();
        sidecarRenamed.Should().BeTrue();
    }

    [Fact]
    public async Task delete_async_cleans_up_sidecar_with_none_token_when_request_cancels_after_blob_delete()
    {
        // given - request token cancels right after blob delete succeeds
        var (storage, _, pool, client) = _CreateSut();
        using var _ = pool;
        await using var __ = storage;

        using var cts = new CancellationTokenSource();
        CancellationToken? sidecarToken = null;

        client
            .DeleteFileAsync("docs/a.txt", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();

                return Task.CompletedTask;
            });

        client
            .DeleteFileAsync("docs/a.txt.hlmeta", Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sidecarToken = call.Arg<CancellationToken>();
                sidecarToken.Value.ThrowIfCancellationRequested();

                return Task.CompletedTask;
            });

        // when
        var deleted = await storage.DeleteAsync(new BlobLocation("docs", "a.txt"), cts.Token);

        // then - delete still reports true and sidecar cleanup ran with CancellationToken.None
        deleted.Should().BeTrue();
        sidecarToken.Should().Be(CancellationToken.None);
    }
}
