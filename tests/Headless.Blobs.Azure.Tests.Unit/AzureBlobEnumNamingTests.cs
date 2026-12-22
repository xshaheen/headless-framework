// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Azure.Storage.Blobs;
using Headless.Blobs;
using Headless.IO;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class AzureBlobEnumNamingTests
{
    [Fact]
    public async Task should_write_typed_content_with_the_host_enum_naming_in_default_and_named_stores()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        var client = new BlobServiceClient(new Uri("https://account.blob.core.windows.net"));
        services.AddSingleton(client);
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseAzure(_ => { });
            blobs.AddNamed("named", instance => instance.UseAzure(setupAction: _ => { }, clientFactory: _ => client));
        });
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        await using var provider = services.BuildServiceProvider();

        // when
        var expected = provider.GetRequiredService<EnumNaming>().StorageJsonOptions;

        // then
        StorageJson.For(provider.GetRequiredService<IBlobStorage>()).Should().BeSameAs(expected);
        StorageJson.For(provider.GetRequiredKeyedService<IBlobStorage>("named")).Should().BeSameAs(expected);
    }
}
