// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.TestSetup;

namespace Tests.Provisioning;

[Collection<TusS3RustFsFixture>]
public sealed class RustFsTusS3BucketProvisionerTests(TusS3RustFsFixture fixture)
    : TusS3BucketProvisionerTestsBase(fixture);
