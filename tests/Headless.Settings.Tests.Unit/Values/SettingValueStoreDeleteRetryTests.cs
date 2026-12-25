// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Values;

/// <summary>
/// A delete commits its rows even when the shared cache tier is down, and then throws. The retry finds no row, so it
/// must not report success while the shared tier still holds the deleted value.
/// </summary>
public sealed class SettingValueStoreDeleteRetryTests : TestBase
{
    private const string _Provider = "Tenant";
    private const string _Key = "acme";

    private readonly FakeTimeProvider _timeProvider = new();
    private readonly ISettingDefinitionManager _definitionManager = Substitute.For<ISettingDefinitionManager>();
    private readonly ISettingValueRecordRepository _repository = Substitute.For<ISettingValueRecordRepository>();
    private readonly List<SettingValueRecord> _rows = [];
    private readonly List<IDisposable> _tiers = [];
    private readonly List<HybridCache> _nodes = [];
    private readonly SwitchableRemoteCache _shared;

    public SettingValueStoreDeleteRetryTests()
    {
        _shared = new SwitchableRemoteCache(_CreateTier());
        _definitionManager
            .GetAllAsync(Arg.Any<CancellationToken>())
            .Returns([new SettingDefinition("A"), new SettingDefinition("B"), new SettingDefinition("C")]);
        _repository.GetListAsync(_Provider, _Key, Arg.Any<CancellationToken>()).Returns(_ => [.. _rows]);
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), _Provider, _Key, Arg.Any<CancellationToken>())
            .Returns(call => [.. _rows.Where(row => call.Arg<HashSet<string>>().Contains(row.Name))]);
        _repository
            .FindAllAsync(Arg.Any<string>(), _Provider, _Key, Arg.Any<CancellationToken>())
            .Returns(call =>
                [.. _rows.Where(row => string.Equals(row.Name, call.ArgAt<string>(0), StringComparison.Ordinal))]
            );
        _repository
            .DeleteAsync(Arg.Any<IReadOnlyCollection<SettingValueRecord>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _rows.RemoveAll(call.Arg<IReadOnlyCollection<SettingValueRecord>>().Contains);

                return Task.CompletedTask;
            });
    }

    [Theory]
    [InlineData("name", false, false)]
    [InlineData("name", true, false)]
    [InlineData("name", false, true)]
    [InlineData("name", true, true)]
    [InlineData("scope", false, false)]
    [InlineData("scope", true, false)]
    [InlineData("scope", false, true)]
    [InlineData("scope", true, true)]
    public async Task should_keep_failing_until_the_shared_tier_drops_the_deleted_value(
        string call,
        bool withBreaker,
        bool withRecovery
    )
    {
        // given a value both tiers hold, and a shared tier that goes down before the delete
        var node = _CreateNode(withBreaker, withRecovery);
        await _StoreAndCacheAsync(node, "A");
        _shared.IsDown = true;
        Func<Task> delete = string.Equals(call, "name", StringComparison.Ordinal)
            ? () => node.DeleteAsync("A", _Provider, _Key, AbortToken)
            : async () => await node.DeleteAsync(_Provider, _Key, AbortToken);

        // when the delete commits its row, and the retry runs before the shared tier is back
        await delete.Should().ThrowAsync<InvalidOperationException>().WithMessage("L2 is down");
        _rows.Should().BeEmpty();
        await delete.Should().ThrowAsync<InvalidOperationException>().WithMessage("L2 is down");

        // then a retry that reaches the shared tier succeeds, even while an open circuit still hides its entries, and a
        // peer no longer reads the deleted value from it
        _shared.IsDown = false;
        await delete.Should().NotThrowAsync();
        (await _CreateNode().GetOrDefaultAsync("A", _Provider, _Key, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_clear_what_a_failed_scope_delete_left_cached_when_the_retry_finds_a_newer_row()
    {
        // given a scope delete that removed A and B but could not reach the shared tier
        var node = _CreateNode();
        await _StoreAndCacheAsync(node, "A", "B");
        _shared.IsDown = true;
        var delete = () => node.DeleteAsync(_Provider, _Key, AbortToken);
        await delete.Should().ThrowAsync<InvalidOperationException>();
        _shared.IsDown = false;

        // when another writer adds C before the retry
        _rows.Add(_Row("C"));
        var removed = await delete();

        // then the retry deletes C, clears A and B too, and returns all three to be announced
        removed.Should().BeEquivalentTo("A", "B", "C");
        var peer = _CreateNode();
        var values = await peer.GetAllAsync(["A", "B", "C"], _Provider, _Key, AbortToken);
        values.Should().OnlyContain(static value => value.Value == null);
    }

    [Fact]
    public async Task should_report_a_name_it_cleared_unseen_when_an_open_circuit_hides_its_entry()
    {
        // given a failed scope delete that left A in the shared tier and opened the circuit
        var node = _CreateNode(withBreaker: true);
        await _StoreAndCacheAsync(node, "A");
        _shared.IsDown = true;
        var delete = () => node.DeleteAsync(_Provider, _Key, AbortToken);
        await delete.Should().ThrowAsync<InvalidOperationException>();
        _shared.IsDown = false;

        // when the retry runs before the circuit closes, so its read reports A as missing
        var removed = await delete();

        // then it clears A and returns it to be announced, and leaves out B and C, which it knows held nothing
        removed.Should().Equal("A");
    }

    [Fact]
    public async Task should_not_report_a_name_as_removed_when_the_scope_held_nothing()
    {
        // given a scope nobody read or wrote, so neither tier holds an entry
        var node = _CreateNode();

        // when
        var first = await node.DeleteAsync(_Provider, _Key, AbortToken);
        var second = await node.DeleteAsync(_Provider, _Key, AbortToken);

        // then the empty entries the first call wrote to prove the shared tier answered are not mistaken for values
        first.Should().BeEmpty();
        second.Should().BeEmpty();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }

        _tiers.ForEach(static tier => tier.Dispose());
        await base.DisposeAsyncCore();
    }

    private async Task _StoreAndCacheAsync(SettingValueStore node, params string[] names)
    {
        _rows.AddRange(names.Select(_Row));

        foreach (var name in names)
        {
            (await node.GetOrDefaultAsync(name, _Provider, _Key, AbortToken)).Should().Be("on");
        }
    }

    private static SettingValueRecord _Row(string name) => new(Guid.NewGuid(), name, "on", _Provider, _Key);

    private SettingValueStore _CreateNode(bool withBreaker = false, bool withRecovery = false)
    {
        var options = new HybridCacheOptions { EnableAutoRecovery = withRecovery };

        if (withBreaker)
        {
            options.DistributedCacheCircuitBreakerDuration = TimeSpan.FromMinutes(1);
        }

        var node = new HybridCache(_CreateTier(), _shared, new FakeBackplane(), options, timeProvider: _timeProvider);
        _nodes.Add(node);

        return new SettingValueStore(
            _repository,
            _definitionManager,
            Substitute.For<IGuidGenerator>(),
            new Cache<SettingValueCacheItem>(node),
            Options.Create(new SettingManagementOptions { ValueCacheExpiration = TimeSpan.FromHours(5) }),
            NullLogger<SettingValueStore>.Instance
        );
    }

    private InMemoryCache _CreateTier()
    {
        var tier = new InMemoryCache(_timeProvider, new InMemoryCacheOptions { CloneValues = true });
        _tiers.Add(tier);

        return tier;
    }
}
