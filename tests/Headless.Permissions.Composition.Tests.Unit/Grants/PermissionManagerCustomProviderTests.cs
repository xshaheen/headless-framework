// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Permissions.Resources;
using Headless.Testing.Tests;

namespace Tests.Grants;

/// <summary>A grant provider that keeps its records outside the grant store must still be cleaned up.</summary>
public sealed class PermissionManagerCustomProviderTests : TestBase
{
    private const string _ProviderName = "Vault";

    private readonly IPermissionGrantStore _grantStore = Substitute.For<IPermissionGrantStore>();
    private readonly List<PermissionGrantChangedMessage> _published = [];
    private readonly VaultProvider _provider = new();
    private readonly PermissionManager _sut;

    public PermissionManagerCustomProviderTests()
    {
        var hostIdentity = Substitute.For<IHostIdentityAccessor>();
        hostIdentity.HostName.Returns("test-host");
        var providers = Substitute.For<IPermissionGrantProviderManager>();
        providers.ValueProviders.Returns([_provider]);
        var bus = Substitute.For<IBus>();
        bus.PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Do<PermissionGrantChangedMessage>(_published.Add),
                Arg.Any<PublishOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(default(PublishReceipt)));

        _sut = new PermissionManager(
            Substitute.For<IPermissionDefinitionManager>(),
            providers,
            _grantStore,
            Substitute.For<IPermissionErrorsDescriptor>(),
            hostIdentity,
            new NullCurrentTenant(),
            bus
        );

        _provider.Records.UnionWith([
            ("ws_1:u1", "Orders.Read"),
            ("ws_1:u1", "Orders.Write"),
            ("ws_1:u2", "Orders.Read"),
            ("ws_2:u1", "Orders.Read"),
        ]);
    }

    [Fact]
    public async Task should_unset_through_the_provider()
    {
        // when
        await _sut.UnsetAndCommitAsync(
            Permission.FromRuntimeName("Orders.Write"),
            _ProviderName,
            "ws_1:u1",
            AbortToken
        );

        // then
        _provider.Records.Should().HaveCount(3).And.NotContain(("ws_1:u1", "Orders.Write"));
        _published.Should().ContainSingle().Which.PermissionNames.Should().Equal("Orders.Write");
        _grantStore.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("Orders.Write", "")]
    [InlineData("Orders.Write", "ws_1:u1 ")]
    [InlineData("Orders.Write ", "ws_1:u1")]
    [InlineData("", "ws_1:u1")]
    [InlineData(null, "ws_1:u1")]
    public async Task should_refuse_an_invalid_unset_before_it_reaches_the_provider(string? value, string providerKey)
    {
        var name = value!;

        // given a record under the raw key, which the provider would remove
        _provider.Records.Add((providerKey, name));

        // when
        var one = () =>
            _sut.UnsetAndCommitAsync(Permission.FromRuntimeName(name), _ProviderName, providerKey, AbortToken);
        var batch = () =>
            _sut.UnsetAndCommitAsync(
                [Permission.FromRuntimeName(name), Permission.FromRuntimeName("Orders.Read")],
                _ProviderName,
                providerKey,
                AbortToken
            );
        var none = () => _sut.UnsetAndCommitAsync([], _ProviderName, "ws_1:u1", AbortToken);

        // then
        await one.Should().ThrowAsync<ArgumentException>();
        await batch.Should().ThrowAsync<ArgumentException>();
        await none.Should().ThrowAsync<ArgumentException>();
        _provider.Records.Should().HaveCount(5);
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_one_target_through_the_provider()
    {
        // when
        await _sut.DeleteAndCommitAsync(_ProviderName, "ws_1:u1", AbortToken);

        // then
        _provider.Records.Should().BeEquivalentTo([("ws_1:u2", "Orders.Read"), ("ws_2:u1", "Orders.Read")]);
        _published.Should().ContainSingle().Which.PermissionNames.Should().HaveCount(2);
        _grantStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_several_targets_through_the_provider()
    {
        // when a key repeats and another stores nothing
        await _sut.DeleteAndCommitAsync(_ProviderName, ["ws_1:u1", "ws_1:u2", "ws_1:u1", "missing"], AbortToken);

        // then each affected target is announced once
        _provider.Records.Should().Equal(("ws_2:u1", "Orders.Read"));
        _published.Select(x => x.ProviderKey).Should().BeEquivalentTo("ws_1:u1", "ws_1:u2");
        _grantStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_ask_the_provider_to_delete_an_empty_batch()
    {
        // when
        await _sut.DeleteAndCommitAsync(_ProviderName, [], AbortToken);

        // then
        _provider.BatchDeletes.Should().Be(0);
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_by_prefix_through_the_provider()
    {
        // when
        await _sut.DeleteByProviderKeyPrefixAndCommitAsync(_ProviderName, "ws_1:", AbortToken);

        // then
        _provider.Records.Should().Equal(("ws_2:u1", "Orders.Read"));
        _published.Select(x => x.ProviderKey).Should().BeEquivalentTo("ws_1:u1", "ws_1:u2");
        _grantStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_what_an_unregistered_provider_left_in_the_store()
    {
        // given
        _grantStore.DeleteAsync("Retired", "u1", AbortToken).Returns(["Orders.Read"]);

        // when
        await _sut.DeleteAndCommitAsync("Retired", "u1", AbortToken);

        // then
        _published.Should().ContainSingle().Which.ProviderName.Should().Be("Retired");
    }

    private sealed class VaultProvider : IPermissionGrantProvider
    {
        public HashSet<(string Key, string Name)> Records { get; } = [];

        public int BatchDeletes { get; private set; }

        public string Name => _ProviderName;

        public Task<PermissionGrantResult> CheckAsync(
            PermissionDefinition permission,
            ICurrentUser currentUser,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<MultiplePermissionGrantStatusResult> CheckAsync(
            IReadOnlyCollection<PermissionDefinition> permissions,
            ICurrentUser currentUser,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task SetAsync(
            PermissionDefinition permission,
            string providerKey,
            bool isGranted,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task SetAsync(
            IReadOnlyCollection<PermissionDefinition> permissions,
            string providerKey,
            bool isGranted,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> UnsetAsync(
            IReadOnlyCollection<string> permissionNames,
            string providerKey,
            CancellationToken cancellationToken
        )
        {
            return Task.FromResult<IReadOnlyList<string>>([
                .. permissionNames.Where(name => Records.Remove((providerKey, name))),
            ]);
        }

        public Task<IReadOnlyList<string>> DeleteAllAsync(string providerKey, CancellationToken cancellationToken)
        {
            var names = Records
                .Where(x => string.Equals(x.Key, providerKey, StringComparison.Ordinal))
                .Select(x => x.Name)
                .ToList();

            return UnsetAsync(names, providerKey, cancellationToken);
        }

        public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllAsync(
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken
        )
        {
            BatchDeletes++;
            var deleted = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

            foreach (var key in providerKeys.Distinct(StringComparer.Ordinal))
            {
                var names = await DeleteAllAsync(key, cancellationToken);

                if (names.Count != 0)
                {
                    deleted[key] = names;
                }
            }

            return deleted;
        }

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
            string providerKeyPrefix,
            CancellationToken cancellationToken
        )
        {
            var keys = Records
                .Select(x => x.Key)
                .Where(key => key.StartsWith(providerKeyPrefix, StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);

            return DeleteAllAsync(keys, cancellationToken);
        }
    }
}
