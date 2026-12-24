// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.TestSetup;

namespace Tests.Probes;

[Collection<TusS3RustFsFixture>]
public sealed class RustFsS3CapabilityProbeTests(TusS3RustFsFixture fixture) : S3CapabilityProbeTestsBase
{
    protected override S3TestClient CreateClient() => fixture.CreateClient();
}
