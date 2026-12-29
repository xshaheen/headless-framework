// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.MultiTenancy;
using Headless.Settings;
using Headless.Settings.Resources;
using Headless.Testing.Tests;
using Tests.Fakes;

namespace Tests.Values;

/// <summary>
/// A read for a named user falls back through the chain that user really inherits. From host scope the manager learns
/// the user's tenant from <see cref="IUserTenantResolver"/>; without one it cannot tell, so a read falls back through
/// the host's chain. A write stores the value it is given whatever that chain holds, so it never asks the resolver.
/// </summary>
public sealed class SettingManagerUserScopeTests : TestBase
{
    private const string _Setting = "Theme";
    private static readonly Setting<string?> _SettingKey = new(_Setting, SettingScope.User);
    private const string _Tenant = "acme";
    private const string _UserId = "user-1";

    private readonly SettingDefinition _definition = new(_Setting);
    private readonly ISettingValueStore _store = Substitute.For<ISettingValueStore>();
    private readonly CurrentTenant _currentTenant = new(AsyncLocalCurrentTenantAccessor.Instance);
    private readonly FakeSettingValueProvider _user = new() { Name = SettingValueProviderNames.User };
    private readonly FakeSettingValueProvider _global = new() { Name = SettingValueProviderNames.Global };
    private readonly IUserTenantResolver _resolver = Substitute.For<IUserTenantResolver>();
    private readonly SettingManager _sut;
    private readonly SettingManager _sutWithResolver;

    public SettingManagerUserScopeTests()
    {
        // acme overrides the theme to "light"; the global value is "dark". NSubstitute would answer "" for any other
        // scope, which reads as a stored value.
        _store
            .GetOrDefaultAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        _store
            .GetOrDefaultAsync(_Setting, SettingValueProviderNames.Tenant, _Tenant, Arg.Any<CancellationToken>())
            .Returns("light");
        _global.SetValue(_Setting, "dark");

        _store
            .GetAllAsync(
                Arg.Any<HashSet<string>>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => []);
        _store
            .GetAllAsync(
                Arg.Any<HashSet<string>>(),
                SettingValueProviderNames.Tenant,
                _Tenant,
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => [new SettingValue(_Setting, "light")]);
        _resolver.GetTenantIdAsync(_UserId, Arg.Any<CancellationToken>()).Returns(_Tenant);

        var definitions = Substitute.For<ISettingDefinitionManager>();
        definitions.FindAsync(_Setting, Arg.Any<CancellationToken>()).Returns(_definition);
        definitions.GetAllAsync(Arg.Any<CancellationToken>()).Returns([_definition]);

        var providers = Substitute.For<ISettingValueProviderManager>();
        providers.Providers.Returns([_user, new TenantSettingValueProvider(_store, _currentTenant), _global]);

        var hostIdentity = Substitute.For<IHostIdentityAccessor>();
        hostIdentity.HostName.Returns("host");

        _sut = new SettingManager(
            definitions,
            _store,
            providers,
            Substitute.For<ISettingEncryptionService>(),
            new DefaultSettingErrorsDescriptor(),
            hostIdentity,
            _currentTenant
        );
        _sutWithResolver = new SettingManager(
            definitions,
            _store,
            providers,
            Substitute.For<ISettingEncryptionService>(),
            new DefaultSettingErrorsDescriptor(),
            hostIdentity,
            _currentTenant,
            userTenantResolver: _resolver
        );
    }

    [Fact]
    public async Task should_keep_a_host_write_for_a_user_whose_tenant_it_cannot_see()
    {
        // when a host administrator sets the user's theme to "dark", which equals the global value
        await _sut.SetAndCommitAsync(
            _SettingKey,
            "dark",
            SettingValueProviderNames.User,
            _UserId,
            cancellationToken: AbortToken
        );

        // then it is stored: the user would otherwise inherit acme's "light"
        (await _user.GetOrDefaultAsync(_definition, _UserId, AbortToken)).Should().Be("dark");
    }

    [Fact]
    public async Task should_store_a_write_equal_to_the_tenants_value_inside_that_tenant()
    {
        // given the write runs inside the user's tenant
        using var tenant = _currentTenant.Change(_Tenant);

        // when the value equals acme's override
        await _sut.SetAndCommitAsync(
            _SettingKey,
            "light",
            SettingValueProviderNames.User,
            _UserId,
            cancellationToken: AbortToken
        );

        // then the user holds its own value
        (await _user.GetOrDefaultAsync(_definition, _UserId, AbortToken)).Should().Be("light");
    }

    [Fact]
    public async Task should_store_a_current_user_write_equal_to_the_global_value()
    {
        // when the current user (no explicit key) writes the global value from host scope
        await _sut.SetAndCommitAsync(
            _SettingKey,
            "dark",
            SettingValueProviderNames.User,
            providerKey: null,
            cancellationToken: AbortToken
        );

        // then
        (await _user.GetOrDefaultAsync(_definition, providerKey: null, AbortToken)).Should().Be("dark");
    }

    [Fact]
    public async Task should_read_a_host_scope_user_value_through_the_host_chain_without_a_resolver()
    {
        // when a host administrator reads the user's theme with no way to tell the user's tenant
        var value = await _sut.GetValueAsync(
            _SettingKey,
            SettingValueProviderNames.User,
            _UserId,
            cancellationToken: AbortToken
        );

        // then the Tenant level reads the host, so the global value answers
        value.Value.Should().Be("dark");
        value.Provider.Should().Be(new SettingValueProvider(SettingValueProviderNames.Global, Key: null));
    }

    [Fact]
    public async Task should_read_a_host_scope_user_value_through_the_users_tenant()
    {
        // when a host administrator reads the theme of a user the resolver places in acme
        var value = await _sutWithResolver.GetForUserAsync(_SettingKey, _UserId, cancellationToken: AbortToken);
        var attributed = await _sutWithResolver.GetValueAsync(
            _SettingKey,
            SettingValueProviderNames.User,
            _UserId,
            cancellationToken: AbortToken
        );

        // then the user sees acme's override, attributed to acme
        value.Should().Be("light");
        attributed.Provider.Should().Be(new SettingValueProvider(SettingValueProviderNames.Tenant, _Tenant));
    }

    [Fact]
    public async Task should_read_every_host_scope_user_value_through_the_users_tenant()
    {
        // when a host administrator reads all of the user's settings
        var values = await _sutWithResolver.GetAllForUserAsync(_UserId, cancellationToken: AbortToken);

        // then the theme comes from acme
        values
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                new SettingValue(_Setting, "light", new SettingValueProvider(SettingValueProviderNames.Tenant, _Tenant))
            );
    }

    [Fact]
    public async Task should_show_the_users_tenant_value_as_the_inherited_value_of_a_versioned_read()
    {
        // given a User provider that versions its values, holding none for the user
        _store
            .GetAllVersionedAsync(
                Arg.Any<HashSet<string>>(),
                SettingValueProviderNames.User,
                _UserId,
                Arg.Any<CancellationToken>()
            )
            .Returns(new VersionedSettingValues([new SettingValue(_Setting, Value: null)], "v1"));
        var providers = Substitute.For<ISettingValueProviderManager>();
        providers.Providers.Returns([
            new UserSettingValueProvider(_store, Substitute.For<ICurrentUser>()),
            new TenantSettingValueProvider(_store, _currentTenant),
            _global,
        ]);
        var definitions = Substitute.For<ISettingDefinitionManager>();
        definitions.FindAsync(_Setting, Arg.Any<CancellationToken>()).Returns(_definition);
        var sut = new SettingManager(
            definitions,
            _store,
            providers,
            Substitute.For<ISettingEncryptionService>(),
            new DefaultSettingErrorsDescriptor(),
            Substitute.For<IHostIdentityAccessor>(),
            _currentTenant,
            userTenantResolver: _resolver
        );

        // when a host administrator reads the user's group with fallback
        var values = await sut.GetVersionedAsync(
            [_SettingKey],
            SettingValueProviderNames.User,
            _UserId,
            fallback: true,
            AbortToken
        );

        // then the absent user value shows what the user inherits from acme
        values.Values.Should().ContainSingle().Which.Value.Should().Be("light");
    }

    [Fact]
    public async Task should_read_a_host_users_value_through_the_host_chain()
    {
        // given the resolver places the user in no tenant
        _resolver.GetTenantIdAsync(_UserId, Arg.Any<CancellationToken>()).Returns((string?)null);

        // when
        var value = await _sutWithResolver.GetForUserAsync(_SettingKey, _UserId, cancellationToken: AbortToken);

        // then a host user inherits the host's chain
        value.Should().Be("dark");
    }

    [Fact]
    public async Task should_not_ask_the_resolver_inside_a_tenant_or_for_the_current_user()
    {
        // when a read names the user inside a tenant, and another reads for the current user from host scope
        using (_currentTenant.Change("other"))
        {
            await _sutWithResolver.GetForUserAsync(_SettingKey, _UserId, cancellationToken: AbortToken);
        }

        await _sutWithResolver.GetAsync(_SettingKey, cancellationToken: AbortToken);

        // then the ambient tenant answers both
        await _resolver.DidNotReceiveWithAnyArgs().GetTenantIdAsync(default!, AbortToken);
    }

    [Theory]
    [InlineData("light")] // what acme gives the user
    [InlineData("dark")] // the global value, which acme overrides
    public async Task should_store_a_host_write_for_a_named_user_without_asking_for_the_tenant(string value)
    {
        // when a host administrator sets the user's theme
        await _sutWithResolver.SetForUserAndCommitAsync(_SettingKey, value, _UserId, cancellationToken: AbortToken);

        // then the value is stored as given, and no lookup of the user's tenant was needed
        (await _user.GetOrDefaultAsync(_definition, _UserId, AbortToken)).Should().Be(value);
        await _resolver.DidNotReceiveWithAnyArgs().GetTenantIdAsync(default!, AbortToken);
    }
}
