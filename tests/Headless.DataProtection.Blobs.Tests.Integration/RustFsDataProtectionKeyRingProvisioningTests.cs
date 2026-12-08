// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;

namespace Tests;

[Collection<RustFsFixture>]
public sealed class RustFsDataProtectionKeyRingProvisioningTests(RustFsFixture fixture)
    : DataProtectionKeyRingProvisioningTestsBase
{
    protected override void UseBlobs(HeadlessBlobsSetupBuilder blobs)
    {
        blobs.UseS3Compatible(
            fixture.ConnectionString,
            RustFsFixture.AccessKey,
            RustFsFixture.SecretKey,
            options => options.AllowInsecureHttp = true
        );
    }
}
