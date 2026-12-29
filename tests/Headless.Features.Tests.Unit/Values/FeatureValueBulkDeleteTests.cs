// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.Features;
using Headless.Features.Resources;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;

namespace Tests.Values;

public sealed class FeatureValueBulkDeleteTests : TestBase
{
    private const string _Provider = "Workspace";

    private readonly List<InMemoryCache> _caches = [];

    protected override ValueTask DisposeAsyncCore()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }

        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_delete_multiple_provider_keys_and_sync_cache_for_each_affected_key()
    {
        // given — warm cache entries for three subjects, two targeted for deletion and one untouched
        var records = new List<FeatureValueRecord>
        {
            new(Guid.NewGuid(), "Reports.Seats", "10", _Provider, "ws_1:u1"),
            new(Guid.NewGuid(), "Reports.Export", "true", _Provider, "ws_1:u1"),
            new(Guid.NewGuid(), "Reports.Seats", "20", _Provider, "ws_1:u2"),
            new(Guid.NewGuid(), "Reports.Seats", "30", _Provider, "ws_2:u1"),
        };
        var (store, _) = _CreateStore(records, ["Reports.Seats", "Reports.Export"]);

        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u1", AbortToken)).Should().Be("10");
        (await store.GetOrDefaultAsync("Reports.Export", _Provider, "ws_1:u1", AbortToken)).Should().Be("true");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u2", AbortToken)).Should().Be("20");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_2:u1", AbortToken)).Should().Be("30");

        // when — duplicate key included and one key with no stored values
        var removed = await store.DeleteAsync(_Provider, ["ws_1:u1", "ws_1:u2", "ws_1:u1", "ws_1:missing"], AbortToken);

        // then
        removed.Keys.Should().BeEquivalentTo(["ws_1:u1", "ws_1:u2"]);
        removed["ws_1:u1"].Should().BeEquivalentTo(["Reports.Seats", "Reports.Export"]);
        removed["ws_1:u2"].Should().Equal("Reports.Seats");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u1", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("Reports.Export", _Provider, "ws_1:u1", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u2", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_2:u1", AbortToken)).Should().Be("30");
    }

    [Fact]
    public async Task should_delete_by_provider_key_prefix_and_sync_cache_for_matching_keys_only()
    {
        // given — ws_a: matches ws_a:u1 and ws_a:u2, not ws_ab:u1
        var records = new List<FeatureValueRecord>
        {
            new(Guid.NewGuid(), "Reports.Seats", "10", _Provider, "ws_a:u1"),
            new(Guid.NewGuid(), "Reports.Export", "true", _Provider, "ws_a:u2"),
            new(Guid.NewGuid(), "Reports.Seats", "30", _Provider, "ws_ab:u1"),
        };
        var (store, _) = _CreateStore(records, ["Reports.Seats", "Reports.Export"]);

        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_a:u1", AbortToken)).Should().Be("10");
        (await store.GetOrDefaultAsync("Reports.Export", _Provider, "ws_a:u2", AbortToken)).Should().Be("true");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_ab:u1", AbortToken)).Should().Be("30");

        // when
        var removed = await store.DeleteByProviderKeyPrefixAsync(_Provider, "ws_a:", AbortToken);

        // then
        removed.Keys.Should().BeEquivalentTo(["ws_a:u1", "ws_a:u2"]);
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_a:u1", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("Reports.Export", _Provider, "ws_a:u2", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_ab:u1", AbortToken)).Should().Be("30");
    }

    [Fact]
    public async Task should_return_empty_without_hitting_repository_when_provider_keys_is_empty()
    {
        // given
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        var store = _CreateStore(repository, ["Reports.Seats"]);

        // when
        var removed = await store.DeleteAsync(_Provider, [], AbortToken);

        // then
        removed.Should().BeEmpty();
        await repository.DidNotReceiveWithAnyArgs().DeleteAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_require_active_unit_when_enlisted_batch_delete_receives_empty_keys()
    {
        // given
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        var store = _CreateStore(repository, ["Reports.Seats"]);
        var manager = _CreateManager(store, Substitute.For<IBus>(), []);
        var completedUnit = Substitute.For<IUnitOfWork>();
        completedUnit.State.Returns(UnitOfWorkState.Completed);

        // when
        var storeAct = () => store.DeleteEnlistedAsync(completedUnit, _Provider, [], AbortToken);
        var managerAct = () => manager.DeleteAsync(completedUnit, _Provider, [], AbortToken);

        // then
        await storeAct.Should().ThrowExactlyAsync<InvalidOperationException>();
        await managerAct.Should().ThrowExactlyAsync<InvalidOperationException>();
        await repository
            .DidNotReceiveWithAnyArgs()
            .SaveEnlistedAsync(default!, default!, default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_defer_cache_sync_until_commit_for_enlisted_prefix_delete_and_keep_cache_on_rollback()
    {
        // given
        var records = new List<FeatureValueRecord>
        {
            new(Guid.NewGuid(), "Reports.Seats", "10", _Provider, "ws_1:u1"),
            new(Guid.NewGuid(), "Reports.Seats", "20", _Provider, "ws_1:u2"),
        };
        var (store, _) = _CreateStore(records, ["Reports.Seats"]);

        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u1", AbortToken)).Should().Be("10");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u2", AbortToken)).Should().Be("20");

        var (unit, commitAsync) = _CreateUnitOfWork();

        // when — enlisted delete runs before commit
        var removed = await store.DeleteByProviderKeyPrefixEnlistedAsync(unit, _Provider, "ws_1:", AbortToken);

        // then — warm cache stays untouched until commit
        removed.Keys.Should().BeEquivalentTo(["ws_1:u1", "ws_1:u2"]);
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u1", AbortToken)).Should().Be("10");

        // when — unit commits
        await commitAsync();

        // then — cache entries sync to null
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u1", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u2", AbortToken)).Should().BeNull();
    }

    [Theory]
    [InlineData("Global")]
    [InlineData("Tenant")]
    [InlineData("Edition")]
    [InlineData("User")]
    public async Task should_refuse_built_in_single_identity_providers_on_prefix_delete_before_touching_storage(
        string builtInProvider
    )
    {
        // given
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        var store = _CreateStore(repository, ["Reports.Seats"]);
        var bus = Substitute.For<IBus>();
        var providers = new IFeatureValueReadProvider[]
        {
            new TenantFeatureValueProvider(store, new TestCurrentTenant { Id = "t1" }),
            new EditionFeatureValueProvider(store, new TestCurrentTenant { Id = "t1" }),
        };
        var manager = _CreateManager(store, bus, providers);
        var (unit, _) = _CreateUnitOfWork(manager);

        // when
        var managerAuto = () => manager.DeleteByProviderKeyPrefixAndCommitAsync(builtInProvider, "t1", AbortToken);
        var managerEnlisted = () => unit.Features.DeleteByProviderKeyPrefixAsync(builtInProvider, "t1", AbortToken);
        var storeAuto = () => store.DeleteByProviderKeyPrefixAsync(builtInProvider, "t1", AbortToken);
        var storeEnlisted = () => store.DeleteByProviderKeyPrefixEnlistedAsync(unit, builtInProvider, "t1", AbortToken);

        // then — every entry point refuses unconditionally before touching storage
        await managerAuto.Should().ThrowAsync<NotSupportedException>();
        await managerEnlisted.Should().ThrowAsync<NotSupportedException>();
        await storeAuto.Should().ThrowAsync<NotSupportedException>();
        await storeEnlisted.Should().ThrowAsync<NotSupportedException>();
        repository.ReceivedCalls().Should().BeEmpty();
        bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_direct_prefix_delete_on_built_in_store_provider_subclasses()
    {
        // given
        var mockStore = Substitute.For<IFeatureValueStore>();
        var unit = Substitute.For<IUnitOfWork>();
        StoreFeatureValueProvider[] builtIns =
        [
            new TenantFeatureValueProvider(mockStore, new TestCurrentTenant { Id = "t1" }),
            new EditionFeatureValueProvider(mockStore, new TestCurrentTenant { Id = "t1" }),
        ];

        // when & then
        foreach (var provider in builtIns)
        {
            var autoAct = () => provider.DeleteByProviderKeyPrefixAsync("t1:", AbortToken);
            var enlistedAct = () => provider.DeleteByProviderKeyPrefixEnlistedAsync(unit, "t1:", AbortToken);
            await autoAct.Should().ThrowAsync<NotSupportedException>();
            await enlistedAct.Should().ThrowAsync<NotSupportedException>();
        }

        mockStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_invoke_virtual_validate_delete_prefix_hook_and_reject_cross_tenant_prefix_before_storage()
    {
        // given — a custom composite-key provider enforcing ICurrentTenant.Id prefix boundaries
        var tenant = new TestCurrentTenant { Id = "tenant-a" };
        var records = new List<FeatureValueRecord>
        {
            new(Guid.NewGuid(), "Reports.Seats", "10", _Provider, "tenant-a:ws-1:u1"),
            new(Guid.NewGuid(), "Reports.Seats", "20", _Provider, "tenant-a:ws-10:u1"),
            new(Guid.NewGuid(), "Reports.Seats", "30", _Provider, "tenant-b:ws-1:u1"),
        };
        var (store, repository) = _CreateStore(records, ["Reports.Seats"]);
        var customProvider = new TenantScopedWorkspaceFeatureProvider(store, tenant);
        var bus = Substitute.For<IBus>();
        var manager = _CreateManager(store, bus, [customProvider]);
        var (unit, commitAsync) = _CreateUnitOfWork(manager);

        // when — cross-tenant prefix attempted autonomously and inside a unit
        var crossTenantAuto = () =>
            manager.DeleteByProviderKeyPrefixAndCommitAsync(_Provider, "tenant-b:ws-1:", AbortToken);
        var crossTenantEnlisted = () =>
            unit.Features.DeleteByProviderKeyPrefixAsync(_Provider, "tenant-b:ws-1:", AbortToken);

        // then — rejected before hitting storage
        await crossTenantAuto.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tenant-a:*");
        await crossTenantEnlisted.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tenant-a:*");
        repository.QueryCount.Should().Be(0);
        records.Should().HaveCount(3);

        // when — matching tenant prefix runs inside a unit and commits
        await unit.Features.DeleteByProviderKeyPrefixAsync(_Provider, "tenant-a:ws-1:", AbortToken);
        await commitAsync();

        // then — only tenant-a:ws-1:* is removed; tenant-a:ws-10:* and tenant-b:ws-1:* remain intact
        records.Select(x => x.ProviderKey).Should().BeEquivalentTo(["tenant-a:ws-10:u1", "tenant-b:ws-1:u1"]);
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
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        var store = _CreateStore(repository, ["Reports.Seats"]);
        var manager = _CreateManager(store, Substitute.For<IBus>(), []);
        var (unit, _) = _CreateUnitOfWork(manager);

        // when
        var storeAct = () => store.DeleteByProviderKeyPrefixAsync(_Provider, prefix, AbortToken);
        var managerAct = () => manager.DeleteByProviderKeyPrefixAndCommitAsync(_Provider, prefix, AbortToken);
        var enlistedAct = () => unit.Features.DeleteByProviderKeyPrefixAsync(_Provider, prefix, AbortToken);

        // then
        await storeAct.Should().ThrowAsync<ArgumentException>();
        await managerAct.Should().ThrowAsync<ArgumentException>();
        await enlistedAct.Should().ThrowAsync<ArgumentException>();
        repository.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_publish_change_announcement_per_affected_key_for_bulk_and_prefix_deletes()
    {
        // given
        var store = Substitute.For<IFeatureValueStore>();
        var bus = Substitute.For<IBus>();
        var published = new List<FeatureChangedMessage>();
        bus.PublishAsync(
                FeatureTopics.Changed,
                Arg.Do<FeatureChangedMessage>(published.Add),
                Arg.Any<PublishOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(default(PublishReceipt)));

        store
            .DeleteAsync(_Provider, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["ws_1:u1"] = ["Reports.Seats", "Reports.Export"],
                    ["ws_1:u2"] = ["Reports.Seats"],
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
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["ws_3:u1"] = ["Reports.Seats"],
                }
            );
        store
            .DeleteByProviderKeyPrefixEnlistedAsync(
                Arg.Any<IUnitOfWork>(),
                _Provider,
                "ws_2:",
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["ws_2:u1"] = ["Reports.Seats"],
                }
            );

        var manager = _CreateManager(store, bus, []);

        // when — autonomous multi-key delete for retired/unregistered custom provider
        await manager.DeleteAndCommitAsync(_Provider, ["ws_1:u1", "ws_1:u2"], AbortToken);

        // then
        published.Should().HaveCount(2);
        published.Should().Contain(m => m.ProviderKey == "ws_1:u1" && m.FeatureNames.Count == 2);
        published
            .Should()
            .Contain(m =>
                m.ProviderKey == "ws_1:u2" && m.FeatureNames.Count == 1 && m.FeatureNames[0] == "Reports.Seats"
            );

        // when — enlisted multi-key and prefix deletes via unit.Features
        published.Clear();
        var (unit, commitAsync) = _CreateUnitOfWork(manager);
        await unit.Features.DeleteAsync(_Provider, ["ws_3:u1"], AbortToken);
        await unit.Features.DeleteByProviderKeyPrefixAsync(_Provider, "ws_2:", AbortToken);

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
    public async Task should_announce_every_committed_grouped_delete_when_cache_fault_is_thrown()
    {
        // given — repository deletes both keys, then cache fails during settlement
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        repository
            .GetListByProviderKeyPrefixAsync(_Provider, "ws_1:", AbortToken)
            .Returns([
                new FeatureValueRecord(Guid.NewGuid(), "Reports.Seats", "10", _Provider, "ws_1:u1"),
                new FeatureValueRecord(Guid.NewGuid(), "Reports.Export", "true", _Provider, "ws_1:u2"),
            ]);
        var cache = Substitute.For<ICache>();
        cache
            .GetAllAsync<FeatureValueCacheItem>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache down"));
        var definitions = Substitute.For<IFeatureDefinitionManager>();
        definitions.GetFeaturesAsync(Arg.Any<CancellationToken>()).Returns([]);

        var store = new FeatureValueStore(
            definitions,
            repository,
            Substitute.For<IGuidGenerator>(),
            cache,
            NullLogger<FeatureValueStore>.Instance
        );
        var bus = Substitute.For<IBus>();
        var published = new List<FeatureChangedMessage>();
        bus.PublishAsync(
                FeatureTopics.Changed,
                Arg.Do<FeatureChangedMessage>(published.Add),
                Arg.Any<PublishOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(default(PublishReceipt)));

        var provider = new TenantScopedWorkspaceFeatureProvider(store, new TestCurrentTenant { Id = null });
        var manager = _CreateManager(store, bus, [provider]);

        // when
        var act = () => manager.DeleteByProviderKeyPrefixAndCommitAsync(_Provider, "ws_1:", AbortToken);

        // then — caller sees the fault and peers still learn both committed keys were deleted
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("cache down");
        published.Should().HaveCount(2);
        published
            .Should()
            .Contain(m => m.ProviderKey == "ws_1:u1" && m.FeatureNames.SequenceEqual(new[] { "Reports.Seats" }));
        published
            .Should()
            .Contain(m => m.ProviderKey == "ws_1:u2" && m.FeatureNames.SequenceEqual(new[] { "Reports.Export" }));
    }

    [Fact]
    public async Task should_publish_null_provider_key_for_null_normalizing_feature_provider_on_batch_delete()
    {
        // given — a custom StoreFeatureValueProvider that collapses keys into a single null-keyed scope
        var store = Substitute.For<IFeatureValueStore>();
        store.DeleteAsync("SingletonScope", (string?)null, AbortToken).Returns(["Reports.Seats"]);
        store
            .DeleteEnlistedAsync(Arg.Any<IUnitOfWork>(), "SingletonScope", (string?)null, AbortToken)
            .Returns(["Reports.Seats"]);
        var bus = Substitute.For<IBus>();
        var provider = new NullNormalizingFeatureProvider(store);
        var manager = _CreateManager(store, bus, [provider]);

        // when — autonomous
        await manager.DeleteAndCommitAsync("SingletonScope", ["k1", "k2"], AbortToken);

        // then
        await store.Received(1).DeleteAsync("SingletonScope", (string?)null, AbortToken);
        await bus.Received(1)
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Is<FeatureChangedMessage>(m =>
                    m.ProviderName == "SingletonScope"
                    && m.ProviderKey == null
                    && m.FeatureNames.SequenceEqual(new[] { "Reports.Seats" })
                ),
                Arg.Is<PublishOptions>(static o => o.IsSystemMessage),
                CancellationToken.None
            );

        // when — enlisted
        bus.ClearReceivedCalls();
        var (unit, commitAsync) = _CreateUnitOfWork(manager);
        await unit.Features.DeleteAsync("SingletonScope", ["k1", "k2"], AbortToken);
        await commitAsync();

        // then
        await bus.Received(1)
            .PublishAsync(
                FeatureTopics.Changed,
                Arg.Is<FeatureChangedMessage>(m =>
                    m.ProviderName == "SingletonScope"
                    && m.ProviderKey == null
                    && m.FeatureNames.SequenceEqual(new[] { "Reports.Seats" })
                ),
                Arg.Is<PublishOptions>(static o => o.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" ws_1:u1")]
    [InlineData("ws_1:u1 ")]
    [InlineData("ws_\0:u1")]
    public async Task should_reject_invalid_provider_key_element_in_batch_delete_before_touching_storage(string badKey)
    {
        // given
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        var store = _CreateStore(repository, ["Reports.Seats"]);
        var provider = new TenantScopedWorkspaceFeatureProvider(store, new TestCurrentTenant());
        var manager = _CreateManager(store, Substitute.For<IBus>(), [provider]);
        var (unit, _) = _CreateUnitOfWork(manager);

        // when
        var managerAuto = () => manager.DeleteAndCommitAsync(_Provider, ["ws_1:ok", badKey], AbortToken);
        var managerEnlisted = () => unit.Features.DeleteAsync(_Provider, ["ws_1:ok", badKey], AbortToken);
        var providerDirect = () => provider.DeleteAllAsync(["ws_1:ok", badKey], AbortToken);
        var providerNullElement = () => provider.DeleteAllAsync(["ws_1:ok", null!], AbortToken);

        // then
        await managerAuto.Should().ThrowAsync<ArgumentException>();
        await managerEnlisted.Should().ThrowAsync<ArgumentException>();
        await providerDirect.Should().ThrowAsync<ArgumentException>();
        await providerNullElement.Should().ThrowAsync<ArgumentException>();
        repository.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_repair_stale_cache_on_batch_delete_retry_when_repository_rows_are_already_deleted()
    {
        // given — warm cache entries, then simulate an earlier attempt that deleted DB rows before a cache outage
        var records = new List<FeatureValueRecord>
        {
            new(Guid.NewGuid(), "Reports.Seats", "10", _Provider, "ws_1:u1"),
            new(Guid.NewGuid(), "Reports.Seats", "20", _Provider, "ws_1:u2"),
        };
        var (store, _) = _CreateStore(records, ["Reports.Seats"]);
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u1", AbortToken)).Should().Be("10");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u2", AbortToken)).Should().Be("20");
        records.Clear();

        // when — retry finds 0 DB rows but must still clear stale cached entries for every requested key
        var removed = await store.DeleteAsync(_Provider, ["ws_1:u1", "ws_1:u2"], AbortToken);

        // then
        removed.Keys.Should().BeEquivalentTo(["ws_1:u1", "ws_1:u2"]);
        removed["ws_1:u1"].Should().Equal("Reports.Seats");
        removed["ws_1:u2"].Should().Equal("Reports.Seats");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u1", AbortToken)).Should().BeNull();
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u2", AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_continue_invalidating_remaining_keys_when_first_key_cache_faults_in_batch_delete()
    {
        // given — two deleted keys warmed in a real cache where the first key's post-delete cache sync fails
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        repository
            .GetListAsync(_Provider, Arg.Any<IReadOnlyCollection<string>>(), AbortToken)
            .Returns([
                new FeatureValueRecord(Guid.NewGuid(), "Reports.Seats", "10", _Provider, "ws_1:u1"),
                new FeatureValueRecord(Guid.NewGuid(), "Reports.Seats", "20", _Provider, "ws_1:u2"),
            ]);
        repository
            .GetListAsync(_Provider, "ws_1:u1", AbortToken)
            .Returns([new FeatureValueRecord(Guid.NewGuid(), "Reports.Seats", "10", _Provider, "ws_1:u1")]);
        repository
            .GetListAsync(_Provider, "ws_1:u2", AbortToken)
            .Returns([new FeatureValueRecord(Guid.NewGuid(), "Reports.Seats", "20", _Provider, "ws_1:u2")]);
        repository
            .GetListAsync(Arg.Any<HashSet<string>>(), _Provider, "ws_1:u1", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("u1 sync fault"));
        repository
            .GetListAsync(Arg.Any<HashSet<string>>(), _Provider, "ws_1:u2", Arg.Any<CancellationToken>())
            .Returns([]);

        var store = _CreateStore(repository, ["Reports.Seats"]);
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u1", AbortToken)).Should().Be("10");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u2", AbortToken)).Should().Be("20");

        // when
        var act = () => store.DeleteAsync(_Provider, ["ws_1:u1", "ws_1:u2"], AbortToken);

        // then — first fault surfaces, and the second key's warm cache entry was still settled to null
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("u1 sync fault");
        (await store.GetOrDefaultAsync("Reports.Seats", _Provider, "ws_1:u2", AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_delete_nothing_for_read_only_provider_and_refuse_non_enlistable_provider()
    {
        // given
        var store = Substitute.For<IFeatureValueStore>();
        var bus = Substitute.For<IBus>();
        var readOnly = new DefaultValueFeatureValueProvider();
        var nonEnlistable = Substitute.For<IFeatureValueProvider>();
        nonEnlistable.Name.Returns("Vault");
        var manager = _CreateManager(store, bus, [readOnly, nonEnlistable]);
        var (unit, _) = _CreateUnitOfWork(manager);

        // when — read-only provider is a no-op
        await manager.DeleteAndCommitAsync(FeatureValueProviderNames.DefaultValue, ["k1"], AbortToken);
        await manager.DeleteByProviderKeyPrefixAndCommitAsync(FeatureValueProviderNames.DefaultValue, "k:", AbortToken);
        await unit.Features.DeleteAsync(FeatureValueProviderNames.DefaultValue, ["k1"], AbortToken);
        await unit.Features.DeleteByProviderKeyPrefixAsync(FeatureValueProviderNames.DefaultValue, "k:", AbortToken);

        // then
        store.ReceivedCalls().Should().BeEmpty();
        bus.ReceivedCalls().Should().BeEmpty();

        // when — non-enlistable provider is refused on enlisted batch and prefix deletes
        var batchAct = () => unit.Features.DeleteAsync("Vault", ["k1"], AbortToken);
        var prefixAct = () => unit.Features.DeleteByProviderKeyPrefixAsync("Vault", "k:", AbortToken);
        await batchAct.Should().ThrowAsync<NotSupportedException>().WithMessage("*'Vault'*");
        await prefixAct.Should().ThrowAsync<NotSupportedException>().WithMessage("*'Vault'*");
    }

    private (FeatureValueStore Store, InMemoryFeatureRepository Repository) _CreateStore(
        List<FeatureValueRecord> seed,
        string[] definedFeatures
    )
    {
        var repository = new InMemoryFeatureRepository(seed);
        var store = _CreateStore(repository, definedFeatures);

        return (store, repository);
    }

    private FeatureValueStore _CreateStore(IFeatureValueRecordRepository repository, string[] definedFeatures)
    {
        var definitionManager = Substitute.For<IFeatureDefinitionManager>();
        var group = new FeatureGroupDefinition("Reports");
        IReadOnlyList<FeatureDefinition> definitions = definedFeatures
            .Select(name => group.AddChild(Feature.FromRuntimeName<string?>(name), defaultValue: null))
            .ToArray();
        definitionManager.GetFeaturesAsync(Arg.Any<CancellationToken>()).Returns(definitions);

        var memoryCache = new InMemoryCache(TimeProvider.System, new InMemoryCacheOptions());
        _caches.Add(memoryCache);

        return new FeatureValueStore(
            definitionManager,
            repository,
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            memoryCache,
            NullLogger<FeatureValueStore>.Instance
        );
    }

    private static FeatureManager _CreateManager(
        IFeatureValueStore store,
        IBus bus,
        IReadOnlyList<IFeatureValueReadProvider> providers
    )
    {
        var providerManager = Substitute.For<IFeatureValueProviderManager>();
        providerManager.ValueProviders.Returns(providers);
        var hostIdentity = Substitute.For<IHostIdentityAccessor>();
        hostIdentity.HostName.Returns("test-host");

        return new FeatureManager(
            Substitute.For<IFeatureDefinitionManager>(),
            store,
            providerManager,
            Substitute.For<IFeatureErrorsDescriptor>(),
            hostIdentity,
            new NullCurrentTenant(),
            bus,
            NullLogger<FeatureManager>.Instance
        );
    }

    private static (IUnitOfWork Unit, Func<Task> CommitAsync) _CreateUnitOfWork(IUnitOfWorkFeatures? features = null)
    {
        var afterCommit = new List<Func<ValueTask>>();
        var unit = Substitute.For<IUnitOfWork>();
        unit.State.Returns(UnitOfWorkState.Active);
        unit.OnCompleted(Arg.Do<Func<ValueTask>>(afterCommit.Add)).Returns(Substitute.For<IDisposable>());
        unit.GetFeature<IUnitOfWorkFeatures>().Returns(features);
        unit.GetOrAdd(
                Arg.Any<IUnitOfWorkFeatures>(),
                Arg.Any<Func<IUnitOfWork, IUnitOfWorkFeatures, UnitOfWorkFeatures>>()
            )
            .Returns(call =>
                call.ArgAt<Func<IUnitOfWork, IUnitOfWorkFeatures, UnitOfWorkFeatures>>(1)(
                    unit,
                    call.ArgAt<IUnitOfWorkFeatures>(0)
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

    private sealed class NullNormalizingFeatureProvider(IFeatureValueStore store) : StoreFeatureValueProvider(store)
    {
        public override string Name => "SingletonScope";

        protected override string? NormalizeProviderKey(string? providerKey) => null;
    }

    private sealed class TenantScopedWorkspaceFeatureProvider(IFeatureValueStore store, ICurrentTenant currentTenant)
        : StoreFeatureValueProvider(store)
    {
        public override string Name => _Provider;

        protected override void ValidateDeletePrefix(string providerKeyPrefix)
        {
            if (currentTenant.Id is { } tenantId)
            {
                var requiredPrefix = $"{tenantId}:";
                if (!providerKeyPrefix.StartsWith(requiredPrefix, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Prefix '{providerKeyPrefix}' must start with active tenant prefix '{requiredPrefix}'."
                    );
                }
            }
        }
    }

    private sealed class InMemoryFeatureRepository(List<FeatureValueRecord> records) : IFeatureValueRecordRepository
    {
        public int QueryCount { get; private set; }

        public Task<FeatureValueRecord?> FindAsync(
            string name,
            string providerName,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            QueryCount++;

            return Task.FromResult(
                records.FirstOrDefault(x =>
                    string.Equals(x.Name, name, StringComparison.Ordinal)
                    && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                    && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                )
            );
        }

        public Task<List<FeatureValueRecord>> FindAllAsync(
            string name,
            string? providerName,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            QueryCount++;

            return Task.FromResult(
                records
                    .Where(x =>
                        string.Equals(x.Name, name, StringComparison.Ordinal)
                        && (
                            providerName is null
                            || string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        )
                        && (providerKey is null || string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal))
                    )
                    .ToList()
            );
        }

        public Task<List<FeatureValueRecord>> GetListAsync(
            HashSet<string> names,
            string providerName,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            QueryCount++;

            return Task.FromResult(
                records
                    .Where(x =>
                        names.Contains(x.Name)
                        && string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                    )
                    .ToList()
            );
        }

        public Task<List<FeatureValueRecord>> GetListAsync(
            string providerName,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            QueryCount++;

            return Task.FromResult(
                records
                    .Where(x =>
                        string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(x.ProviderKey, providerKey, StringComparison.Ordinal)
                    )
                    .ToList()
            );
        }

        public Task<List<FeatureValueRecord>> GetListAsync(
            string providerName,
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken
        )
        {
            QueryCount++;

            return Task.FromResult(
                records
                    .Where(x =>
                        string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && x.ProviderKey is not null
                        && providerKeys.Contains(x.ProviderKey, StringComparer.Ordinal)
                    )
                    .ToList()
            );
        }

        public Task<List<FeatureValueRecord>> GetListByProviderKeyPrefixAsync(
            string providerName,
            string providerKeyPrefix,
            CancellationToken cancellationToken
        )
        {
            QueryCount++;

            return Task.FromResult(
                records
                    .Where(x =>
                        string.Equals(x.ProviderName, providerName, StringComparison.Ordinal)
                        && x.ProviderKey is not null
                        && x.ProviderKey.StartsWith(providerKeyPrefix, StringComparison.Ordinal)
                    )
                    .ToList()
            );
        }

        public Task<List<FeatureValueRecord>> GetListEnlistedAsync(
            IUnitOfWork unitOfWork,
            string providerName,
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken
        ) => GetListAsync(providerName, providerKeys, cancellationToken);

        public Task<List<FeatureValueRecord>> GetListByProviderKeyPrefixEnlistedAsync(
            IUnitOfWork unitOfWork,
            string providerName,
            string providerKeyPrefix,
            CancellationToken cancellationToken
        ) => GetListByProviderKeyPrefixAsync(providerName, providerKeyPrefix, cancellationToken);

        public Task InsertAsync(FeatureValueRecord featureValue, CancellationToken cancellationToken = default)
        {
            records.Add(featureValue);
            return Task.CompletedTask;
        }

        public Task UpdateAsync(FeatureValueRecord featureValue, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DeleteAsync(
            IReadOnlyCollection<FeatureValueRecord> featureValues,
            CancellationToken cancellationToken = default
        )
        {
            var ids = featureValues.Select(x => x.Id).ToHashSet();
            records.RemoveAll(x => ids.Contains(x.Id));
            return Task.CompletedTask;
        }

        public Task SaveAsync(
            IReadOnlyCollection<FeatureValueRecord> inserted,
            IReadOnlyCollection<FeatureValueRecord> updated,
            IReadOnlyCollection<FeatureValueRecord> deleted,
            CancellationToken cancellationToken = default
        )
        {
            var ids = deleted.Select(x => x.Id).ToHashSet();
            records.RemoveAll(x => ids.Contains(x.Id));
            records.AddRange(inserted);
            return Task.CompletedTask;
        }

        public Task SaveEnlistedAsync(
            IUnitOfWork unitOfWork,
            IReadOnlyCollection<FeatureValueRecord> inserted,
            IReadOnlyCollection<FeatureValueRecord> updated,
            IReadOnlyCollection<FeatureValueRecord> deleted,
            CancellationToken cancellationToken
        ) => SaveAsync(inserted, updated, deleted, cancellationToken);

        public Task<string> SaveIfVersionEnlistedAsync(
            IUnitOfWork unitOfWork,
            HashSet<string> names,
            string providerName,
            string? providerKey,
            string expectedVersion,
            IReadOnlyCollection<FeatureValueRecord> inserted,
            IReadOnlyCollection<FeatureValueRecord> updated,
            IReadOnlyCollection<FeatureValueRecord> deleted,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("This double keeps no versions.");
    }
}
