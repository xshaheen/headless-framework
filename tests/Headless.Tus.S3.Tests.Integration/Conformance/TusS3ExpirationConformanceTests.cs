// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Tests.TestSetup;

namespace Tests.Conformance;

// The shared expiration scenarios, on each backend.

[Collection<TusS3RustFsFixture>]
public sealed class RustFsTusS3ExpirationConformanceTests(TusS3RustFsFixture fixture)
    : TusExpirationConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3ExpirationConformanceTests(TusS3LocalStackFixture fixture)
    : TusExpirationConformanceTestsBase<TusS3Store>(fixture);

// The shared scenarios of a finished upload's removal deadline, on each backend.

[Collection<TusS3RustFsFixture>]
public sealed class RustFsTusS3UploadLifecycleConformanceTests(TusS3RustFsFixture fixture)
    : TusUploadLifecycleConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3UploadLifecycleConformanceTests(TusS3LocalStackFixture fixture)
    : TusUploadLifecycleConformanceTestsBase<TusS3Store>(fixture);
