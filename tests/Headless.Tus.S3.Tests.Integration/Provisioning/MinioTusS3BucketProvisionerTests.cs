// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.TestSetup;

namespace Tests.Provisioning;

[Collection<TusS3MinioFixture>]
public sealed class MinioTusS3BucketProvisionerTests(TusS3MinioFixture fixture)
    : TusS3BucketProvisionerTestsBase(fixture);
