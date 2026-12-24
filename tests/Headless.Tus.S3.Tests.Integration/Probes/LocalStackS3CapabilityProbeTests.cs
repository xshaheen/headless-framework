// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.TestSetup;

namespace Tests.Probes;

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackS3CapabilityProbeTests(TusS3LocalStackFixture fixture) : S3CapabilityProbeTestsBase
{
    protected override S3TestClient CreateClient() => fixture.CreateClient();
}
