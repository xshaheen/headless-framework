// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.TestSetup;

namespace Tests.Probes;

[Collection<TusS3MinioFixture>]
public sealed class MinioS3CapabilityProbeTests(TusS3MinioFixture fixture) : S3CapabilityProbeTestsBase
{
    protected override S3TestClient CreateClient() => fixture.CreateClient();
}
