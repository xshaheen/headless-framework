// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Tests.TestSetup;

namespace Tests.Conformance;

// The shared tus conformance scenarios the S3 store supports so far, on each backend. Scenarios that terminate, sweep,
// or concatenate join as the store gains those operations.

[Collection<TusS3RustFsFixture>]
public sealed class RustFsTusS3StoreConformanceTests(TusS3RustFsFixture fixture)
    : TusStoreConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3StoreConformanceTests(TusS3LocalStackFixture fixture)
    : TusStoreConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3RustFsFixture>]
public sealed class RustFsTusS3ProtocolConformanceTests(TusS3RustFsFixture fixture)
    : TusProtocolConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3ProtocolConformanceTests(TusS3LocalStackFixture fixture)
    : TusProtocolConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3RustFsFixture>]
public sealed class RustFsTusS3UploadFlowConformanceTests(TusS3RustFsFixture fixture)
    : TusUploadFlowConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3UploadFlowConformanceTests(TusS3LocalStackFixture fixture)
    : TusUploadFlowConformanceTestsBase<TusS3Store>(fixture);
