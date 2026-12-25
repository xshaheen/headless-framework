// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Tests.TestSetup;

namespace Tests.Flows;

[Collection<TusAzureFixture>]
public sealed class ExpirationCleanupTests(TusAzureFixture fixture)
    : TusExpirationConformanceTestsBase<TusAzureStore>(fixture);

[Collection<TusAzureFixture>]
public sealed class UploadLifecycleTests(TusAzureFixture fixture)
    : TusUploadLifecycleConformanceTestsBase<TusAzureStore>(fixture);

[Collection<TusAzureFixture>]
public sealed class UploadClaimTests(TusAzureFixture fixture)
    : TusUploadClaimConformanceTestsBase<TusAzureStore>(fixture);
