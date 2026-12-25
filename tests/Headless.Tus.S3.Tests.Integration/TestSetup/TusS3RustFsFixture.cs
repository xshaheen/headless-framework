// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Tus;
using Microsoft.Extensions.Logging;
using tusdotnet.Interfaces;

namespace Tests.TestSetup;

/// <summary>RustFS, reached as a self-hosted S3-compatible server.</summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class TusS3RustFsFixture
    : HeadlessRustFsFixture,
        ICollectionFixture<TusS3RustFsFixture>,
        ITusConformanceBackend<TusS3Store>,
        IS3TestBackend
{
    private readonly TusS3StoreFactory _stores = new();

    public S3TestClient CreateClient()
    {
        return new S3TestClient(ConnectionString, AccessKey, SecretKey, "us-east-1", TusS3Provider.S3Compatible);
    }

    public Task<TusS3Store> CreateStoreAsync(
        ILoggerFactory loggerFactory,
        TimeProvider? timeProvider,
        ITusFileIdProvider? fileIdProvider,
        CancellationToken cancellationToken
    )
    {
        return _stores.CreateAsync(CreateClient(), loggerFactory, timeProvider, fileIdProvider, cancellationToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _stores.Dispose();
        await base.DisposeAsyncCore();
    }
}
