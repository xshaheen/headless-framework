// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Tests.TestSetup;

namespace Tests.Conformance;

// The shared concatenation scenarios, on each backend.

[Collection<TusS3RustFsFixture>]
public sealed class RustFsTusS3ConcatenationConformanceTests(TusS3RustFsFixture fixture)
    : TusConcatenationConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3ConcatenationConformanceTests(TusS3LocalStackFixture fixture)
    : TusConcatenationConformanceTestsBase<TusS3Store>(fixture);
