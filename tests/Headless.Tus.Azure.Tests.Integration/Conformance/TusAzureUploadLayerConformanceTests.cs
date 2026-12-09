// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.TestSetup;

namespace Tests.Conformance;

// The shared upload endpoint scenarios over the Azure store an application registers through UseAzure.

[Collection<TusAzureFixture>]
public sealed class TusAzureUploadLayerConformanceTests(TusAzureFixture fixture)
    : TusUploadLayerConformanceTestsBase(() => new TusAzureUploadLayerBackend(fixture));
