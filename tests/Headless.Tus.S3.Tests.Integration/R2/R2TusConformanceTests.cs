// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Tests.TestSetup;

namespace Tests.R2;

// The shared tus conformance scenarios against a real Cloudflare R2 account, the same set the RustFS and LocalStack
// classes run. TusS3R2Fixture skips each one without R2 credentials; R2CapabilityProbeTests holds the credential-free
// fact that keeps the module from reporting zero tests.

[Collection<TusS3R2Fixture>]
public sealed class R2TusS3StoreConformanceTests(TusS3R2Fixture fixture)
    : TusStoreConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3R2Fixture>]
public sealed class R2TusS3ProtocolConformanceTests(TusS3R2Fixture fixture)
    : TusProtocolConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3R2Fixture>]
public sealed class R2TusS3UploadFlowConformanceTests(TusS3R2Fixture fixture)
    : TusUploadFlowConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3R2Fixture>]
public sealed class R2TusS3ExpirationConformanceTests(TusS3R2Fixture fixture)
    : TusExpirationConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3R2Fixture>]
public sealed class R2TusS3UploadLifecycleConformanceTests(TusS3R2Fixture fixture)
    : TusUploadLifecycleConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3R2Fixture>]
public sealed class R2TusS3UploadClaimConformanceTests(TusS3R2Fixture fixture)
    : TusUploadClaimConformanceTestsBase<TusS3Store>(fixture);

[Collection<TusS3R2Fixture>]
public sealed class R2TusS3ConcatenationConformanceTests(TusS3R2Fixture fixture)
    : TusConcatenationConformanceTestsBase<TusS3Store>(fixture);
