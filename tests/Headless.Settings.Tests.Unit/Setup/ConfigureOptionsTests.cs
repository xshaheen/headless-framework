// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Setup;

public sealed class ConfigureOptionsTests
{
    [Fact]
    public void should_apply_management_options_set_via_configure_options()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions(options => options.CrossApplicationsCommonLockKey = "custom:settings_lock");
            setup.UseEntityFramework<OptionsTestDbContext>();
        });
        using var provider = services.BuildServiceProvider();

        // when
        var options = provider.GetRequiredService<IOptions<SettingManagementOptions>>().Value;

        // then
        options.CrossApplicationsCommonLockKey.Should().Be("custom:settings_lock");
    }

    [Fact]
    public void should_apply_management_options_set_via_configure_options_with_service_provider()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions((options, _) => options.CrossApplicationsCommonLockKey = "custom:settings_lock_sp");
            setup.UseEntityFramework<OptionsTestDbContext>();
        });
        using var provider = services.BuildServiceProvider();

        // when
        var options = provider.GetRequiredService<IOptions<SettingManagementOptions>>().Value;

        // then
        options.CrossApplicationsCommonLockKey.Should().Be("custom:settings_lock_sp");
    }

    [Fact]
    public void should_still_validate_management_options_when_configured_invalid()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions(options => options.CrossApplicationsCommonLockKey = ""); // NotEmpty rule
            setup.UseEntityFramework<OptionsTestDbContext>();
        });
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<SettingManagementOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    public static TheoryData<TimeSpan> NegativeExpirations => [TimeSpan.FromMilliseconds(-1), Timeout.InfiniteTimeSpan];

    [Theory]
    [MemberData(nameof(NegativeExpirations))]
    public void should_reject_negative_dynamic_definitions_memory_cache_expiration(TimeSpan expiration)
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions(options => options.DynamicDefinitionsMemoryCacheExpiration = expiration);
            setup.UseEntityFramework<OptionsTestDbContext>();
        });
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<SettingManagementOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_accept_zero_dynamic_definitions_memory_cache_expiration()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions(options => options.DynamicDefinitionsMemoryCacheExpiration = TimeSpan.Zero);
            setup.UseEntityFramework<OptionsTestDbContext>();
        });
        using var provider = services.BuildServiceProvider();

        // when
        var options = provider.GetRequiredService<IOptions<SettingManagementOptions>>().Value;

        // then
        options.DynamicDefinitionsMemoryCacheExpiration.Should().Be(TimeSpan.Zero);
    }

    private sealed class OptionsTestDbContext(DbContextOptions<OptionsTestDbContext> options) : DbContext(options);
}
