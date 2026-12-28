// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Hosting;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Tests.Setup;

public sealed class CoreSettingsSetupTests : TestBase
{
    [Fact]
    public void should_register_settings_without_encryption_when_add_headless_settings()
    {
        // given
        var builder = Host.CreateApplicationBuilder();

        // when - encryption is resolved only when an encrypted setting is read or written
        builder.Services.AddHeadlessSettings(setup => setup.UseEntityFramework<OptionsTestDbContext>());

        using var serviceProvider = builder.Services.BuildServiceProvider();

        // then
        serviceProvider.GetRequiredService<ISettingEncryptionService>().Should().BeOfType<SettingEncryptionService>();
    }

    [Fact]
    public async Task should_read_settings_in_a_host_that_registers_no_current_user()
    {
        // given a worker: no ServiceDefaults, so nothing supplies the current user
        var setting = new SettingDefinition("App.Theme", defaultValue: "light");
        var definitions = Substitute.For<ISettingDefinitionManager>();
        definitions.FindAsync("App.Theme", AbortToken).Returns(setting);
        var store = Substitute.For<ISettingValueStore>();
        store.GetOrDefaultAsync(default!, default!, default, AbortToken).ReturnsForAnyArgs((string?)null);
        store.GetOrDefaultAsync("App.Theme", SettingValueProviderNames.Global, null, AbortToken).Returns("dark");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(definitions);
        services.AddSingleton(store);
        services.AddHeadlessSettings(setup => setup.UseEntityFramework<OptionsTestDbContext>());
        await using var provider = services.BuildServiceProvider();

        // when
        var value = await provider
            .GetRequiredService<ISettingManager>()
            .GetAsync("App.Theme", cancellationToken: AbortToken);

        // then the User level holds nothing, and the read falls through to the value below it
        value.Value.Should().Be("dark");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_keep_the_host_current_user_whichever_is_registered_first(bool userFirst)
    {
        // given
        var user = Substitute.For<ICurrentUser>();
        var services = new ServiceCollection();

        // when
        if (userFirst)
        {
            services.AddSingleton(user);
        }

        services.AddHeadlessSettings(setup => setup.UseEntityFramework<OptionsTestDbContext>());

        if (!userFirst)
        {
            services.AddSingleton(user);
        }

        await using var provider = services.BuildServiceProvider();

        // then the anonymous fallback never hides the user the host supplies
        provider.GetRequiredService<ICurrentUser>().Should().BeSameAs(user);
    }

    [Theory]
    [InlineData(typeof(ThrowingProvider), "*Broken catalog*")]
    [InlineData(typeof(ValidProvider), null)]
    public async Task should_validate_the_static_catalog_at_startup(Type definitionProvider, string? failure)
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(definitionProvider);
        services.Configure<SettingManagementProvidersOptions>(options =>
            options.DefinitionProviders.Add(definitionProvider)
        );
        services.AddHeadlessSettings(setup => setup.UseEntityFramework<OptionsTestDbContext>());
        await using var provider = services.BuildServiceProvider();
        var validators = provider
            .GetServices<IHeadlessStartupValidator>()
            .Where(static v => v.GetType().Assembly == typeof(SettingManagementProvidersOptions).Assembly);

        // when
        var act = async () =>
        {
            foreach (var validator in validators)
            {
                await validator.ValidateAsync(AbortToken);
            }
        };

        // then
        if (failure is null)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage(failure);
        }
    }

    [Fact]
    public void should_register_settings_core_when_a_custom_setting_manager_is_registered_first()
    {
        // given
        var customManager = Substitute.For<ISettingManager>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<OptionsTestDbContext>();
        services.AddSingleton(Substitute.For<Headless.Caching.ICache>());
        services.AddSingleton(Substitute.For<Headless.Caching.ICache<SettingValueCacheItem>>());
        services.AddSingleton(Substitute.For<Headless.DistributedLocks.IDistributedLock>());
        services.AddSingleton(Substitute.For<Headless.IGuidGenerator>());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(customManager);

        // when
        services.AddHeadlessSettings(setup => setup.UseEntityFramework<OptionsTestDbContext>());
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<ISettingManager>().Should().BeSameAs(customManager);
        provider.GetService<ISettingDefinitionManager>().Should().NotBeNull();
        provider.GetService<ISettingValueStore>().Should().NotBeNull();
    }

    [Fact]
    public void should_deduplicate_repeated_definition_provider_registrations()
    {
        // given
        var services = new ServiceCollection();
        services.AddSettingDefinitionProvider<ValidProvider>();
        services.AddSettingDefinitionProvider<ValidProvider>();
        services.AddHeadlessSettings(setup => setup.UseEntityFramework<OptionsTestDbContext>());

        // when
        using var provider = services.BuildServiceProvider();

        // then
        provider
            .GetRequiredService<IOptions<SettingManagementProvidersOptions>>()
            .Value.DefinitionProviders.Should()
            .ContainSingle(t => t == typeof(ValidProvider));
    }

    private sealed class ValidProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context) =>
            context.Add(new SettingDefinitionCreateOptions { Name = "App.Theme" });
    }

    private sealed class ThrowingProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context) => throw new InvalidOperationException("Broken catalog");
    }

    private sealed class OptionsTestDbContext(DbContextOptions<OptionsTestDbContext> options) : DbContext(options);
}
