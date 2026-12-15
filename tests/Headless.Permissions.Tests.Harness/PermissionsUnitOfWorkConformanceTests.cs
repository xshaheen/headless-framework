// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.DistributedLocks;
using Headless.Permissions;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// <c>unit.Permissions</c> on every raw-ADO permissions provider: a grant, denial, or subject delete commits or rolls
/// back with the caller's unit, the grant cache keeps its pre-commit value until the unit commits, an observed unit
/// is not replayable, and a unit on another database is refused before any write.
/// </summary>
public abstract class PermissionsUnitOfWorkConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IPermissionsStorageFixture
{
    private const string _Schema = "permissions_uow";

    [Fact]
    public async Task should_commit_a_grant_with_the_unit_and_clear_the_warm_cache_only_after_commit()
    {
        // given a warm cache that says the permission is undefined
        using var host = await _StartHostAsync();
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Permissions.GrantToRoleAsync("Users.Create", "admin", AbortToken);

            // then an owned unit stays replayable: its block re-runs the write
            unit.IsRetryPrevented.Should().BeFalse();

            // and the cache still holds the pre-commit value while the unit is open
            (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
                .Should()
                .Be(PermissionGrantStatus.Undefined);

            await unit.CompleteAsync(AbortToken);
        }

        // and the committed grant is read once the unit committed
        (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await _CountGrantsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_discard_the_grant_and_keep_the_cache_when_the_unit_rolls_back()
    {
        // given
        using var host = await _StartHostAsync();
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Permissions.SetAsync(["Users.Create", "Users.Delete"], "Role", "admin", true, AbortToken);
            await unit.RollbackAsync();
        }

        // then
        (await _CountGrantsAsync())
            .Should()
            .Be(0);
        (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
    }

    [Fact]
    public async Task should_replace_a_denial_and_delete_a_subject_inside_one_unit()
    {
        // given a committed denial
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        await manager.RevokeFromRoleAsync("Users.Create", "admin", AbortToken);
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when the unit flips it to a grant, then commits
        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Permissions.GrantToRoleAsync("Users.Create", "admin", AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        var afterGrant = await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken);

        // and a second unit deletes the subject
        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Permissions.DeleteAsync("Role", "admin", AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // then
        afterGrant.Should().Be(PermissionGrantStatus.Granted);
        (await _CountGrantsAsync()).Should().Be(0);
        (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
    }

    [Fact]
    public async Task should_mark_an_observed_unit_not_replayable_and_commit_with_the_callers_transaction()
    {
        // given a transaction the caller commits itself
        using var host = await _StartHostAsync();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = fixture.EnlistUnitOfWork(factory, connection, transaction);

        // when
        await unit.Permissions.GrantToRoleAsync("Users.Create", "admin", AbortToken);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);

        // then
        unit.IsRetryPrevented.Should().BeTrue();
        (await _CountGrantsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_a_unit_on_another_database_before_writing()
    {
        // given
        using var host = await _StartHostAsync();
        await using var connection = await _OpenAsync(fixture.OtherDatabaseConnectionString);
        await using var unit = await _BeginAsync(host, connection);

        // when
        var act = () => unit.Permissions.GrantToRoleAsync("Users.Create", "admin", AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*database '{connection.Database}'*");
        unit.State.Should().Be(UnitOfWorkState.Active);
        (await _CountGrantsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_selectively_unset_one_permission_without_removing_other_grants_and_respect_rollback()
    {
        // given — grant two permissions to the role
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        await manager.SetAsync(
            ["Users.Create", "Users.Delete"],
            PermissionGrantProviderNames.Role,
            "admin",
            isGranted: true,
            AbortToken
        );
        (await _CountGrantsAsync()).Should().Be(2);

        // when — unset one permission inside a rolled-back unit of work
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using (var rolledBack = await _BeginAsync(host, connection))
        {
            await rolledBack.Permissions.UnsetForRoleAsync("Users.Create", "admin", AbortToken);
            await rolledBack.RollbackAsync();
        }

        // then — rollback leaves both rows intact
        (await _CountGrantsAsync())
            .Should()
            .Be(2);

        // when — commit the selective unset of Users.Create only
        await using (var committed = await _BeginAsync(host, connection))
        {
            await committed.Permissions.UnsetForRoleAsync("Users.Create", "admin", AbortToken);
            await committed.CompleteAsync(AbortToken);
        }

        // then — only Users.Delete remains
        (await _CountGrantsAsync())
            .Should()
            .Be(1);

        // when — unset the remaining permission via IPermissionManager.UnsetAsync (and unsetting an already-absent name is a no-op)
        await manager.UnsetAsync("Users.Delete", PermissionGrantProviderNames.Role, "admin", AbortToken);
        await manager.UnsetAsync("Users.Delete", PermissionGrantProviderNames.Role, "admin", AbortToken);

        // then — all rows removed cleanly
        (await _CountGrantsAsync())
            .Should()
            .Be(0);
    }

    [Fact]
    public async Task should_unset_the_grants_of_a_retired_permission_while_setting_it_still_throws()
    {
        // given grants stored while "Users.Retired" was still defined, and a grant of a defined permission
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        await repository.InsertManyAsync(
            [
                new PermissionGrantRecord(Guid.NewGuid(), "Users.Retired", "Role", "admin", isGranted: true),
                new PermissionGrantRecord(Guid.NewGuid(), "Users.Retired", "Role", "editor", isGranted: false),
            ],
            AbortToken
        );
        await manager.GrantToRoleAsync("Users.Create", "admin", AbortToken);
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when one grant is unset autonomously and the other inside a unit
        await manager.UnsetForRoleAsync("Users.Retired", "admin", AbortToken);

        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Permissions.UnsetForRoleAsync("Users.Retired", "editor", AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // and unsetting the now absent grant again does nothing
        await manager.UnsetForRoleAsync("Users.Retired", "admin", AbortToken);

        // then only the defined permission's grant remains
        (await repository.GetListAsync("Role", "admin", AbortToken))
            .Should()
            .ContainSingle(x => x.Name == "Users.Create");
        (await repository.GetListAsync("Role", "editor", AbortToken)).Should().BeEmpty();

        // and setting the retired name still throws, autonomously and inside a unit, without writing
        var set = () => manager.GrantToRoleAsync("Users.Retired", "admin", AbortToken);
        await set.Should().ThrowAsync<ConflictException>();

        await using (var unit = await _BeginAsync(host, connection))
        {
            var enlistedSet = () => unit.Permissions.GrantToRoleAsync("Users.Retired", "admin", AbortToken);
            await enlistedSet.Should().ThrowAsync<ConflictException>();
        }

        (await _CountGrantsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_unset_a_batch_mixing_defined_and_retired_permissions_autonomously_and_inside_a_unit()
    {
        // given two roles, each holding a retired grant and a defined one, and a defined grant the batch leaves alone
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        await repository.InsertManyAsync(
            [
                new PermissionGrantRecord(Guid.NewGuid(), "Users.Retired", "Role", "admin", isGranted: true),
                new PermissionGrantRecord(Guid.NewGuid(), "Users.Retired", "Role", "editor", isGranted: true),
            ],
            AbortToken
        );
        await manager.SetAsync(["Users.Create", "Users.Delete"], "Role", "admin", isGranted: true, AbortToken);
        await manager.SetAsync(["Users.Create", "Users.Delete"], "Role", "editor", isGranted: true, AbortToken);
        string[] batch = ["Users.Retired", "Users.Create"];
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when the batch is unset autonomously for one role and inside a unit for the other
        await manager.UnsetAsync(batch, PermissionGrantProviderNames.Role, "admin", AbortToken);

        await using (var unit = await _BeginAsync(host, connection))
        {
            await unit.Permissions.UnsetAsync(batch, PermissionGrantProviderNames.Role, "editor", AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // then each role keeps only the grant outside the batch
        (await repository.GetListAsync("Role", "admin", AbortToken))
            .Should()
            .ContainSingle(x => x.Name == "Users.Delete");
        (await repository.GetListAsync("Role", "editor", AbortToken))
            .Should()
            .ContainSingle(x => x.Name == "Users.Delete");
    }

    [Fact]
    public async Task should_delete_multiple_provider_keys_autonomously_and_inside_a_unit_syncing_cache_on_commit()
    {
        // given — three roles with warm cache entries
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        await manager.GrantToRoleAsync("Users.Create", "batch-1", AbortToken);
        await manager.GrantToRoleAsync("Users.Delete", "batch-2", AbortToken);
        await manager.GrantToRoleAsync("Users.Create", "batch-3", AbortToken);
        await manager.GrantToRoleAsync("Users.Create", "batch-keep", AbortToken);

        (await store.IsGrantedAsync("Users.Create", "Role", "batch-1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Delete", "Role", "batch-2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "batch-3", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — autonomous multi-key delete removes batch-1 and batch-2
        await manager.DeleteAsync("Role", ["batch-1", "batch-2"], AbortToken);

        // then
        (await store.IsGrantedAsync("Users.Create", "Role", "batch-1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Delete", "Role", "batch-2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Create", "Role", "batch-3", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — enlisted delete of batch-3 rolls back, then commits
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using (var rolledBack = await _BeginAsync(host, connection))
        {
            await rolledBack.Permissions.DeleteAsync("Role", ["batch-3"], AbortToken);
            await rolledBack.RollbackAsync();
        }

        (await store.IsGrantedAsync("Users.Create", "Role", "batch-3", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        await using (var committed = await _BeginAsync(host, connection))
        {
            await committed.Permissions.DeleteAsync("Role", ["batch-3"], AbortToken);
            await committed.CompleteAsync(AbortToken);
        }

        // then — only batch-keep remains
        (await store.IsGrantedAsync("Users.Create", "Role", "batch-3", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Create", "Role", "batch-keep", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await _CountGrantsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_delete_by_provider_key_prefix_escaping_wildcards_autonomously_and_inside_a_unit()
    {
        // given — composite keys including SQL LIKE wildcards (%, _, [, \)
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        await manager.GrantToRoleAsync("Users.Create", "ws_a:u1", AbortToken);
        await manager.GrantToRoleAsync("Users.Delete", "ws_a:u2", AbortToken);
        await manager.GrantToRoleAsync("Users.Create", "ws_ab:u1", AbortToken);
        await manager.GrantToRoleAsync("Users.Create", "ws_%_a[1]\\:u1", AbortToken);
        await manager.GrantToRoleAsync("Users.Create", "ws_XX_a1\\:u1", AbortToken);

        // Warm caches
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_%_a[1]\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_XX_a1\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — autonomous prefix delete with literal wildcard characters
        await manager.DeleteByProviderKeyPrefixAsync("Role", "ws_%_a[1]\\:", AbortToken);

        // then — only the literal-matching key is removed; wildcard-expanding lookalike survives
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_%_a[1]\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_XX_a1\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — enlisted prefix delete rolls back, then commits
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using (var rolledBack = await _BeginAsync(host, connection))
        {
            await rolledBack.Permissions.DeleteByProviderKeyPrefixAsync("Role", "ws_a:", AbortToken);
            await rolledBack.RollbackAsync();
        }

        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        await using (var committed = await _BeginAsync(host, connection))
        {
            await committed.Permissions.DeleteByProviderKeyPrefixAsync("Role", "ws_a:", AbortToken);
            await committed.CompleteAsync(AbortToken);
        }

        // then — ws_a:* deleted and cache synced; ws_ab:u1 and ws_XX_a1\:u1 remain
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Delete", "Role", "ws_a:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_ab:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await _CountGrantsAsync()).Should().Be(2);
    }

    private async Task<IHost> _StartHostAsync()
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var host = fixture.CreateHost(
            _Schema,
            configureServices: services =>
            {
                // The definition manager takes a lock only for the dynamic store, which these hosts leave off.
                services.AddSingleton(Substitute.For<IDistributedLock>());
                services.AddPermissionDefinitionProvider<UsersPermissionDefinitionProvider>();
            }
        );
        await host.StartAsync(AbortToken);

        return host;
    }

    private async Task<DbConnection> _OpenAsync(string connectionString)
    {
        var connection = fixture.CreateConnection(connectionString);
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private ValueTask<IUnitOfWork> _BeginAsync(IHost host, DbConnection connection)
    {
        return fixture.BeginUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            AbortToken
        );
    }

    private Task<long> _CountGrantsAsync()
    {
        return fixture.CountRowsAsync(_Schema, fixture.GrantsTable(), AbortToken);
    }

    [UsedImplicitly]
    private sealed class UsersPermissionDefinitionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var users = context.AddGroup("Users");
            users.AddChild("Users.Create");
            users.AddChild("Users.Delete");
        }
    }
}
