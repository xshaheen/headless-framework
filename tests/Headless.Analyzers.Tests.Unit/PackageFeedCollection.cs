// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Packs the packages once for every class that builds a project from them.</summary>
[CollectionDefinition]
public sealed class PackageFeedCollection : ICollectionFixture<AnalyzerDeliveryTests.PackageFeed>;
