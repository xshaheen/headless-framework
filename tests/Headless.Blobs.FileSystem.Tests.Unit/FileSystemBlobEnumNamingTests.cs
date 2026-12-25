// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class FileSystemBlobEnumNamingTests
{
    [Fact]
    public async Task should_write_typed_content_with_the_host_enum_naming_in_default_and_named_stores()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseFileSystem(options => options.BaseDirectoryPath = Path.GetTempPath());
            blobs.AddNamed("named", instance =>
                instance.UseFileSystem(options => options.BaseDirectoryPath = Path.GetTempPath())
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
