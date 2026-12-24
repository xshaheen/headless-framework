using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Domain;
using Headless.Encryption;
using Headless.Hosting;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Tests.TestSetup;

[Collection<SettingsTestFixture>]
public abstract class SettingsTestBase(SettingsTestFixture fixture) : TestBase
{
    protected SettingsTestFixture Fixture { get; } = fixture;

    protected IHost CreateHost(Action<IHostApplicationBuilder>? configure = null)
    {
        var builder = CreateHostBuilder();
        configure?.Invoke(builder);

        return builder.Build();
    }

    protected HostApplicationBuilder CreateHostBuilder()
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        ConfigureSettingsServices(builder);
        return builder;
    }

    protected void ConfigureSettingsServices(IHostApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7));
        services.AddSingleton<ICancellationTokenProvider>(DefaultCancellationTokenProvider.Instance);
        services.AddSingleton(Substitute.For<ICurrentUser>());
        services.AddSingleton(Substitute.For<ICurrentTenant>());
        services.AddSingleton(Substitute.For<IHostIdentityAccessor>());
        services.AddHeadlessDomainEventDispatcher();

        // Cache
        services.AddHeadlessCaching(setup =>
            setup.UseRedis(options => options.ConnectionMultiplexer = Fixture.Multiplexer)
        );
        // Lock Storage
        services.AddSingleton<IConnectionMultiplexer>(Fixture.Multiplexer);
        // Resource Lock
        services.AddHeadlessDistributedLocks(setup => setup.UseRedis());
        // Messages
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });
        services.AddHeadlessEncryption(setup => ConfigureEncryption(setup, Fixture.SqlConnectionString));

        AddSettingsDbContextFactory(services);

        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureStorage(ConfigureSettingsStorage);
            UseSettingsEntityFramework(setup);
        });
    }

    protected virtual void ConfigureSettingsStorage(SettingsStorageOptions options) { }

    protected virtual void AddSettingsDbContextFactory(IServiceCollection services)
    {
        services.AddDbContextFactory<SettingsTestDbContext>(options => options.UseNpgsql(Fixture.SqlConnectionString));
    }

    protected virtual void UseSettingsEntityFramework(HeadlessSettingsSetupBuilder setup)
    {
        setup.UseEntityFramework<SettingsTestDbContext>();
    }

    /// <summary>The key store and key-encryption key every settings host and the fixture's provisioning share.</summary>
    internal static void ConfigureEncryption(HeadlessEncryptionSetupBuilder setup, string connectionString)
    {
        setup.UsePostgreSql(connectionString);
        setup.UseLocalKey(options =>
        {
            options.Keys["test"] = Convert.ToBase64String(Enumerable.Repeat((byte)0x11, 32).ToArray());
            options.ActiveKeyId = "test";
        });
    }

    protected sealed class SettingsTestDbContext(
        DbContextOptions<SettingsTestDbContext> options,
        IOptions<SettingsStorageOptions> storageOptions
    ) : DbContext(options)
    {
        internal SettingsStorageOptions StorageOptions => storageOptions.Value;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.ReplaceService<IModelCacheKeyFactory, SettingsStorageModelCacheKeyFactory>();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureHeadlessSettings(
                storageOptions.Value,
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
        }
    }

    private sealed class SettingsStorageModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
        {
            if (context is not SettingsTestDbContext settingsContext)
            {
                return (context.GetType(), designTime);
            }

            var options = settingsContext.StorageOptions;

            return (
                context.GetType(),
                options.Schema,
                options.SettingValuesTableName,
                options.SettingDefinitionsTableName,
                designTime
            );
        }
    }
}
