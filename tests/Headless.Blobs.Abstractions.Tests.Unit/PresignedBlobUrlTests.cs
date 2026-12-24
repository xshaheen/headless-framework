// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Testing.Tests;

namespace Tests;

public sealed class PresignedBlobUrlTests : TestBase
{
    [Fact]
    public void should_show_the_expiry_but_not_the_url_when_printed()
    {
        // given
        var expiresAt = new DateTimeOffset(2026, 1, 1, 0, 15, 0, TimeSpan.Zero);
        var presigned = new PresignedBlobUrl(new Uri("https://example.com/report.pdf?sig=secret"), expiresAt);

        // when
        var text = presigned.ToString();

        // then
        text.Should().Be("PresignedBlobUrl { Url = [redacted], ExpiresAt = 2026-01-01T00:15:00.0000000+00:00 }");
    }
}
