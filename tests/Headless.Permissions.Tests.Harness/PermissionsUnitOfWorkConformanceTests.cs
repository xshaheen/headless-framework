// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Transactions;
using Headless;
using Headless.Caching;
using Headless.DistributedLocks;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using IsolationLevel = System.Data.IsolationLevel;

namespace Tests;

#pragma warning disable HF2010 // The tests commit a rival save on purpose while a unit is open, to prove how the two meet.

/// <summary>
/// <c>unit.Permissions</c> on every raw-ADO permissions provider: a grant, denial, or subject delete commits or rolls
/// back with the caller's unit, the grant cache keeps its pre-commit value until the unit commits, an observed unit
/// is not replayable, and a unit on another database is refused before any write. Of two versioned saves from one
/// version, one succeeds whatever the units' isolation, only writers of one tenant's one subject wait for each other,
/// and a definition save and every read given no unit stay outside a caller's <see cref="TransactionScope" />.
/// </summary>
public abstract class PermissionsUnitOfWorkConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IPermissionsStorageFixture
{
    private const string _Schema = "permissions_uow";
    private const string _Permission = "Users.Create";
    private static readonly Permission _PermissionKey = new(_Permission);
    private const string _OtherPermission = "Users.Delete";
    private static readonly Permission _OtherPermissionKey = new(_OtherPermission);
    private static readonly string[] _Group = [_Permission, _OtherPermission];

    private readonly IBus _bus = Substitute.For<IBus>();

    /// <summary>Over an empty group and one with a stored value, at each isolation level.</summary>
#pragma warning disable CA1000 // False positive: xUnit reads MemberData from a static member, and no caller names this generic type.
    public static TheoryData<bool, IsolationLevel> GroupAndIsolation
#pragma warning restore CA1000
    {
        get
        {
            var data = new TheoryData<bool, IsolationLevel>();

            foreach (var stored in new[] { false, true })
            {
                data.Add(stored, IsolationLevel.ReadCommitted);
                data.Add(stored, IsolationLevel.RepeatableRead);
                data.Add(stored, IsolationLevel.Serializable);
            }

            return data;
        }
    }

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
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);

            // then an owned unit stays replayable: its block re-runs the write
            unit.IsRetryPrevented.Should().BeFalse();

            // and the cache still holds the pre-commit value while the unit is open
            (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
                .Should()
                .Be(PermissionGrantStatus.Undefined);
        });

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
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.SetAsync(
                [Permission.FromRuntimeName("Users.Create"), Permission.FromRuntimeName("Users.Delete")],
                "Role",
                "admin",
                true,
                AbortToken
            );
            await unit.RollbackAsync();
        });

        // then
        (await _CountGrantsAsync()).Should().Be(0);
        (await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
    }

    [Fact]
    public async Task should_commit_every_scoped_write_with_the_unit_and_announce_only_after_the_commit()
    {
        // given scopes with a stored value for the writes that remove one
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        await _SeedScopesAsync(host.Services.GetRequiredService<IPermissionManager>());
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when
        await fixture.RunUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            async (unit, cancellationToken) =>
            {
                await _WriteScopesAsync(unit.Permissions, cancellationToken);

                // then nothing is announced while the unit is open
                _bus.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        // and the commit stores every write and announces each one
        (await _ReadScopesAsync(host)).Should().Equal(_ScopesAfterWrites);
        _bus.ReceivedCalls().Should().HaveCount(12);
    }

    [Fact]
    public async Task should_store_and_announce_every_scoped_write_once_when_the_block_is_rehearsed()
    {
        // given a host that rehearses, as an application does in Test
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(rehearses: true);
        await _SeedScopesAsync(host.Services.GetRequiredService<IPermissionManager>());
        _bus.ClearReceivedCalls();
        var passes = 0;

        // when
        await fixture.RunReplayableUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            async (unit, cancellationToken) =>
            {
                passes++;
                await _WriteScopesAsync(unit.Permissions, cancellationToken);

                // then the pass that rolled back announced nothing
                _bus.ReceivedCalls().Should().BeEmpty();
            },
            AbortToken
        );

        // and the pass that committed stores every write and announces each one once
        passes.Should().Be(2);
        (await _ReadScopesAsync(host)).Should().Equal(_ScopesAfterWrites);
        _bus.ReceivedCalls().Should().HaveCount(12);
    }

    [Fact]
    public async Task should_discard_every_scoped_write_when_the_unit_rolls_back()
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        await _SeedScopesAsync(host.Services.GetRequiredService<IPermissionManager>());
        var before = await _ReadScopesAsync(host);
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when the block throws after its last write
        var act = async () =>
            await fixture.RunUnitOfWorkAsync(
                host.Services.GetRequiredService<IUnitOfWorkFactory>(),
                connection,
                async (unit, cancellationToken) =>
                {
                    await _WriteScopesAsync(unit.Permissions, cancellationToken);
                    throw new TimeoutException("The block failed.");
                },
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<TimeoutException>();
        (await _ReadScopesAsync(host)).Should().Equal(before).And.HaveCount(8);
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_replace_a_denial_and_delete_a_subject_inside_one_unit()
    {
        // given a committed denial
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        await manager.RevokeFromRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        var store = host.Services.GetRequiredService<IPermissionGrantStore>();
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when the unit flips it to a grant, then commits
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        });

        var afterGrant = await store.IsGrantedAsync("Users.Create", "Role", "admin", AbortToken);

        // and a second unit deletes the subject
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.DeleteAsync("Role", "admin", AbortToken);
        });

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
        await unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);

        // then
        unit.IsRetryPrevented.Should().BeTrue();
        (await _CountGrantsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_leave_an_observed_unit_replayable_and_usable_when_a_key_does_not_fit()
    {
        // given a transaction the caller commits itself
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = fixture.EnlistUnitOfWork(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            transaction
        );

        // when
        var act = () =>
            unit.Permissions.GrantToRoleAsync(
                Permission.FromRuntimeName("Users.Create"),
                new string('r', 65),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*PermissionGrantsProviderKeyMaxLength*");
        unit.IsRetryPrevented.Should().BeFalse();
        await unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);
        (await _CountGrantsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_a_unit_on_another_database_before_writing()
    {
        // given
        using var host = await _StartHostAsync();
        await using var connection = await _OpenAsync(fixture.OtherDatabaseConnectionString);
        await _RunAsync(host, connection, async unit =>
        {
            // when
            var act = () =>
                unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);

            // then
            await act.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage($"*database '{connection.Database}'*");
            unit.State.Should().Be(UnitOfWorkState.Active);
            (await _CountGrantsAsync()).Should().Be(0);

            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_read_batch_names_and_provider_keys_enlisted_seeing_uncommitted_changes_and_tenant_isolation()
    {
        // given committed grants across roles, providers, and tenants
        var tenant = new TestCurrentTenant { Id = "tenant-a" };
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(tenant);
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();

        var roleACreate = new PermissionGrantRecord(
            Guid.NewGuid(),
            _Permission,
            PermissionGrantProviderNames.Role,
            "role-a",
            isGranted: true,
            tenantId: "tenant-a"
        );
        var roleAUpdate = new PermissionGrantRecord(
            Guid.NewGuid(),
            "Users.Update",
            PermissionGrantProviderNames.Role,
            "role-a",
            isGranted: true,
            tenantId: "tenant-a"
        );
        var roleBDelete = new PermissionGrantRecord(
            Guid.NewGuid(),
            _OtherPermission,
            PermissionGrantProviderNames.Role,
            "role-b",
            isGranted: false,
            tenantId: "tenant-a"
        );
        var roleCCreate = new PermissionGrantRecord(
            Guid.NewGuid(),
            _Permission,
            PermissionGrantProviderNames.Role,
            "role-c",
            isGranted: true,
            tenantId: "tenant-a"
        );
        var userRoleACreate = new PermissionGrantRecord(
            Guid.NewGuid(),
            _Permission,
            PermissionGrantProviderNames.User,
            "role-a",
            isGranted: true,
            tenantId: "tenant-a"
        );
        var otherTenantRoleACreate = new PermissionGrantRecord(
            Guid.NewGuid(),
            _Permission,
            PermissionGrantProviderNames.Role,
            "role-a",
            isGranted: false,
            tenantId: "tenant-b"
        );
        var otherTenantRoleBDelete = new PermissionGrantRecord(
            Guid.NewGuid(),
            _OtherPermission,
            PermissionGrantProviderNames.Role,
            "role-b",
            isGranted: true,
            tenantId: "tenant-b"
        );
        var hostRoleACreate = new PermissionGrantRecord(
            Guid.NewGuid(),
            _Permission,
            PermissionGrantProviderNames.Role,
            "role-a",
            isGranted: true,
            tenantId: null
        );

        await repository.InsertManyAsync(
            [
                roleACreate,
                roleAUpdate,
                roleBDelete,
                roleCCreate,
                userRoleACreate,
                otherTenantRoleACreate,
                otherTenantRoleBDelete,
                hostRoleACreate,
            ],
            AbortToken
        );

        string[] names = [_Permission, _OtherPermission];
        string[] roles = ["role-a", "role-b"];
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when — mutate inside a unit that rolls back
        await _RunAsync(host, connection, async unit =>
        {
            var roleBCreate = new PermissionGrantRecord(
                Guid.NewGuid(),
                _Permission,
                PermissionGrantProviderNames.Role,
                "role-b",
                isGranted: true,
                tenantId: "tenant-a"
            );
            var roleBDeleteFlipped = new PermissionGrantRecord(
                Guid.NewGuid(),
                _OtherPermission,
                PermissionGrantProviderNames.Role,
                "role-b",
                isGranted: true,
                tenantId: "tenant-a"
            );

            await repository.DeleteManyEnlistedAsync(unit, [roleACreate, roleBDelete], AbortToken);
            await repository.InsertManyEnlistedAsync(unit, [roleBCreate, roleBDeleteFlipped], AbortToken);

            // then — enlisted read sees uncommitted insert, flip, and delete for tenant-a only
            var tenantAResult = await repository.GetListEnlistedAsync(
                unit,
                names,
                PermissionGrantProviderNames.Role,
                roles,
                AbortToken
            );
            tenantAResult.Select(x => x.Id).Should().BeEquivalentTo([roleBCreate.Id, roleBDeleteFlipped.Id]);
            tenantAResult.Should().OnlyContain(x => x.TenantId == "tenant-a" && x.IsGranted);

            // and switching tenant inside the same transaction isolates to that tenant or host
            using (tenant.Change("tenant-b"))
            {
                var tenantBResult = await repository.GetListEnlistedAsync(
                    unit,
                    names,
                    PermissionGrantProviderNames.Role,
                    roles,
                    AbortToken
                );
                tenantBResult
                    .Select(x => x.Id)
                    .Should()
                    .BeEquivalentTo([otherTenantRoleACreate.Id, otherTenantRoleBDelete.Id]);
            }

            using (tenant.Change(null))
            {
                var hostResult = await repository.GetListEnlistedAsync(
                    unit,
                    names,
                    PermissionGrantProviderNames.Role,
                    roles,
                    AbortToken
                );
                hostResult.Should().ContainSingle().Which.Id.Should().Be(hostRoleACreate.Id);
            }

            // and empty filters return empty without error on a live unit
            (await repository.GetListEnlistedAsync(unit, [], PermissionGrantProviderNames.Role, roles, AbortToken))
                .Should()
                .BeEmpty();
            (await repository.GetListEnlistedAsync(unit, names, PermissionGrantProviderNames.Role, [], AbortToken))
                .Should()
                .BeEmpty();

            await unit.RollbackAsync();
        });

        // then — rollback discarded uncommitted writes and restored deleted rows
        var afterRollback = await repository.GetListAsync(names, PermissionGrantProviderNames.Role, roles, AbortToken);
        afterRollback.Select(x => x.Id).Should().BeEquivalentTo([roleACreate.Id, roleBDelete.Id]);

        // when — commit the enlisted insert and delete in a second unit
        var committedRoleBCreate = new PermissionGrantRecord(
            Guid.NewGuid(),
            _Permission,
            PermissionGrantProviderNames.Role,
            "role-b",
            isGranted: true,
            tenantId: "tenant-a"
        );
        List<PermissionGrantRecord> inCommitUnit = [];

        await _RunAsync(host, connection, async unit =>
        {
            await repository.DeleteManyEnlistedAsync(unit, [roleACreate], AbortToken);
            await repository.InsertManyEnlistedAsync(unit, [committedRoleBCreate], AbortToken);
            inCommitUnit = await repository.GetListEnlistedAsync(
                unit,
                names,
                PermissionGrantProviderNames.Role,
                roles,
                AbortToken
            );
        });

        // then — post-commit autonomous read matches what the enlisted read observed inside the unit
        var afterCommit = await repository.GetListAsync(names, PermissionGrantProviderNames.Role, roles, AbortToken);
        inCommitUnit.Select(x => x.Id).Should().BeEquivalentTo([committedRoleBCreate.Id, roleBDelete.Id]);
        afterCommit.Select(x => x.Id).Should().BeEquivalentTo(inCommitUnit.Select(x => x.Id));
    }

    [Fact]
    public async Task should_refuse_enlisted_batch_names_and_provider_keys_read_on_another_database()
    {
        // given
        using var host = await _StartHostAsync();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        await using var connection = await _OpenAsync(fixture.OtherDatabaseConnectionString);

        await _RunAsync(host, connection, async unit =>
        {
            // when
            Func<Task<List<PermissionGrantRecord>>>[] calls =
            [
                () =>
                    repository.GetListEnlistedAsync(
                        unit,
                        [_Permission],
                        PermissionGrantProviderNames.Role,
                        ["admin"],
                        AbortToken
                    ),
                () =>
                    repository.GetListEnlistedAsync(unit, [], PermissionGrantProviderNames.Role, ["admin"], AbortToken),
                () =>
                    repository.GetListEnlistedAsync(
                        unit,
                        [_Permission],
                        PermissionGrantProviderNames.Role,
                        [],
                        AbortToken
                    ),
            ];

            // then
            foreach (var call in calls)
            {
                await call.Should()
                    .ThrowAsync<InvalidOperationException>()
                    .WithMessage($"*database '{connection.Database}'*");
            }

            unit.State.Should().Be(UnitOfWorkState.Active);
            await unit.RollbackAsync();
        });
    }

    [Fact]
    public async Task should_selectively_unset_one_permission_without_removing_other_grants_and_respect_rollback()
    {
        // given — grant two permissions to the role
        using var host = await _StartHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        await manager.SetAndCommitAsync(
            [Permission.FromRuntimeName("Users.Create"), Permission.FromRuntimeName("Users.Delete")],
            PermissionGrantProviderNames.Role,
            "admin",
            isGranted: true,
            AbortToken
        );
        (await _CountGrantsAsync()).Should().Be(2);

        // when — unset one permission inside a rolled-back unit of work
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async rolledBack =>
        {
            await rolledBack.Permissions.UnsetForRoleAsync(
                Permission.FromRuntimeName("Users.Create"),
                "admin",
                AbortToken
            );
            await rolledBack.RollbackAsync();
        });

        // then — rollback leaves both rows intact
        (await _CountGrantsAsync()).Should().Be(2);

        // when — commit the selective unset of Users.Create only
        await _RunAsync(host, connection, async committed =>
        {
            await committed.Permissions.UnsetForRoleAsync(
                Permission.FromRuntimeName("Users.Create"),
                "admin",
                AbortToken
            );
        });

        // then — only Users.Delete remains
        (await _CountGrantsAsync()).Should().Be(1);

        // when — unset the remaining permission via IPermissionManager.UnsetAndCommitAsync (and unsetting an already-absent name is a no-op)
        await manager.UnsetAndCommitAsync(
            Permission.FromRuntimeName("Users.Delete"),
            PermissionGrantProviderNames.Role,
            "admin",
            AbortToken
        );
        await manager.UnsetAndCommitAsync(
            Permission.FromRuntimeName("Users.Delete"),
            PermissionGrantProviderNames.Role,
            "admin",
            AbortToken
        );

        // then — all rows removed cleanly
        (await _CountGrantsAsync()).Should().Be(0);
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
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when one grant is unset autonomously and the other inside a unit
        await manager.UnsetForRoleAndCommitAsync(Permission.FromRuntimeName("Users.Retired"), "admin", AbortToken);

        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.UnsetForRoleAsync(Permission.FromRuntimeName("Users.Retired"), "editor", AbortToken);
        });

        // and unsetting the now absent grant again does nothing
        await manager.UnsetForRoleAndCommitAsync(Permission.FromRuntimeName("Users.Retired"), "admin", AbortToken);

        // then only the defined permission's grant remains
        (await repository.GetListAsync("Role", "admin", AbortToken))
            .Should()
            .ContainSingle(x => x.Name == "Users.Create");
        (await repository.GetListAsync("Role", "editor", AbortToken)).Should().BeEmpty();

        // and setting the retired name still throws, autonomously and inside a unit, without writing
        var set = () =>
            manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Retired"), "admin", AbortToken);
        await set.Should().ThrowAsync<ConflictException>();

        await _RunAsync(host, connection, async unit =>
        {
            var enlistedSet = () =>
                unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Retired"), "admin", AbortToken);
            await enlistedSet.Should().ThrowAsync<ConflictException>();

            await unit.RollbackAsync();
        });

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
        await manager.SetAndCommitAsync(
            [Permission.FromRuntimeName("Users.Create"), Permission.FromRuntimeName("Users.Delete")],
            "Role",
            "admin",
            isGranted: true,
            AbortToken
        );
        await manager.SetAndCommitAsync(
            [Permission.FromRuntimeName("Users.Create"), Permission.FromRuntimeName("Users.Delete")],
            "Role",
            "editor",
            isGranted: true,
            AbortToken
        );
        Permission[] batch = [Permission.FromRuntimeName("Users.Retired"), Permission.FromRuntimeName("Users.Create")];
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when the batch is unset autonomously for one role and inside a unit for the other
        await manager.UnsetAndCommitAsync(batch, PermissionGrantProviderNames.Role, "admin", AbortToken);

        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.UnsetAsync(batch, PermissionGrantProviderNames.Role, "editor", AbortToken);
        });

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
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "batch-1", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Delete"), "batch-2", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "batch-3", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "batch-keep", AbortToken);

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
        await manager.DeleteAndCommitAsync("Role", ["batch-1", "batch-2"], AbortToken);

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
        await _RunAsync(host, connection, async rolledBack =>
        {
            await rolledBack.Permissions.DeleteAsync("Role", ["batch-3"], AbortToken);
            await rolledBack.RollbackAsync();
        });

        (await store.IsGrantedAsync("Users.Create", "Role", "batch-3", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        await _RunAsync(host, connection, async committed =>
        {
            await committed.Permissions.DeleteAsync("Role", ["batch-3"], AbortToken);
        });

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
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "ws_a:u1", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Delete"), "ws_a:u2", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "WS_A:u1", AbortToken);
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "ws_ab:u1", AbortToken);
        await manager.GrantToRoleAndCommitAsync(
            Permission.FromRuntimeName("Users.Create"),
            "ws_%_a[1]\\:u1",
            AbortToken
        );
        await manager.GrantToRoleAndCommitAsync(
            Permission.FromRuntimeName("Users.Create"),
            "ws_XX_a[1]\\:u1",
            AbortToken
        );
        await manager.GrantToRoleAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "ws_%_a1\\:u1", AbortToken);

        // Warm caches
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_%_a[1]\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_XX_a[1]\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_%_a1\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — autonomous prefix delete with literal wildcard characters (isolated '%' and '[' decoys survive)
        await manager.DeleteByProviderKeyPrefixAndCommitAsync("Role", "ws_%_a[1]\\:", AbortToken);

        // then — only the literal-matching key is removed; wildcard-expanding lookalikes survive
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_%_a[1]\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_XX_a[1]\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_%_a1\\:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — enlisted prefix delete rolls back, then commits
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async rolledBack =>
        {
            await rolledBack.Permissions.DeleteByProviderKeyPrefixAsync("Role", "ws_a:", AbortToken);
            await rolledBack.RollbackAsync();
        });

        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        await _RunAsync(host, connection, async committed =>
        {
            await committed.Permissions.DeleteByProviderKeyPrefixAsync("Role", "ws_a:", AbortToken);
        });

        // then — ws_a:* deleted and cache synced; WS_A:u1, ws_ab:u1, and both wildcard decoys remain
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Delete", "Role", "ws_a:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Users.Create", "Role", "WS_A:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Users.Create", "Role", "ws_ab:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await _CountGrantsAsync()).Should().Be(4);
    }

    [Fact]
    public async Task should_commit_a_versioned_save_with_the_callers_own_writes()
    {
        // given a group with one stored denial, a warm cache, and a table the caller owns
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        await manager.RevokeFromRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
        (await _StatusAsync(host)).Should().Be(PermissionGrantStatus.Prohibited);
        var read = await _ReadGroupAsync(manager);
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        var ordersTable = fixture.QualifyTable(_Schema, "orders");
        await _ExecuteAsync(connection, null, $"CREATE TABLE {ordersTable} (id int NOT NULL)");
        string version;

        // when
        await using (var transaction = await connection.BeginTransactionAsync(AbortToken))
        await using (var unit = _Enlist(host, connection, transaction))
        {
            await _ExecuteAsync(connection, transaction, $"INSERT INTO {ordersTable} (id) VALUES (1)");
            version = await _SaveAsync(unit, (true, false), read.Version);

            // then nothing shows outside the unit before the commit, and the unit cannot replay without the check
            unit.IsRetryPrevented.Should().BeTrue();
            (await _StatusAsync(host)).Should().Be(PermissionGrantStatus.Prohibited);
            _bus.ReceivedCalls().Should().BeEmpty();

            await transaction.CommitAsync(AbortToken);
            await unit.CompleteAsync(AbortToken);
        }

        // and the commit publishes the grants, the version, the announcement, and the caller's row together
        var stored = await _ReadGroupAsync(manager);
        _States(stored).Should().Equal(true, false);
        stored.Version.Should().Be(version).And.NotBe(read.Version);
        (await _StatusAsync(host)).Should().Be(PermissionGrantStatus.Granted);
        _bus.ReceivedCalls().Should().ContainSingle();
        (await _CountOrdersAsync(connection)).Should().Be(1);
    }

    [Fact]
    public async Task should_discard_a_versioned_save_when_the_unit_rolls_back()
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        await manager.RevokeFromRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
        var read = await _ReadGroupAsync(manager);
        _bus.ClearReceivedCalls();
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        var ordersTable = fixture.QualifyTable(_Schema, "orders");
        await _ExecuteAsync(connection, null, $"CREATE TABLE {ordersTable} (id int NOT NULL)");

        // when
        await using (var transaction = await connection.BeginTransactionAsync(AbortToken))
        await using (var unit = _Enlist(host, connection, transaction))
        {
            await _ExecuteAsync(connection, transaction, $"INSERT INTO {ordersTable} (id) VALUES (1)");
            await _SaveAsync(unit, (true, false), read.Version);
            await transaction.RollbackAsync(AbortToken);
            await unit.RollbackAsync();
        }

        // then
        (await _ReadGroupAsync(manager)).Should().BeEquivalentTo(read);
        (await _StatusAsync(host)).Should().Be(PermissionGrantStatus.Prohibited);
        _bus.ReceivedCalls().Should().BeEmpty();
        (await _CountOrdersAsync(connection)).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(GroupAndIsolation))]
    public async Task should_let_one_of_two_enlisted_saves_from_the_same_version_succeed(
        bool stored,
        IsolationLevel isolation
    )
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given two transactions that both began, and on PostgreSQL took their snapshot, before either saved
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();

        if (stored)
        {
            await manager.RevokeFromRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
        }

        var read = await _ReadGroupAsync(manager);
        await using var firstConnection = await _OpenAsync(fixture.ConnectionString);
        await using var secondConnection = await _OpenAsync(fixture.ConnectionString);
        await using var firstTransaction = await firstConnection.BeginTransactionAsync(isolation, AbortToken);
        await using var secondTransaction = await secondConnection.BeginTransactionAsync(isolation, AbortToken);
        await _ExecuteAsync(firstConnection, firstTransaction, "SELECT 1");
        await _ExecuteAsync(secondConnection, secondTransaction, "SELECT 1");
        await using var first = _Enlist(host, firstConnection, firstTransaction);
        await using var second = _Enlist(host, secondConnection, secondTransaction);

        // when each sets a different name and leaves the other empty, so over an empty group they write no common row
        await _SaveAsync(first, (true, null), read.Version);
        var losing = saveSecondAsync();
        await _WaitUntilBlockedAsync(losing);
        await firstTransaction.CommitAsync(AbortToken);
        await first.CompleteAsync(AbortToken);

        // then
        var act = () => losing;
        (await act.Should().ThrowExactlyAsync<VersionMismatchException>())
            .Which.Error.Code.Should()
            .Be("g:permission_version_mismatch");
        _States(await _ReadGroupAsync(manager)).Should().Equal(true, null);

        // Rolls back as soon as the save fails, as a caller does: on SQL Server the winner's cache refresh reads the group
        // after its commit, and would wait for the locks a losing unit still held.
        async Task saveSecondAsync()
        {
            try
            {
                await _SaveAsync(second, (null, false), read.Version);
            }
            finally
            {
                await secondTransaction.RollbackAsync(AbortToken);
                await second.RollbackAsync();
            }
        }
    }

    [Fact]
    public async Task should_let_the_waiting_save_succeed_when_the_first_unit_rolls_back()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var read = await _ReadGroupAsync(manager);
        await using var firstConnection = await _OpenAsync(fixture.ConnectionString);
        await using var secondConnection = await _OpenAsync(fixture.ConnectionString);
        await using var first = await _BeginAsync(host, firstConnection);
        await using var second = await _BeginAsync(host, secondConnection);

        // when
        await _SaveAsync(first, (true, null), read.Version);
#pragma warning disable CA2025 // False positive: the save is awaited below, before its unit is disposed.
        var waiting = _SaveAsync(second, (null, false), read.Version);
#pragma warning restore CA2025
        await _WaitUntilBlockedAsync(waiting);
        await first.RollbackAsync();
        var version = await waiting;
        await second.CompleteAsync(AbortToken);

        // then
        var stored = await _ReadGroupAsync(manager);
        stored.Version.Should().Be(version);
        _States(stored).Should().Equal(null, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_let_an_enlisted_save_win_over_an_injected_save_from_the_same_version(bool stored)
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();

        if (stored)
        {
            await manager.RevokeFromRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
        }

        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> losing = null!;
        await _RunAsync(host, connection, async unit =>
        {
            // when the injected save starts while the unit holds the group
            await _SaveAsync(unit, (true, null), read.Version);
            losing = manager.SetVersionedAndCommitAsync(
                _Values((null, false)),
                "Role",
                "admin",
                read.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(losing);
        });

        // then
        var act = () => losing;
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        _States(await _ReadGroupAsync(manager)).Should().Equal(true, null);
    }

    [Fact]
    public async Task should_fail_a_versioned_save_that_waited_for_an_ordinary_write()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given an ordinary write of a name the group had no record for, not committed yet
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> losing = null!;
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.GrantToRoleAsync(_PermissionKey, "admin", AbortToken);

            // when a versioned save starts from the version read before it
            losing = manager.SetVersionedAndCommitAsync(
                _Values((null, false)),
                "Role",
                "admin",
                read.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(losing);
        });

        // then
        var act = () => losing;
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        _States(await _ReadGroupAsync(manager)).Should().Equal(true, null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_a_versioned_save_whose_snapshot_hides_a_newer_write(bool scopeWrittenBefore)
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given a transaction whose snapshot was taken before another write committed, so every read it makes still
        // returns the version the caller holds
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();

        if (scopeWrittenBefore)
        {
            // Cleared again, so only the lock row stays: two writes of one stored grant would conflict without it.
            await manager.RevokeFromRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
            await manager.UnsetAndCommitAsync(_PermissionKey, "Role", "admin", AbortToken);
        }

        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await fixture.BeginSnapshotAsync(connection, AbortToken);
        await using var unit = _Enlist(host, connection, transaction);
        await host
            .Services.GetRequiredService<IPermissionGrantRepository>()
            .GetListEnlistedAsync(unit, "Role", "admin", AbortToken);
        await manager.GrantToRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);

        // when
        var act = async () => await _SaveAsync(unit, (null, false), read.Version);

        // then
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        await transaction.RollbackAsync(AbortToken);
        await unit.RollbackAsync();
        _States(await _ReadGroupAsync(manager)).Should().Equal(true, null);
    }

    [Fact]
    public async Task should_save_two_groups_of_one_scope_one_after_the_other()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given two groups that share no name
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var create = await readAsync(_Permission);
        var delete = await readAsync(_OtherPermission);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> waiting = null!;
        await _RunAsync(host, connection, async unit =>
        {
            // when the second save waits for the first
            await unit.Permissions.SetVersionedAsync(
                new Dictionary<string, bool?>(StringComparer.Ordinal) { [_Permission] = true },
                "Role",
                "admin",
                create.Version,
                AbortToken
            );
            waiting = manager.SetVersionedAndCommitAsync(
                new Dictionary<string, bool?>(StringComparer.Ordinal) { [_OtherPermission] = false },
                "Role",
                "admin",
                delete.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(waiting);
        });
        await waiting;

        // then
        _States(await _ReadGroupAsync(manager)).Should().Equal(true, false);

        Task<VersionedPermissionGrants> readAsync(string name)
        {
            return manager.GetVersionedAsync([Permission.FromRuntimeName(name)], "Role", "admin", AbortToken);
        }
    }

    [Fact]
    public async Task should_never_write_a_row_for_a_name_that_stays_empty()
    {
        // given a trigger that counts every insert into the grants table
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();

        if (fixture.SupportsStatementInsertCounter)
        {
            await fixture.CreateInsertCommandCounterAsync(_Schema, AbortToken);
        }

        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);

        // when one save changes nothing and one sets a single name
        await _RunAsync(host, connection, async unit =>
        {
            var version = await _SaveAsync(unit, (null, null), read.Version);
            await _SaveAsync(unit, (true, null), version);
        });

        // then
        if (fixture.SupportsStatementInsertCounter)
        {
            (await fixture.ReadInsertCommandCountAsync(_Schema, AbortToken)).Should().Be(1);
        }

        (await _CountGrantsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_not_make_two_tenants_or_the_host_wait_for_each_other()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given a role name every tenant already uses, because the first write of a new role on SQL Server also waits for
        // its neighbors, and a unit that holds it for one tenant
        var tenant = new TestCurrentTenant { Id = "tenant-a" };
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(tenant);
        var manager = host.Services.GetRequiredService<IPermissionManager>();

        foreach (var id in new[] { "tenant-a", "tenant-b", null })
        {
            using (tenant.Change(id))
            {
                await manager.GrantToRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
            }
        }

        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async unit =>
        {
            await _HoldUnchangedAsync(manager, unit, "admin");

            // when another tenant and the host write the same role before the unit ends
            using (tenant.Change("tenant-b"))
            {
                await manager.RevokeFromRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
            }

            using (tenant.Change(null))
            {
                await manager.RevokeFromRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
            }
        });

        // then each wrote its own grant under its own lock row
        (await _CountGrantsAsync()).Should().Be(3);
        (await _CountScopesAsync()).Should().Be(3);
    }

    [Fact]
    public async Task should_ignore_another_tenants_records_in_a_delete_without_locking_them()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given a unit that holds a role of one tenant
        var tenant = new TestCurrentTenant { Id = "tenant-a" };
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync(tenant);
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        var held = _Record("admin", "tenant-a");
        var neverLocked = _Record("auditor", "tenant-a");
        var own = _Record("admin", "tenant-b");
        await repository.InsertAsync(held, AbortToken);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await _RunAsync(host, connection, async unit =>
        {
            await _HoldUnchangedAsync(host.Services.GetRequiredService<IPermissionManager>(), unit, "admin");

            // when another tenant deletes its own record together with records of the first tenant
            using (tenant.Change("tenant-b"))
            {
                await repository.InsertAsync(own, AbortToken);
                await repository.DeleteManyAsync([held, neverLocked, own], AbortToken);
            }
        });

        // then only its own record is gone, and the other tenant's untouched role has no lock row
        (await repository.GetListAsync("Role", "admin", AbortToken))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(held.Id);
        (await _CountGrantsAsync()).Should().Be(1);
        (await _CountScopesAsync()).Should().Be(2);
    }

    [Fact]
    public async Task should_finish_two_bulk_deletes_that_list_the_same_subjects_in_opposite_orders()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given two deletes of different grants of the same roles, both waiting for a unit that holds the first role
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        string[] roles = ["admin", "auditor", "editor"];
        var creates = roles.Select(role => _Record(role)).ToArray();
        var deletes = roles.Select(role => _Record(role, name: _OtherPermission)).Reverse().ToArray();
        await repository.InsertManyAsync([.. creates, .. deletes], AbortToken);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task first = null!;
        Task second = null!;
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Update"), "admin", AbortToken);

            // when
            first = repository.DeleteManyAsync(creates, AbortToken);
            second = repository.DeleteManyAsync(deletes, AbortToken);
            await _WaitUntilBlockedAsync(Task.WhenAny(first, second), sessions: 2);
        });
        await Task.WhenAll(first, second);

        // then neither was a deadlock victim, and only the unit's grant remains
        (await _CountGrantsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_fail_a_versioned_save_that_waited_for_a_delete_by_key_prefix()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given a prefix delete that covers the group's subject, not committed yet
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        await manager.GrantToRoleAndCommitAsync(_PermissionKey, "admin", AbortToken);
        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        Task<string> losing = null!;
        await _RunAsync(host, connection, async unit =>
        {
            await unit.Permissions.DeleteByProviderKeyPrefixAsync("Role", "adm", AbortToken);

            // when a versioned save starts from the version read before it
            losing = manager.SetVersionedAndCommitAsync(
                _Values((true, false)),
                "Role",
                "admin",
                read.Version,
                AbortToken
            );
            await _WaitUntilBlockedAsync(losing);
        });

        // then
        var act = () => losing;
        await act.Should().ThrowExactlyAsync<VersionMismatchException>();
        (await _CountGrantsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_return_the_checked_version_when_another_write_commits_during_an_unchanged_save()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given an ordinary write that commits right after the save read the group to check its version
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var read = await _ReadGroupAsync(manager);
        using var probe = new CommandProbe(() =>
            manager.GrantToRoleAndCommitAsync(_PermissionKey, "admin", AbortToken)
        );

        // when
        var version = await host
            .Services.GetRequiredService<IPermissionGrantRepository>()
            .SaveIfVersionAsync(_Group, "Role", "admin", read.Version, [], [], AbortToken);

        // then the caller does not get the version of values it never saw, so its next save still fails
        probe.Fired.Should().BeTrue();
        version.Should().Be(read.Version).And.NotBe((await _ReadGroupAsync(manager)).Version);
    }

    [Fact]
    public async Task should_hold_the_scope_of_an_unchanged_enlisted_save_until_the_unit_ends()
    {
        _SkipUnlessConcurrentWriteBlocking();

        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var manager = host.Services.GetRequiredService<IPermissionManager>();
        var read = await _ReadGroupAsync(manager);
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = _Enlist(host, connection, transaction);

        // when a rival saves the same group before the unit that changed nothing ends
        (await _SaveAsync(unit, (null, null), read.Version)).Should().Be(read.Version);
        var waiting = manager.SetVersionedAndCommitAsync(
            _Values((null, false)),
            "Role",
            "admin",
            read.Version,
            AbortToken
        );
        await _WaitUntilBlockedAsync(waiting);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);
        await waiting;

        // then a replay cannot skip the check either
        unit.IsRetryPrevented.Should().BeTrue();
        _States(await _ReadGroupAsync(manager)).Should().Equal(null, false);
    }

    [Fact]
    public async Task should_keep_saved_definitions_when_a_callers_transaction_scope_rolls_back()
    {
        // given
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var definitions = host.Services.GetRequiredService<IPermissionDefinitionRecordRepository>();
        var group = new PermissionGroupDefinitionRecord(Guid.NewGuid(), "Users", "Users");
        var permission = new PermissionDefinitionRecord(Guid.NewGuid(), "Users", _Permission, null, _Permission);

        // when (the reads come first, because one that joined the scope would hold locks the save then waits for)
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await definitions.GetGroupsListAsync(AbortToken)).Should().BeEmpty();
            (await definitions.GetPermissionsListAsync(AbortToken)).Should().BeEmpty();
            await definitions.SaveAsync([group], [], [], [permission], [], [], AbortToken);
        }

        // then
        (await definitions.GetPermissionsListAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be(_Permission);
    }

    [Fact]
    public async Task should_let_a_callers_transaction_scope_commit_when_the_stores_are_read_inside_it()
    {
        // given (the caller's own connection joins the scope, as a repository's connection does)
        using var provisioned = await _StartHostAsync();
        using var host = await _StartStoreHostAsync();
        var grants = host.Services.GetRequiredService<IPermissionGrantRepository>();
        var definitions = host.Services.GetRequiredService<IPermissionDefinitionRecordRepository>();
        string[] roles = ["admin", "editor"];

        // when (a read that joined too would make this a distributed commit, which fails here on either database)
        var act = async () =>
        {
            using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            await using var connection = await _OpenAsync(fixture.ConnectionString);
            await grants.FindAsync(_Permission, "Role", "admin", AbortToken);
            await grants.GetListAsync("Role", "admin", AbortToken);
            await grants.GetListAsync("Role", roles, AbortToken);
            await grants.GetListAsync(_Group, "Role", "admin", AbortToken);
            await grants.GetListAsync(_Group, "Role", roles, AbortToken);
            await grants.GetListByProviderKeyPrefixAsync("Role", "adm", AbortToken);
            await definitions.GetGroupsListAsync(AbortToken);
            await definitions.GetPermissionsListAsync(AbortToken);
            scope.Complete();
        };

        // then
        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Waits until the database reports <paramref name="sessions"/> sessions blocked by another one, so a test releases
    /// the holder only after its rivals wait. It stops early when a rival already finished, which the assertion reports.
    /// </summary>
    private async Task _WaitUntilBlockedAsync(Task rival, int sessions = 1)
    {
        await using var connection = await _OpenAsync(fixture.ConnectionString);
        await using var command = connection.CreateCommand();
        command.CommandText = fixture.BlockedSessionsSql;

        while (Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture) < sessions)
        {
            rival.IsCompleted.Should().BeFalse("the rival must wait for the unit that holds the scope");
        }
    }

    /// <summary>
    /// Holds the role's lock row without writing a grant. SQL Server may scan an almost empty grants table, and would
    /// then wait on another transaction's uncommitted grant whatever the lock rows say.
    /// </summary>
    private async Task _HoldUnchangedAsync(IPermissionManager manager, IUnitOfWork unit, string role)
    {
        var group = await manager.GetVersionedAsync(
            [Permission.FromRuntimeName(_OtherPermission)],
            "Role",
            role,
            AbortToken
        );
        await unit.Permissions.SetVersionedAsync(group.Grants, "Role", role, group.Version, AbortToken);
    }

    private static PermissionGrantRecord _Record(string role, string? tenantId = null, string name = _Permission)
    {
        return new PermissionGrantRecord(Guid.NewGuid(), name, "Role", role, isGranted: true, tenantId);
    }

    private static async Task<PermissionGrantStatus> _StatusAsync(IHost host)
    {
        return await host
            .Services.GetRequiredService<IPermissionGrantStore>()
            .IsGrantedAsync(_Permission, "Role", "admin", AbortToken);
    }

    private static IEnumerable<bool?> _States(VersionedPermissionGrants group)
    {
        return _Group.Select(name => group.Grants[name]);
    }

    private Task<long> _CountScopesAsync()
    {
        return fixture.CountRowsAsync(_Schema, fixture.ScopesTable(), AbortToken);
    }

    private static Task<string> _SaveAsync(IUnitOfWork unit, (bool? Create, bool? Delete) values, string version)
    {
        return unit.Permissions.SetVersionedAsync(_Values(values), "Role", "admin", version, AbortToken);
    }

    private static Dictionary<string, bool?> _Values((bool? Create, bool? Delete) values)
    {
        return new(StringComparer.Ordinal) { [_Permission] = values.Create, [_OtherPermission] = values.Delete };
    }

    private static Task<VersionedPermissionGrants> _ReadGroupAsync(IPermissionManager manager)
    {
        return manager.GetVersionedAsync([.. _Group.Select(Permission.FromRuntimeName)], "Role", "admin", AbortToken);
    }

    private static readonly string[] _ScopeWrites =
    [
        "grant",
        "grant-all",
        "revoke",
        "revoke-all",
        "unset",
        "unset-all",
    ];

    /// <summary>What <see cref="_WriteScopesAsync"/> leaves over <see cref="_SeedScopesAsync"/>, in reading order.</summary>
    private static readonly string[] _ScopesAfterWrites =
    [
        "user-grant Users.Create=True",
        "user-grant-all Users.Create=True",
        "user-grant-all Users.Delete=True",
        "user-revoke Users.Create=False",
        "user-revoke-all Users.Create=False",
        "user-revoke-all Users.Delete=False",
        "user-unset Users.Delete=True",
        "role-grant Users.Create=True",
        "role-grant-all Users.Create=True",
        "role-grant-all Users.Delete=True",
        "role-revoke Users.Create=False",
        "role-revoke-all Users.Create=False",
        "role-revoke-all Users.Delete=False",
        "role-unset Users.Delete=True",
    ];

    private static async Task _SeedScopesAsync(IPermissionManager manager)
    {
        Permission[] both = [_PermissionKey, _OtherPermissionKey];
        await manager.GrantToUserAndCommitAsync(both, "user-unset", AbortToken);
        await manager.GrantToUserAndCommitAsync(both, "user-unset-all", AbortToken);
        await manager.GrantToRoleAndCommitAsync(both, "role-unset", AbortToken);
        await manager.GrantToRoleAndCommitAsync(both, "role-unset-all", AbortToken);
    }

    /// <summary>Calls each write that names its scope once, every one on a scope of its own.</summary>
    private static async Task _WriteScopesAsync(UnitOfWorkPermissions permissions, CancellationToken cancellationToken)
    {
        Permission[] both = [_PermissionKey, _OtherPermissionKey];

        await permissions.GrantToUserAsync(_PermissionKey, "user-grant", cancellationToken);
        await permissions.GrantToUserAsync(both, "user-grant-all", cancellationToken);
        await permissions.RevokeFromUserAsync(_PermissionKey, "user-revoke", cancellationToken);
        await permissions.RevokeFromUserAsync(both, "user-revoke-all", cancellationToken);
        await permissions.UnsetForUserAsync(_PermissionKey, "user-unset", cancellationToken);
        await permissions.UnsetForUserAsync(both, "user-unset-all", cancellationToken);

        await permissions.GrantToRoleAsync(_PermissionKey, "role-grant", cancellationToken);
        await permissions.GrantToRoleAsync(both, "role-grant-all", cancellationToken);
        await permissions.RevokeFromRoleAsync(_PermissionKey, "role-revoke", cancellationToken);
        await permissions.RevokeFromRoleAsync(both, "role-revoke-all", cancellationToken);
        await permissions.UnsetForRoleAsync(_PermissionKey, "role-unset", cancellationToken);
        await permissions.UnsetForRoleAsync(both, "role-unset-all", cancellationToken);
    }

    private static async Task<List<string>> _ReadScopesAsync(IHost host)
    {
        var repository = host.Services.GetRequiredService<IPermissionGrantRepository>();
        List<string> rows = [];

        foreach (var providerName in new[] { PermissionGrantProviderNames.User, PermissionGrantProviderNames.Role })
        {
            foreach (var write in _ScopeWrites)
            {
                var key = $"{providerName.ToLowerInvariant()}-{write}";
                var records = await repository.GetListAsync(providerName, key, AbortToken);
                rows.AddRange(
                    records.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => $"{key} {x.Name}={x.IsGranted}")
                );
            }
        }

        return rows;
    }

    private IUnitOfWork _Enlist(IHost host, DbConnection connection, DbTransaction transaction)
    {
        return fixture.EnlistUnitOfWork(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            transaction
        );
    }

#pragma warning disable CA2100 // Test SQL over constants.
    private static async Task _ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task<int> _CountOrdersAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {fixture.QualifyTable(_Schema, "orders")}";

        return Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }
#pragma warning restore CA2100

    private void _SkipUnlessConcurrentWriteBlocking()
    {
        Assert.SkipUnless(
            fixture.SupportsConcurrentWriteBlocking,
            "SQLite uses database-level write locks rather than per-scope row locks."
        );
    }

    /// <summary>Returns a host over the tables <see cref="_StartHostAsync"/> created.</summary>
    private async Task<IHost> _StartStoreHostAsync(ICurrentTenant? tenant = null, bool rehearses = false)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = EnvironmentNames.Test }
        );
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
        builder.Services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureStorage(options => options.Schema = _Schema);
            fixture.UseStorage(setup, fixture.ConnectionString);
        });
        _AddPermissionServices(builder.Services, tenant);
        builder.Services.AddSingleton(_bus);

        if (rehearses)
        {
            // The test projects turn the rehearsal off for the whole process.
            builder.Services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = true);
        }

        var host = builder.Build();
        await host.StartAsync(AbortToken);

        return host;
    }

    private async Task<IHost> _StartHostAsync()
    {
        await fixture.DropSchemaAsync(_Schema, AbortToken);
        var host = fixture.CreateHost(_Schema, configureServices: services => _AddPermissionServices(services));
        await host.StartAsync(AbortToken);

        return host;
    }

    private static void _AddPermissionServices(IServiceCollection services, ICurrentTenant? tenant = null)
    {
        // The definition manager takes a lock only for the dynamic store, which these hosts leave off.
        services.AddSingleton(Substitute.For<IDistributedLock>());
        services.AddPermissionDefinitionProvider<UsersPermissionDefinitionProvider>();

        if (tenant is not null)
        {
            services.AddSingleton(tenant);
        }
    }

    private async Task<DbConnection> _OpenAsync(string connectionString)
    {
        var connection = fixture.CreateConnection(connectionString);
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private Task _RunAsync(IHost host, DbConnection connection, Func<IUnitOfWork, Task> operation)
    {
        return fixture.RunUnitOfWorkAsync(
            host.Services.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            operation,
            AbortToken
        );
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

    private sealed class UsersPermissionDefinitionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var users = context.AddGroup("Users");
            users.AddChild(Permission.FromRuntimeName("Users.Create"));
            users.AddChild(Permission.FromRuntimeName("Users.Delete"));
            users.AddChild(Permission.FromRuntimeName("Users.Update"));
        }
    }
}
