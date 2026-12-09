// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.TestSetup;

namespace Tests.Conformance;

// The shared upload endpoint scenarios over the S3 store an application registers through UseS3, on each backend.

[Collection<TusS3RustFsFixture>]
public sealed class RustFsTusS3UploadLayerConformanceTests(TusS3RustFsFixture fixture)
    : TusUploadLayerConformanceTestsBase(() => new TusS3UploadLayerBackend(fixture));

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3UploadLayerConformanceTests(TusS3LocalStackFixture fixture)
    : TusUploadLayerConformanceTestsBase(() => new TusS3UploadLayerBackend(fixture));
