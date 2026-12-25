using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Domain;
using Headless.Hosting;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Tests.TestSetup;

[Collection<PermissionsTestFixture>]
public abstract class PermissionsTestBase(PermissionsTestFixture fixture) : TestBase
{
    public PermissionsTestFixture Fixture { get; } = fixture;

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
        ConfigurePermissionsServices(builder);

        return builder;
    }

    protected void ConfigurePermissionsServices(IHostApplicationBuilder builder)
    {
        var services = builder.Services;

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7));
        services.AddSingleton<ICancellationTokenProvider>(DefaultCancellationTokenProvider.Instance);
        services.AddSingleton(Substitute.For<ICurrentUser>());
        services.AddSingleton(Substitute.For<ICurrentTenant>());
        services.AddSingleton(Substitute.For<IHostIdentityAccessor>());
        services.AddSingleton(Substitute.For<ICurrentPrincipalAccessor>());
        services.AddSingleton(Substitute.For<IBus>());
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

        AddPermissionsDbContextFactory(services);

        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureStorage(ConfigurePermissionsStorage);
            UsePermissionsEntityFramework(setup);
        });
    }

    protected virtual void ConfigurePermissionsStorage(PermissionsStorageOptions options) { }

    protected virtual void AddPermissionsDbContextFactory(IServiceCollection services)
    {
        services.AddDbContextFactory<PermissionsTestDbContext>(options =>
            options.UseNpgsql(Fixture.SqlConnectionString)
        );
    }

    protected virtual void UsePermissionsEntityFramework(HeadlessPermissionsSetupBuilder setup)
    {
        setup.UseEntityFramework<PermissionsTestDbContext>();
    }

    protected sealed class PermissionsTestDbContext(
        DbContextOptions<PermissionsTestDbContext> options,
        IOptions<PermissionsStorageOptions> storageOptions
    ) : DbContext(options)
    {
        internal PermissionsStorageOptions StorageOptions => storageOptions.Value;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.ReplaceService<IModelCacheKeyFactory, PermissionsStorageModelCacheKeyFactory>();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureHeadlessPermissions(
                storageOptions.Value,
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
        }
    }

    private sealed class PermissionsStorageModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
        {
            if (context is not PermissionsTestDbContext permissionsContext)
            {
                return (context.GetType(), designTime);
            }

            var options = permissionsContext.StorageOptions;

            return (
                context.GetType(),
                options.Schema,
                options.PermissionGrantsTableName,
                options.PermissionDefinitionsTableName,
                options.PermissionGroupDefinitionsTableName,
                options.PermissionGrantScopesTableName,
                designTime
            );
        }
    }
}
