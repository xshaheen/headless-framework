// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Blobs.CloudflareR2;
using Headless.IO;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class R2BlobEnumNamingTests
{
    [Fact]
    public async Task should_write_typed_content_with_the_host_enum_naming_in_default_and_named_stores()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseCloudflareR2(_Configure);
            blobs.AddNamed("named", instance => instance.UseCloudflareR2(_Configure));
        });
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        await using var provider = services.BuildServiceProvider();

        // when
        var expected = provider.GetRequiredService<EnumNaming>().StorageJsonOptions;

        // then
        StorageJson.For(provider.GetRequiredService<IBlobStorage>()).Should().BeSameAs(expected);
        StorageJson.For(provider.GetRequiredKeyedService<IBlobStorage>("named")).Should().BeSameAs(expected);
    }

    private static void _Configure(R2BlobStorageOptions options)
    {
        options.AccountId = "acc123";
        options.AccessKeyId = "key";
        options.SecretAccessKey = "secret";
    }
}
