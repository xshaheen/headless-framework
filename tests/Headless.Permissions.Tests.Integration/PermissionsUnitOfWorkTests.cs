// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Hosting;
using Headless.Permissions;
using Headless.Primitives;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Tests.TestSetup;

namespace Tests;

public sealed class PermissionsUnitOfWorkTests(PermissionsTestFixture fixture) : PermissionsTestBase(fixture)
{
    [Fact]
    public async Task should_commit_a_grant_with_an_ef_unit_and_clear_the_warm_cache_only_after_commit()
    {
        // given a warm cache that says the permission is undefined
        await Fixture.ResetAsync();
        using var host = _CreateHost();
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<PermissionsTestDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(AbortToken);

        // when
        await factory.RunAsync(
            db,
            async (unit, _) =>
            {
                await unit.Permissions.GrantToRoleAsync(
                    Permission.FromRuntimeName("Users.Create"),
                    "admin",
                    AbortToken
                );

                // then the cache keeps the pre-commit value while the unit is open
                (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
                    .Should()
                    .Be(PermissionGrantStatus.Undefined);
            },
            AbortToken
        );

        // and the committed grant is read after the commit
        (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_discard_an_ef_store_grant_when_a_raw_ado_unit_rolls_back()
    {
        // given
        await Fixture.ResetAsync();
        using var host = _CreateHost();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        await using var connection = new NpgsqlConnection(Fixture.SqlConnectionString);
        await connection.OpenAsync(AbortToken);

        // when
        await factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                await unit.Permissions.SetAsync(
                    [Permission.FromRuntimeName("Users.Create"), Permission.FromRuntimeName("Users.Delete")],
                    "Role",
                    "admin",
                    true,
                    AbortToken
                );

                (await repository.GetListEnlistedAsync(unit, "Role", "admin", AbortToken)).Should().HaveCount(2);

                await unit.RollbackAsync();
            },
            AbortToken
        );

        // then
        (await repository.GetListAsync("Role", "admin", AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_commit_an_ef_store_delete_with_a_raw_ado_unit()
    {
        // given a committed grant
        await Fixture.ResetAsync();
        using var host = _CreateHost();
        await host
            .Services.GetRequiredService<IPermissionManager>()
            .GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        await using var connection = new NpgsqlConnection(Fixture.SqlConnectionString);
        await connection.OpenAsync(AbortToken);

        // when
        await factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                await unit.Permissions.DeleteAsync("Role", "admin", AbortToken);
            },
            AbortToken
        );

        // then
        (await repository.GetListAsync("Role", "admin", AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_unset_the_grants_of_a_retired_permission_on_the_ef_store_while_setting_it_still_throws()
    {
        // given grants stored while "Users.Retired" was still defined, and a grant of a defined permission
        await Fixture.ResetAsync();
        using var host = _CreateHost();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        await repository.InsertManyAsync(
            [
                new PermissionGrantRecord(Guid.NewGuid(), "Users.Retired", "Role", "admin", isGranted: true),
                new PermissionGrantRecord(Guid.NewGuid(), "Users.Retired", "Role", "editor", isGranted: false),
            ],
            AbortToken
        );
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<PermissionsTestDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(AbortToken);

        // when one grant is unset autonomously and the other inside an EF unit
        await manager.UnsetForRoleAndCommitAsync(Permission.FromRuntimeName("Users.Retired"), "admin", AbortToken);

        await factory.RunAsync(
            db,
            async (unit, _) =>
            {
                await unit.Permissions.UnsetForRoleAsync(
                    Permission.FromRuntimeName("Users.Retired"),
                    "editor",
                    AbortToken
                );
            },
            AbortToken
        );

        // and unsetting the now absent grant again does nothing
        await manager.UnsetForRoleAndCommitAsync(Permission.FromRuntimeName("Users.Retired"), "admin", AbortToken);

        // then only the defined permission's grant remains
        (await repository.GetListAsync("Role", "admin", AbortToken))
            .Should()
            .ContainSingle(x => x.Name == "Users.Create");
        (await repository.GetListAsync("Role", "editor", AbortToken)).Should().BeEmpty();

        // and setting the retired name still throws
        var set = () =>
            manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Retired"), "admin", AbortToken);
        await set.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task should_delete_multiple_provider_keys_and_prefix_on_ef_store_with_wildcard_escaping_and_unit_of_work()
    {
        // given — composite keys including SQL LIKE wildcards and a sibling prefix lookalike
        await Fixture.ResetAsync();
        using var host = _CreateHost();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();

        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "ws_a:u1", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Delete"), "ws_a:u2", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "ws_ab:u1", AbortToken);
        await manager.GrantToRoleAndCommitAsync(
            Permission.FromRuntimeName("Users.Create"),
            "ws_%_a[1]\\:u1",
            AbortToken
        );
        await manager.GrantToRoleAndCommitAsync(
            Permission.FromRuntimeName("Users.Create"),
            "ws_XX_a1\\:u1",
            AbortToken
        );
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "bulk-1", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Delete"), "bulk-2", AbortToken);

        // Warm caches
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_%_a[1]\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "bulk-1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — autonomous multi-key delete and wildcard-bearing prefix delete
        await manager.DeleteAndCommitAsync("Role", ["bulk-1", "bulk-2"], AbortToken);
        await manager.DeleteByProviderKeyPrefixAndCommitAsync("Role", "ws_%_a[1]\\:", AbortToken);

        // then
        (await store.IsGrantedAsync("Users.Create", "Role", "bulk-1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Delete", "Role", "bulk-2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_%_a[1]\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_XX_a1\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — enlisted prefix delete rolls back, then commits inside an EF unit
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<PermissionsTestDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(AbortToken);

        await factory.RunAsync(
            db,
            async (rolledBack, _) =>
            {
                await rolledBack.Permissions.DeleteByProviderKeyPrefixAsync("Role", "ws_a:", AbortToken);
                await rolledBack.RollbackAsync();
            },
            AbortToken
        );

        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        await factory.RunAsync(
            db,
            async (committed, _) =>
            {
                await committed.Permissions.DeleteByProviderKeyPrefixAsync("Role", "ws_a:", AbortToken);
            },
            AbortToken
        );

        // then
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Delete", "Role", "ws_a:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await repository.GetListAsync("Role", "ws_ab:u1", AbortToken)).Should().ContainSingle();
        (await repository.GetListAsync("Role", "ws_XX_a1\\:u1", AbortToken)).Should().ContainSingle();
    }

    private IHost _CreateHost()
    {
        return CreateHost(b => b.Services.AddPermissionDefinitionProvider<UsersPermissionDefinitionProvider>());
    }

    [UsedImplicitly]
    internal sealed class UsersPermissionDefinitionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var users = context.AddGroup("Users");
            users.AddChild(Permission.FromRuntimeName("Users.Create"));
            users.AddChild(Permission.FromRuntimeName("Users.Delete"));
        }
    }
}

/// <summary>
/// A pooled context that retries on failure: the enlisted call must hand the pooled context its own connection back, and
/// join a unit only from inside the execution strategy that <c>RunAsync(db, …)</c> runs.
/// </summary>
public sealed class PermissionsPooledUnitOfWorkTests(PermissionsTestFixture fixture) : PermissionsTestBase(fixture)
{
    [Fact]
    public async Task should_join_runasync_under_a_retrying_strategy_and_return_the_pooled_context_its_connection()
    {
        // given
        await Fixture.ResetAsync();
        using var host = _CreateHost();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<PooledPermissionsDbContext>>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();

        // when
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            await factory.RunAsync(
                db,
                (unit, ct) =>
                    unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", ct),
                AbortToken
            );
        }

        // then every pooled context, the one that borrowed the unit's connection included, reads on its own
        for (var i = 0; i < 3; i++)
        {
            (await repository.GetListAsync("Role", "admin", AbortToken))
                .Should()
                .ContainSingle()
                .Which.IsGranted.Should()
                .BeTrue();
        }
    }

    [Fact]
    public async Task should_close_the_pooled_context_connection_after_each_command_on_the_next_lease()
    {
        // given one enlisted call, after which the pool holds the context that borrowed the unit's connection
        await Fixture.ResetAsync();
        using var host = _CreateHost();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<PooledPermissionsDbContext>>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();

        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            await factory.RunAsync(
                db,
                (unit, ct) => repository.GetListEnlistedAsync(unit, "Role", "admin", ct),
                AbortToken
            );
        }

        // when every pooled context is leased at once and runs a command
        var leases = new List<PooledPermissionsDbContext>();

        try
        {
            for (var i = 0; i < 3; i++)
            {
                leases.Add(await dbFactory.CreateDbContextAsync(AbortToken));
            }

            foreach (var lease in leases)
            {
                await lease.Database.ExecuteSqlRawAsync("SELECT 1", AbortToken);

                // then the lease opened its own connection for the command and closed it afterwards
                lease.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
            }
        }
        finally
        {
            foreach (var lease in leases)
            {
                await lease.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task should_refuse_a_raw_ado_unit_when_the_context_retries_outside_a_strategy()
    {
        // given
        await Fixture.ResetAsync();
        using var host = _CreateHost();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new NpgsqlConnection(Fixture.SqlConnectionString);
        await connection.OpenAsync(AbortToken);
        await factory.RunAsync(
            connection,
            async (unit, ct) =>
            {
                // when
                var act = () =>
                    unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);

                // then
                await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*RunAsync(db, …)*");
                unit.State.Should().Be(UnitOfWorkState.Active);
            },
            AbortToken
        );
    }

    protected override void AddPermissionsDbContextFactory(IServiceCollection services)
    {
        services.AddPooledDbContextFactory<PooledPermissionsDbContext>(options =>
            options.UseNpgsql(Fixture.SqlConnectionString, npgsql => npgsql.EnableRetryOnFailure())
        );
    }

    protected override void UsePermissionsEntityFramework(HeadlessPermissionsSetupBuilder setup)
    {
        setup.UseEntityFramework<PooledPermissionsDbContext>();
    }

    private IHost _CreateHost()
    {
        return CreateHost(b =>
            b.Services.AddPermissionDefinitionProvider<PermissionsUnitOfWorkTests.UsersPermissionDefinitionProvider>()
        );
    }

    public sealed class PooledPermissionsDbContext(DbContextOptions<PooledPermissionsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureHeadlessPermissions(
                new PermissionsStorageOptions(),
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
        }
    }
}
