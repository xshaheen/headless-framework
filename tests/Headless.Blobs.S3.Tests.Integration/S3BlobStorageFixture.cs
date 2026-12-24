// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Testcontainers.LocalStack;

namespace Tests;

[CollectionDefinition]
public sealed class S3BlobStorageFixture : HeadlessLocalStackFixture, ICollectionFixture<S3BlobStorageFixture>
{
    protected override LocalStackBuilder Configure()
    {
        return base.Configure().WithEnvironment("SERVICES", "s3").WithEnvironment("DEBUG", "1");
    }
}
