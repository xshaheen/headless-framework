// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.AuditLog;
using Headless.AuditLog.Internal;
using Headless.Context;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class AuditLogMultiContextSetupTests : TestBase
{
    [Fact]
    public async Task should_register_logger_writer_and_reader_for_additional_audit_context_while_keeping_retention_on_primary()
    {
        // given
        var services = _CreateBaseServices();
        services.AddDbContext<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContext<SecondaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<SecondaryAuditDbContext>(_UseSqlite);
        services.AddHeadlessAuditLog(setup =>
        {
            setup.UseEntityFramework<PrimaryAuditDbContext>();
            setup.AddAuditContext<SecondaryAuditDbContext>();
        });

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // when & then
        scope.ServiceProvider.GetService<IAuditLog<PrimaryAuditDbContext>>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IAuditLog<SecondaryAuditDbContext>>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IAuditLogWriter<SecondaryAuditDbContext>>().Should().NotBeNull();
        provider.GetService<IReadAuditLog<SecondaryAuditDbContext>>().Should().NotBeNull();
        provider.GetService<IAuditLogRetention<PrimaryAuditDbContext>>().Should().NotBeNull();
        provider.GetService<IAuditLogRetention<SecondaryAuditDbContext>>().Should().BeNull();
    }

    [Fact]
    public async Task should_accept_add_audit_context_before_use_entity_framework()
    {
        // given
        var services = _CreateBaseServices();
        services.AddDbContext<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContext<SecondaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<SecondaryAuditDbContext>(_UseSqlite);
        services.AddHeadlessAuditLog(setup =>
        {
            setup.AddAuditContext<SecondaryAuditDbContext>();
            setup.UseEntityFramework<PrimaryAuditDbContext>();
        });

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures.Should().BeEmpty();
        scope.ServiceProvider.GetService<IAuditLog<SecondaryAuditDbContext>>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IAuditLogWriter<SecondaryAuditDbContext>>().Should().NotBeNull();
        provider.GetService<IReadAuditLog<SecondaryAuditDbContext>>().Should().NotBeNull();
    }

    [Fact]
    public void should_be_idempotent_when_add_audit_context_is_called_repeatedly_or_for_primary_context()
    {
        // given
        var services = _CreateBaseServices();
        services.AddDbContext<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContext<SecondaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<SecondaryAuditDbContext>(_UseSqlite);

        // when
        services.AddHeadlessAuditLog(setup =>
        {
            setup.UseEntityFramework<PrimaryAuditDbContext>();
            setup.AddAuditContext<PrimaryAuditDbContext>();
            setup.AddAuditContext<SecondaryAuditDbContext>();
            setup.AddAuditContext<SecondaryAuditDbContext>();
        });

        // then
        services
            .Count(d => d.ImplementationType == typeof(AuditLogEntityStartupValidator<PrimaryAuditDbContext>))
            .Should()
            .Be(1);
        services
            .Count(d => d.ImplementationType == typeof(AuditLogEntityStartupValidator<SecondaryAuditDbContext>))
            .Should()
            .Be(1);
    }

    [Fact]
    public void should_reject_add_audit_context_when_storage_is_not_entity_framework()
    {
        // given
        var services = new ServiceCollection();

        // when
        var act = () =>
            services.AddHeadlessAuditLog(setup =>
            {
                setup.RegisterExtension(new FakeNonEfStorageExtension());
                setup.AddAuditContext<SecondaryAuditDbContext>();
            });

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*AddAuditContext<SecondaryAuditDbContext>()*requires Entity Framework*");
    }

    [Fact]
    public async Task should_reject_additional_context_missing_configure_headless_audit_log_at_startup()
    {
        // given
        var services = _CreateBaseServices();
        services.AddDbContext<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContext<UnconfiguredSecondaryDbContext>(_UseSqlite);
        services.AddDbContextFactory<UnconfiguredSecondaryDbContext>(_UseSqlite);
        services.AddHeadlessAuditLog(setup =>
        {
            setup.UseEntityFramework<PrimaryAuditDbContext>();
            setup.AddAuditContext<UnconfiguredSecondaryDbContext>();
        });

        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures
            .Should()
            .ContainSingle(e =>
                e is InvalidOperationException
                && e.Message.Contains(nameof(UnconfiguredSecondaryDbContext), StringComparison.Ordinal)
                && e.Message.Contains("ConfigureHeadlessAuditLog", StringComparison.Ordinal)
            );
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public async Task should_refuse_startup_when_additional_context_factory_is_not_singleton(ServiceLifetime lifetime)
    {
        // given
        var services = _CreateBaseServices();
        services.AddDbContext<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<SecondaryAuditDbContext>(_UseSqlite, lifetime);
        services.AddHeadlessAuditLog(setup =>
        {
            setup.UseEntityFramework<PrimaryAuditDbContext>();
            setup.AddAuditContext<SecondaryAuditDbContext>();
        });

        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        var violation = failures
            .OfType<InvalidServiceLifetimeException>()
            .Should()
            .ContainSingle()
            .Which.Violations.Should()
            .ContainSingle()
            .Which;
        violation.Requirement.ServiceType.Should().Be<IDbContextFactory<SecondaryAuditDbContext>>();
        violation.Lifetime.Should().Be(lifetime);
    }

    [Fact]
    public async Task should_report_missing_additional_context_factory_as_missing_required_service()
    {
        // given
        var services = _CreateBaseServices();
        services.AddDbContext<PrimaryAuditDbContext>(_UseSqlite);
        services.AddDbContextFactory<PrimaryAuditDbContext>(_UseSqlite);
        services.AddHeadlessAuditLog(setup =>
        {
            setup.UseEntityFramework<PrimaryAuditDbContext>();
            setup.AddAuditContext<SecondaryAuditDbContext>();
        });

        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures
            .OfType<MissingRequiredServiceException>()
            .SelectMany(missing => missing.MissingServices)
            .Should()
            .Contain(missing => missing.ServiceType == typeof(IDbContextFactory<SecondaryAuditDbContext>));
    }

    private static ServiceCollection _CreateBaseServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ICurrentUser, NullCurrentUser>();
        services.AddSingleton<ICurrentTenant, NullCurrentTenant>();
        services.AddSingleton<ICorrelationIdProvider, ActivityCorrelationIdProvider>();

        return services;
    }

    private static void _UseSqlite(DbContextOptionsBuilder options)
    {
        options.UseSqlite("Data Source=:memory:");
    }

    private async Task<List<Exception>> _RunStartupValidatorsAsync(ServiceProvider provider)
    {
        var failures = new List<Exception>();

        foreach (var validator in provider.GetServices<IHeadlessStartupValidator>())
        {
            try
            {
                await validator.ValidateAsync(AbortToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failures.Add(exception);
            }
        }

        return failures;
    }

    private sealed class FakeNonEfStorageExtension : IAuditLogStorageOptionsExtension
    {
        public void AddServices(IServiceCollection services) { }
    }

    private sealed class PrimaryAuditDbContext(DbContextOptions<PrimaryAuditDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessAuditLog(new AuditLogStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }

    private sealed class SecondaryAuditDbContext(DbContextOptions<SecondaryAuditDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessAuditLog(new AuditLogStorageOptions(), StorageNamingStyle.PascalCase);
        }
    }

    private sealed class UnconfiguredSecondaryDbContext(DbContextOptions<UnconfiguredSecondaryDbContext> options)
        : DbContext(options);
}
