// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SshBlobEnumNamingTests
{
    [Fact]
    public async Task should_write_typed_content_with_the_host_enum_naming_in_default_and_named_stores()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseSsh(options => options.ConnectionString = "sftp://user:password@localhost:22");
            blobs.AddNamed("named", instance =>
                instance.UseSsh(options => options.ConnectionString = "sftp://user:password@localhost:22")
            );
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
