// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Amazon;
using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime;
using Headless.Blobs;
using Headless.IO;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class S3BlobEnumNamingTests
{
    [Fact]
    public async Task should_write_typed_content_with_the_host_enum_naming_in_default_and_named_stores()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        var awsOptions = new AWSOptions
        {
            Region = RegionEndpoint.USEast1,
            Credentials = new BasicAWSCredentials("ak", "sk"),
        };
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseS3Compatible("https://minio.example.com", "ak", "sk");
            blobs.AddNamed("named", instance => instance.UseS3(_ => { }, awsOptions));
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
