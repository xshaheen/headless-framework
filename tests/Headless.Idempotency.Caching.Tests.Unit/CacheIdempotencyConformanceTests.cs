// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

// Every autonomous scenario applies. The enlisted and purge scenarios a cache cannot honor are allow-listed, each
// with its reason, in tests/Headless.Testing.Tests.Unit/Conformance/ConformanceCaseAllowList.cs.
[Collection<CacheIdempotencyFixture>]
public sealed class CacheIdempotencyConformanceTests(CacheIdempotencyFixture fixture)
    : IdempotencyConformanceTests<CacheIdempotencyFixture>(fixture);
