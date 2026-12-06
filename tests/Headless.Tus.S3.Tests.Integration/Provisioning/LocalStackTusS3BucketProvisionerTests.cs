// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.TestSetup;

namespace Tests.Provisioning;

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackTusS3BucketProvisionerTests(TusS3LocalStackFixture fixture)
    : TusS3BucketProvisionerTestsBase(fixture);
