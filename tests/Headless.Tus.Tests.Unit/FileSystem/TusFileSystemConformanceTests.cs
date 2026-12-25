// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Microsoft.Extensions.Logging;
using tusdotnet.Interfaces;

namespace Tests.FileSystem;

/// <summary>
/// Stores over one temporary folder for a test class, removed when the class ends. The folder stands in for the
/// volume a deployment provisions, so every store of the class shares it as the nodes of one deployment would.
/// </summary>
public sealed class TusFileSystemBackend : ITusConformanceBackend<TusFileSystemStore>, IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("headless-tus-fs-");
    private readonly List<TusFileSystemStore> _stores = [];

    public Task<TusFileSystemStore> CreateStoreAsync(
        ILoggerFactory loggerFactory,
        TimeProvider? timeProvider,
        ITusFileIdProvider? fileIdProvider,
        CancellationToken cancellationToken
    )
    {
        var store = new TusFileSystemStore(
            new TusFileSystemStoreOptions { BaseDirectoryPath = _root.FullName },
            fileIdProvider: fileIdProvider,
            loggerFactory: loggerFactory,
            timeProvider: timeProvider
        );

        lock (_stores)
        {
            _stores.Add(store);
        }

        return Task.FromResult(store);
    }

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        _root.Delete(recursive: true);
    }
}

// The shared store scenarios, over a local folder.

public sealed class TusFileSystemStoreConformanceTests(TusFileSystemBackend backend)
    : TusStoreConformanceTestsBase<TusFileSystemStore>(backend),
        IClassFixture<TusFileSystemBackend>
{
    // Not supported by this store: tusdotnet's disk store keeps the bytes of a disconnected request only once
    // tusdotnet's own disconnect guard has ended the request body, which it does for every request it serves. A raw
    // body that throws instead, as this scenario's does, loses the bytes still in the write buffer. Wrapping the body
    // in the store would hide the checksum tusdotnet attaches to it.
#pragma warning disable xUnit1004 // The skip records a scenario this store does not support, as the conformance suites require.
    [Fact(Skip = "TusDiskStore relies on tusdotnet's disconnect guard to end a request body")] // skip: tusdotnet-disconnect-guard
    public override Task should_persist_received_bytes_when_client_disconnects_mid_stream() =>
        base.should_persist_received_bytes_when_client_disconnects_mid_stream();
#pragma warning restore xUnit1004
}

public sealed class TusFileSystemProtocolConformanceTests(TusFileSystemBackend backend)
    : TusProtocolConformanceTestsBase<TusFileSystemStore>(backend),
        IClassFixture<TusFileSystemBackend>;

public sealed class TusFileSystemUploadFlowConformanceTests(TusFileSystemBackend backend)
    : TusUploadFlowConformanceTestsBase<TusFileSystemStore>(backend),
        IClassFixture<TusFileSystemBackend>;

public sealed class TusFileSystemExpirationConformanceTests(TusFileSystemBackend backend)
    : TusExpirationConformanceTestsBase<TusFileSystemStore>(backend),
        IClassFixture<TusFileSystemBackend>;

public sealed class TusFileSystemConcatenationConformanceTests(TusFileSystemBackend backend)
    : TusConcatenationConformanceTestsBase<TusFileSystemStore>(backend),
        IClassFixture<TusFileSystemBackend>;

public sealed class TusFileSystemUploadLifecycleConformanceTests(TusFileSystemBackend backend)
    : TusUploadLifecycleConformanceTestsBase<TusFileSystemStore>(backend),
        IClassFixture<TusFileSystemBackend>;

public sealed class TusFileSystemUploadClaimConformanceTests(TusFileSystemBackend backend)
    : TusUploadClaimConformanceTestsBase<TusFileSystemStore>(backend),
        IClassFixture<TusFileSystemBackend>;
