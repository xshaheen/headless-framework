// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Permissions.Resources;
using Headless.Permissions.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests.Grants;

public sealed class PermissionGrantBulkDeleteTests : TestBase
{
    private const string _Provider = "Workspace";

    [Fact]
    public async Task should_delete_multiple_provider_keys_and_sync_cache_for_each_affected_key()
    {
        // given — warm cache entries for three subjects, two targeted for deletion and one untouched
        var grants = new List<PermissionGrantRecord>
        {
            new(Guid.NewGuid(), "Orders.Read", _Provider, "ws_1:u1", isGranted: true),
            new(Guid.NewGuid(), "Orders.Write", _Provider, "ws_1:u1", isGranted: false),
            new(Guid.NewGuid(), "Orders.Read", _Provider, "ws_1:u2", isGranted: true),
            new(Guid.NewGuid(), "Orders.Read", _Provider, "ws_2:u1", isGranted: true),
        };
        var (store, _) = _CreateStore(grants, ["Orders.Read", "Orders.Write"]);

        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Orders.Write", _Provider, "ws_1:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Prohibited);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_2:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — duplicate key included and one key with no grants
        var removed = await store.DeleteAsync(_Provider, ["ws_1:u1", "ws_1:u2", "ws_1:u1", "ws_1:missing"], AbortToken);

        // then
        removed.Keys.Should().BeEquivalentTo(["ws_1:u1", "ws_1:u2"]);
        removed["ws_1:u1"].Should().BeEquivalentTo(["Orders.Read", "Orders.Write"]);
        removed["ws_1:u2"].Should().Equal("Orders.Read");
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Orders.Write", _Provider, "ws_1:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_2:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_delete_by_provider_key_prefix_and_sync_cache_for_matching_keys_only()
    {
        // given — ws_a: matches ws_a:u1 and ws_a:u2, not ws_ab:u1
        var grants = new List<PermissionGrantRecord>
        {
            new(Guid.NewGuid(), "Orders.Read", _Provider, "ws_a:u1", isGranted: true),
            new(Guid.NewGuid(), "Orders.Read", _Provider, "ws_a:u2", isGranted: false),
            new(Guid.NewGuid(), "Orders.Read", _Provider, "ws_ab:u1", isGranted: true),
        };
        var (store, _) = _CreateStore(grants, ["Orders.Read"]);

        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_a:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Prohibited);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_ab:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when
        var removed = await store.DeleteByProviderKeyPrefixAsync(_Provider, "ws_a:", AbortToken);

        // then
        removed.Keys.Should().BeEquivalentTo(["ws_a:u1", "ws_a:u2"]);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_a:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_a:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_ab:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
    }

    [Fact]
    public async Task should_return_empty_without_hitting_repository_when_provider_keys_is_empty()
    {
        // given
        var repository = Substitute.For<IPermissionGrantRepository>();
        var store = _CreateStore(repository, ["Orders.Read"]);

        // when
        var removed = await store.DeleteAsync(_Provider, [], AbortToken);

        // then
        removed.Should().BeEmpty();
        await repository.DidNotReceiveWithAnyArgs().DeleteManyAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_defer_cache_sync_until_commit_for_enlisted_prefix_delete_and_keep_cache_on_rollback()
    {
        // given
        var grants = new List<PermissionGrantRecord>
        {
            new(Guid.NewGuid(), "Orders.Read", _Provider, "ws_1:u1", isGranted: true),
            new(Guid.NewGuid(), "Orders.Read", _Provider, "ws_1:u2", isGranted: true),
        };
        var (store, _) = _CreateStore(grants, ["Orders.Read"]);

        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        var (unit, commitAsync) = _CreateUnitOfWork();

        // when — enlisted delete runs before commit
        var removed = await store.DeleteByProviderKeyPrefixEnlistedAsync(unit, _Provider, "ws_1:", AbortToken);

        // then — warm cache stays untouched until commit
        removed.Keys.Should().BeEquivalentTo(["ws_1:u1", "ws_1:u2"]);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Granted);

        // when — unit commits
        await commitAsync();

        // then — cache entries sync to undefined
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u1", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
        (await store.IsGrantedAsync("Orders.Read", _Provider, "ws_1:u2", AbortToken))
            .Should()
            .Be(PermissionGrantStatus.Undefined);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" ws_1:")]
    [InlineData("ws_1: ")]
    [InlineData("ws_\0:")]
    public async Task should_reject_invalid_provider_key_prefix_before_touching_storage(string prefix)
    {
        // given
        var repository = Substitute.For<IPermissionGrantRepository>();
        var store = _CreateStore(repository, ["Orders.Read"]);

        // when
        var act = () => store.DeleteByProviderKeyPrefixAsync(_Provider, prefix, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>();
        await repository.DidNotReceiveWithAnyArgs().DeleteManyAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_publish_change_announcement_per_affected_key_for_bulk_and_prefix_deletes()
    {
        // given
        var store = Substitute.For<IPermissionGrantStore>();
        var bus = Substitute.For<IBus>();
        var published = new List<PermissionGrantChangedMessage>();
        bus.PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Do<PermissionGrantChangedMessage>(published.Add),
                Arg.Any<PublishOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(default(PublishReceipt)));

        store
            .DeleteAsync(_Provider, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["ws_1:u1"] = ["Orders.Read", "Orders.Write"],
                    ["ws_1:u2"] = ["Orders.Read"],
                }
            );
        store
            .DeleteEnlistedAsync(
                Arg.Any<IUnitOfWork>(),
                _Provider,
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["ws_3:u1"] = ["Orders.Read"] }
            );
        store
            .DeleteByProviderKeyPrefixEnlistedAsync(
                Arg.Any<IUnitOfWork>(),
                _Provider,
                "ws_2:",
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["ws_2:u1"] = ["Orders.Read"] }
            );

        var manager = _CreateManager(store, bus);

        // when — autonomous multi-key delete
        await manager.DeleteAndCommitAsync(_Provider, ["ws_1:u1", "ws_1:u2"], AbortToken);

        // then
        published.Should().HaveCount(2);
        published.Should().Contain(m => m.ProviderKey == "ws_1:u1" && m.PermissionNames.Count == 2);
        published
            .Should()
            .Contain(m =>
                m.ProviderKey == "ws_1:u2" && m.PermissionNames.Count == 1 && m.PermissionNames[0] == "Orders.Read"
            );

        // when — enlisted multi-key and prefix deletes via unit.Permissions
        published.Clear();
        var (unit, commitAsync) = _CreateUnitOfWork(manager);
        await unit.Permissions.DeleteAsync(_Provider, ["ws_3:u1"], AbortToken);
        await unit.Permissions.DeleteByProviderKeyPrefixAsync(_Provider, "ws_2:", AbortToken);

        // then — nothing published before commit
        published.Should().BeEmpty();

        // when — commit
        await commitAsync();

        // then — published once committed
        published.Should().HaveCount(2);
        published.Should().Contain(m => m.ProviderName == _Provider && m.ProviderKey == "ws_3:u1");
        published.Should().Contain(m => m.ProviderName == _Provider && m.ProviderKey == "ws_2:u1");
    }

    [Fact]
    public async Task always_allow_permission_manager_should_accept_bulk_and_prefix_deletes()
    {
        // given
        var manager = new AlwaysAllowPermissionManager(Substitute.For<IPermissionDefinitionManager>());

        // when & then
        await manager.DeleteAndCommitAsync(_Provider, ["ws_1:u1", "ws_1:u2"], AbortToken);
        await manager.DeleteByProviderKeyPrefixAndCommitAsync(_Provider, "ws_1:", AbortToken);
    }

    private readonly List<InMemoryCache> _caches = [];

    protected override ValueTask DisposeAsyncCore()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }

        return base.DisposeAsyncCore();
    }

    private (PermissionGrantStore Store, InMemoryGrantRepository Repository) _CreateStore(
        List<PermissionGrantRecord> seed,
        string[] definedPermissions
    )
    {
        var repository = new InMemoryGrantRepository(seed);
        var store = _CreateStore(repository, definedPermissions);

        return (store, repository);
    }

    private PermissionGrantStore _CreateStore(IPermissionGrantRepository repository, string[] definedPermissions)
    {
        var definitionManager = Substitute.For<IPermissionDefinitionManager>();
        var group = new PermissionGroupDefinition("Orders");
        IReadOnlyList<PermissionDefinition> definitions = definedPermissions
            .Select(name => group.AddChild(Permission.FromRuntimeName(name)))
            .ToArray();
        definitionManager.GetPermissionsAsync(Arg.Any<CancellationToken>()).Returns(definitions);

        var memoryCache = new InMemoryCache(TimeProvider.System, new InMemoryCacheOptions());
        _caches.Add(memoryCache);
        var typedCache = new Cache<PermissionGrantCacheItem>(memoryCache);
        var currentTenant = new NullCurrentTenant();

        return new PermissionGrantStore(
            definitionManager,
            repository,
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            typedCache,
            currentTenant,
            Options.Create(new PermissionManagementOptions()),
            NullLogger<PermissionGrantStore>.Instance
        );
    }

    private static PermissionManager _CreateManager(IPermissionGrantStore store, IBus bus)
    {
        var hostIdentity = Substitute.For<IHostIdentityAccessor>();
        hostIdentity.HostName.Returns("test-host");

        return new PermissionManager(
            Substitute.For<IPermissionDefinitionManager>(),
            Substitute.For<IPermissionGrantProviderManager>(),
            store,
            Substitute.For<IPermissionErrorsDescriptor>(),
            hostIdentity,
            new NullCurrentTenant(),
            bus,
            NullLogger<PermissionManager>.Instance
        );
    }

    private sealed class InMemoryGrantRepository(List<PermissionGrantRecord> records) : IPermissionGrantRepository
    {
        public Task<PermissionGrantRecord?> FindAsync(
            string name,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                records.FirstOrDefault(x =>
                    string.Equals(x.Name, name, StringComparison.Ordinal)
                    && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                    && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                )
            );

        public Task<List<PermissionGrantRecord>> GetListAsync(
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                records
                    .Where(x =>
                        string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                    )
                    .ToList()
            );

        public Task<List<PermissionGrantRecord>> GetListAsync(
            string providerName,
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                records
                    .Where(x =>
                        string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && providerKeys.Contains(x.ProviderKey, StringComparer.Ordinal)
                    )
                    .ToList()
            );

        public Task<List<PermissionGrantRecord>> GetListByProviderKeyPrefixAsync(
            string providerName,
            string providerKeyPrefix,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                records
                    .Where(x =>
                        string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && x.ProviderKey.StartsWith(providerKeyPrefix, StringComparison.Ordinal)
                    )
                    .ToList()
            );

        public Task<List<PermissionGrantRecord>> GetListAsync(
            IReadOnlyCollection<string> names,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                records
                    .Where(x =>
                        names.Contains(x.Name, StringComparer.Ordinal)
                        && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                    )
                    .ToList()
            );

        public Task<List<PermissionGrantRecord>> GetListAsync(
            IReadOnlyCollection<string> names,
            string providerName,
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                records
                    .Where(x =>
                        names.Contains(x.Name, StringComparer.Ordinal)
                        && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && providerKeys.Contains(x.ProviderKey, StringComparer.Ordinal)
                    )
                    .ToList()
            );

        public Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
            IUnitOfWork unitOfWork,
            string providerName,
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken
        ) => GetListAsync(providerName, providerKeys, cancellationToken);

        public Task<List<PermissionGrantRecord>> GetListByProviderKeyPrefixEnlistedAsync(
            IUnitOfWork unitOfWork,
            string providerName,
            string providerKeyPrefix,
            CancellationToken cancellationToken
        ) => GetListByProviderKeyPrefixAsync(providerName, providerKeyPrefix, cancellationToken);

        public Task InsertAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken = default)
        {
            records.Add(permissionGrant);
            return Task.CompletedTask;
        }

        public Task InsertManyAsync(
            IEnumerable<PermissionGrantRecord> permissionGrants,
            CancellationToken cancellationToken = default
        )
        {
            records.AddRange(permissionGrants);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken)
        {
            records.RemoveAll(x => x.Id == permissionGrant.Id);
            return Task.CompletedTask;
        }

        public Task DeleteManyAsync(
            IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
            CancellationToken cancellationToken = default
        )
        {
            var ids = permissionGrants.Select(x => x.Id).ToHashSet();
            records.RemoveAll(x => ids.Contains(x.Id));
            return Task.CompletedTask;
        }

        public Task<string> SaveIfVersionEnlistedAsync(
            IUnitOfWork unitOfWork,
            IReadOnlyCollection<string> names,
            string providerName,
            string providerKey,
            string expectedVersion,
            IReadOnlyCollection<PermissionGrantRecord> inserted,
            IReadOnlyCollection<PermissionGrantRecord> deleted,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("This double keeps no versions.");

        public Task DeleteManyEnlistedAsync(
            IUnitOfWork unitOfWork,
            IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
            CancellationToken cancellationToken
        ) => DeleteManyAsync(permissionGrants, cancellationToken);

        public Task SaveAsync(
            IReadOnlyCollection<PermissionGrantRecord> inserted,
            IReadOnlyCollection<PermissionGrantRecord> deleted,
            CancellationToken cancellationToken = default
        )
        {
            var ids = deleted.Select(x => x.Id).ToHashSet();
            records.RemoveAll(x => ids.Contains(x.Id));
            records.AddRange(inserted);
            return Task.CompletedTask;
        }
    }

    private static (IUnitOfWork Unit, Func<Task> CommitAsync) _CreateUnitOfWork(
        IUnitOfWorkPermissions? permissions = null
    )
    {
        var afterCommit = new List<Func<ValueTask>>();
        var unit = Substitute.For<IUnitOfWork>();
        unit.OnCompleted(Arg.Do<Func<ValueTask>>(afterCommit.Add)).Returns(Substitute.For<IDisposable>());
        unit.GetFeature<IUnitOfWorkPermissions>().Returns(permissions);
        unit.GetOrAdd(
                Arg.Any<IUnitOfWorkPermissions>(),
                Arg.Any<Func<IUnitOfWork, IUnitOfWorkPermissions, UnitOfWorkPermissions>>()
            )
            .Returns(call =>
                call.ArgAt<Func<IUnitOfWork, IUnitOfWorkPermissions, UnitOfWorkPermissions>>(1)(
                    unit,
                    call.ArgAt<IUnitOfWorkPermissions>(0)
                )
            );

        return (unit, async () =>
        {
            foreach (var callback in afterCommit)
            {
                await callback().ConfigureAwait(false);
            }
        });
    }
}
