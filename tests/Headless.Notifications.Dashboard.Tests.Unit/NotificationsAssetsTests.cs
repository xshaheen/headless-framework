// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Notifications;
using Headless.Testing.Tests;

namespace Tests;

public sealed class NotificationsAssetsTests : TestBase
{
    [Fact]
    public async Task should_embed_a_manifest_naming_the_module_in_the_platform_product()
    {
        // given
        var files = NotificationsAssets.Create().Files;

        // when
        var manifest = files.GetFileInfo("manifest.json");

        // then
        manifest.Exists.Should().BeTrue();
        await using var stream = manifest.CreateReadStream();
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: AbortToken);
        document.RootElement.GetProperty("id").GetString().Should().Be("notifications");
        document.RootElement.GetProperty("product").GetString().Should().Be("platform");
    }
}
