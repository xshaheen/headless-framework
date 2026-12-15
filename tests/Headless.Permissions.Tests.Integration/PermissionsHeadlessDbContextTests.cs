// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Permissions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Tests.TestSetup;

namespace Tests;

/// <summary>
/// The EF permission-grant store over a <see cref="HeadlessDbContext"/>, registered pooled and per scope. Grants are
/// tenant-owned, so the Headless tenant filter applies on top of the store's own predicates: the ambient tenant and
/// the grant's tenant are the same here.
/// </summary>
public sealed class PermissionsHeadlessDbContextTests(PermissionsTestFixture fixture) : PermissionsTestBase(fixture)
{
    private bool _pooled;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_store_and_read_grants_through_a_headless_db_context(bool pooled)
    {
        // given
        _pooled = pooled;
        await Fixture.ResetAsync();
        using var host = CreateHost();
        host.Services.GetRequiredService<ICurrentTenant>().Id.Returns("t1");
        await using var scope = host.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPermissionGrantRepository>();
        var grant = new PermissionGrantRecord(Guid.NewGuid(), "Orders.Read", "User", "u1", isGranted: true, "t1");

        // when
        await repository.InsertAsync(grant, AbortToken);

        // then
        var stored = await repository.GetListAsync("User", "u1", AbortToken);
        stored.Should().ContainSingle().Which.Name.Should().Be("Orders.Read");
        host.Services.GetRequiredService<IDbContextFactory<HeadlessPermissionsDbContext>>()
            .Should()
            .Match(factory => (factory is PooledDbContextFactory<HeadlessPermissionsDbContext>) == pooled);
    }

    [Fact]
    public async Task should_identify_the_grant_event_and_registration_when_the_dispatcher_is_missing()
    {
        await Fixture.ResetAsync();
        using var host = CreateHost(builder => builder.Services.RemoveAll<IDomainEventDispatcher>());
        host.Services.GetRequiredService<ICurrentTenant>().Id.Returns("t1");
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        var grant = new PermissionGrantRecord(Guid.NewGuid(), "Orders.Read", "User", "u1", isGranted: true, "t1");

        var insert = async () => await repository.InsertAsync(grant, AbortToken);

        (await insert.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*EntityCreatedEventData<PermissionGrantRecord>*IDomainEventDispatcher*AddDomainEvents()*"
        );
        (await repository.GetListAsync("User", "u1", AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_write_host_grants_through_the_tenant_write_guard_and_keep_tenant_writes_guarded()
    {
        // given the write guard on and no ambient tenant
        await Fixture.ResetAsync();
        using var host = CreateHost(builder =>
            builder.AddHeadlessTenancy(tenancy => tenancy.EntityFramework(ef => ef.GuardTenantWrites()))
        );
        host.Services.GetRequiredService<IOptions<TenantGuardOptions>>().Value.GuardWrites.Should().BeTrue();
        // A real host has a null tenant; the substitute's default for a string is empty, which the guard treats as missing.
        host.Services.GetRequiredService<ICurrentTenant>().Id.Returns((string?)null);
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();

        // when the host grants, revokes, and grants again, which inserts and deletes host rows
        await store.GrantAsync("Orders.Read", "R", "admin", AbortToken);
        await store.RevokeAsync("Orders.Read", "R", "admin", AbortToken);
        await store.GrantAsync("Orders.Read", "R", "admin", AbortToken);
        var tenantRowFromHost = async () =>
            await repository.InsertAsync(
                new PermissionGrantRecord(Guid.NewGuid(), "Orders.Read", "R", "admin", isGranted: true, "t1"),
                AbortToken
            );

        // then the host row is stored, and a tenant's row written without that tenant is still refused
        var stored = await repository.GetListAsync("R", "admin", AbortToken);
        stored
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<PermissionGrantRecord>(x => x.IsGranted && x.TenantId == null);
        await tenantRowFromHost.Should().ThrowAsync<MissingTenantContextException>();
    }

    protected override void AddPermissionsDbContextFactory(IServiceCollection services)
    {
        if (_pooled)
        {
            services.AddHeadlessDbContextPool<HeadlessPermissionsDbContext>(options =>
                options.UseNpgsql(Fixture.SqlConnectionString)
            );
        }
        else
        {
            services.AddHeadlessDbContext<HeadlessPermissionsDbContext>(options =>
                options.UseNpgsql(Fixture.SqlConnectionString)
            );
        }
    }

    protected override void UsePermissionsEntityFramework(HeadlessPermissionsSetupBuilder setup)
    {
        setup.UseEntityFramework<HeadlessPermissionsDbContext>();
    }

    private sealed class HeadlessPermissionsDbContext(
        DbContextOptions<HeadlessPermissionsDbContext> options,
        IOptions<PermissionsStorageOptions> storageOptions
    ) : HeadlessDbContext(options)
    {
        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureHeadlessPermissions(
                storageOptions.Value,
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
        }
    }
}
