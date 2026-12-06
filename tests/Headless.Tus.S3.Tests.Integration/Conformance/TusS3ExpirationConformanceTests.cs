// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Tests.TestSetup;

namespace Tests.Conformance;

// The shared expiration scenarios, on each backend.

[Collection<TusS3MinioFixture>]
public sealed class MinioTusS3ExpirationConformanceTests(TusS3MinioFixture fixture)
    : TusExpirationConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3ExpirationConformanceTests(TusS3LocalStackFixture fixture)
    : TusExpirationConformanceTestsBase<TusS3Store>(fixture);
