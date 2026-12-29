// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Headless.Serializer;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Setup;

public sealed class SettingsEnumNamingTests : TestBase
{
    private static readonly Setting<DisplayMode> _Mode = new("mode", SettingScope.User);

    [Fact]
    public async Task should_store_typed_values_with_the_host_enum_naming()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(setup => setup.UseInMemory());
        services.AddSingleton(Substitute.For<ISettingValueStore>());
        services.AddSingleton(Substitute.For<ISettingDefinitionManager>());
        services.AddHeadlessSettings(setup => setup.UseEntityFramework<OptionsTestDbContext>());
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // when
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // then
        StorageJson.For(manager).Should().BeSameAs(provider.GetRequiredService<EnumNaming>().StorageJsonOptions);
    }

    [Fact]
    public async Task should_write_and_read_a_typed_value_with_the_options_of_the_manager()
    {
        // given
        var manager = Substitute.For<ISettingManager, IStorageJsonOptionsSource>();
        ((IStorageJsonOptionsSource)manager).StorageJsonOptions.Returns(
            new EnumNaming(JsonNamingPolicy.SnakeCaseLower).StorageJsonOptions
        );
        manager.GetValueAsync(_Mode, null, null, true, AbortToken).Returns(new SettingValue("mode", "\"dark_mode\""));

        // when
        await manager.SetAndCommitAsync(_Mode, DisplayMode.DarkMode, "Global", null, cancellationToken: AbortToken);
        var read = await manager.GetAsync(_Mode, AbortToken);

        // then
        await manager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(values => values["mode"] == "\"dark_mode\""),
                "Global",
                null,
                AbortToken
            );
        read.Should().Be(DisplayMode.DarkMode);
    }

    private enum DisplayMode
    {
        LightMode = 0,
        DarkMode = 1,
    }

    private sealed class OptionsTestDbContext(DbContextOptions<OptionsTestDbContext> options) : DbContext(options);
}
