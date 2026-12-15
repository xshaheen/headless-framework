// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.RateLimiting;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed class HeadlessRateLimitMetadataTests : TestBase
{
    [Fact]
    public void should_expose_typed_metadata_names_backed_by_shared_constants()
    {
        HeadlessRateLimitMetadata.Limit.Name.Should().Be(RateLimitMetadataNames.Limit);
        HeadlessRateLimitMetadata.Window.Name.Should().Be(RateLimitMetadataNames.Window);

        using var lease = new QuotaLease(limit: 25, window: TimeSpan.FromMinutes(5));

        lease.TryGetMetadata(HeadlessRateLimitMetadata.Limit, out var limit).Should().BeTrue();
        limit.Should().Be(25);

        lease.TryGetMetadata(HeadlessRateLimitMetadata.Window, out var window).Should().BeTrue();
        window.Should().Be(TimeSpan.FromMinutes(5));
    }

    private sealed class QuotaLease(int limit, TimeSpan window) : RateLimitLease
    {
        public override bool IsAcquired => false;

        public override IEnumerable<string> MetadataNames =>
            [RateLimitMetadataNames.Limit, RateLimitMetadataNames.Window];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (string.Equals(metadataName, RateLimitMetadataNames.Limit, StringComparison.Ordinal))
            {
                metadata = limit;
                return true;
            }

            if (string.Equals(metadataName, RateLimitMetadataNames.Window, StringComparison.Ordinal))
            {
                metadata = window;
                return true;
            }

            metadata = null;
            return false;
        }
    }
}
