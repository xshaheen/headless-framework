// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.Features;
using Headless.Features.Resources;
using Headless.MultiTenancy;
using Headless.Security;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Fakes;

namespace Tests.Values;

/// <summary>
/// The Edition fallback resolves the edition of the tenant being read, not the caller's: a host administrator acting
/// for a tenant, a user of one tenant acting for another, and a job that restored only the tenant all see that
/// tenant's edition (through <see cref="ITenantEditionResolver"/>). A write stores the value it is given whatever the
/// edition holds, so it never asks for one.
/// </summary>
public sealed class FeatureManagerEditionScopeTests : TestBase
{
    private const string _Feature = "MaxUsers";
    private static readonly Feature<string?> _FeatureKey = new(_Feature);
    private const string _Tenant = "acme";

    private readonly FakeFeatureValueStore _store = new();
    private readonly ICurrentPrincipalAccessor _principalAccessor = Substitute.For<ICurrentPrincipalAccessor>();
    private readonly CurrentTenant _currentTenant = new(AsyncLocalCurrentTenantAccessor.Instance);
    private readonly ITenantEditionResolver _resolver = Substitute.For<ITenantEditionResolver>();
    private readonly FeatureDefinition _definition = new(_Feature, defaultValue: "10");

    public FeatureManagerEditionScopeTests()
    {
        // acme subscribes to "pro", which raises the default of 10 to 50; "basic" keeps 10.
        _store.Seed(_Feature, EditionFeatureValueProvider.ProviderName, "pro", "50");
        _store.Seed(_Feature, EditionFeatureValueProvider.ProviderName, "basic", "10");
        _resolver.GetEditionIdAsync(_Tenant, Arg.Any<CancellationToken>()).Returns("pro");
    }

    [Fact]
    public async Task should_keep_a_host_write_for_a_tenant_whose_edition_is_unknown()
    {
        // given a host administrator with no tenant and no edition claim, and no edition resolver
        _principalAccessor.Principal.Returns(_Principal());
        var sut = _CreateManager(editionResolver: null);

        // when the administrator sets acme back to 10, which equals the default
        await sut.SetAndCommitAsync(
            _FeatureKey,
            "10",
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );

        // then the value is stored: acme would otherwise inherit 50 from its edition
        _store.Find(_Feature, TenantFeatureValueProvider.ProviderName, _Tenant).Should().Be("10");
    }

    [Fact]
    public async Task should_store_another_tenants_write_that_equals_the_callers_edition()
    {
        // given a user of tenant-b on "basic" (10), and no edition resolver
        _principalAccessor.Principal.Returns(_Principal(tenantId: "tenant-b", editionId: "basic"));
        using var ambient = _currentTenant.Change("tenant-b");
        var sut = _CreateManager(editionResolver: null);

        // when that user sets acme's value to 10
        await sut.SetAndCommitAsync(
            _FeatureKey,
            "10",
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );

        // then
        _store.Find(_Feature, TenantFeatureValueProvider.ProviderName, _Tenant).Should().Be("10");
    }

    [Fact]
    public async Task should_keep_a_tenants_value_equal_to_its_edition_after_the_edition_changes()
    {
        // given a host administrator who sets acme to 50, which "pro" already gives it
        _principalAccessor.Principal.Returns(_Principal());
        var sut = _CreateManager(_resolver);
        await sut.SetAndCommitAsync(
            _FeatureKey,
            "50",
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );
        await _resolver.DidNotReceiveWithAnyArgs().GetEditionIdAsync(default!, AbortToken);

        // when "pro" changes
        await sut.SetForEditionAndCommitAsync(_FeatureKey, "100", "pro", cancellationToken: AbortToken);

        // then acme keeps what was set for it
        (await sut.GetForTenantAsync(_FeatureKey, _Tenant, cancellationToken: AbortToken)).Should().Be("50");

        // and null returns acme to its edition
        await sut.SetForTenantAndCommitAsync(_FeatureKey, null, _Tenant, cancellationToken: AbortToken);
        _store.Find(_Feature, TenantFeatureValueProvider.ProviderName, _Tenant).Should().BeNull();
        (await sut.GetForTenantAsync(_FeatureKey, _Tenant, cancellationToken: AbortToken)).Should().Be("100");
    }

    [Fact]
    public async Task should_keep_an_editions_value_equal_to_the_default_after_the_default_changes()
    {
        // given a "trial" edition set to 10, which the default already gives it
        var sut = _CreateManager(editionResolver: null);
        await sut.SetForEditionAndCommitAsync(_FeatureKey, "10", "trial", cancellationToken: AbortToken);

        // when the default changes
        _definition.DefaultValue = "99";

        // then the edition keeps what was set for it
        (await sut.GetForEditionAsync(_FeatureKey, "trial", cancellationToken: AbortToken)).Should().Be("10");

        // and null returns the edition to the default
        await sut.SetForEditionAndCommitAsync(_FeatureKey, null, "trial", cancellationToken: AbortToken);
        _store.Find(_Feature, EditionFeatureValueProvider.ProviderName, "trial").Should().BeNull();
        (await sut.GetForEditionAsync(_FeatureKey, "trial", cancellationToken: AbortToken)).Should().Be("99");
    }

    [Fact]
    public async Task should_store_a_tenant_users_own_write_that_equals_its_edition_value()
    {
        // given a user of acme carrying the "pro" claim, in acme's request
        _principalAccessor.Principal.Returns(_Principal(tenantId: _Tenant, editionId: "pro"));
        using var ambient = _currentTenant.Change(_Tenant);
        var sut = _CreateManager(editionResolver: null);

        // when the user writes the value its edition already supplies
        await sut.SetAndCommitAsync(
            _FeatureKey,
            "50",
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );

        // then
        _store.Find(_Feature, TenantFeatureValueProvider.ProviderName, _Tenant).Should().Be("50");
    }

    [Fact]
    public async Task should_resolve_the_edition_of_a_restored_tenant_without_a_principal()
    {
        // given a job that restored acme but no principal
        _principalAccessor.Principal.Returns((ClaimsPrincipal?)null);
        using var ambient = _currentTenant.Change(_Tenant);
        var sut = _CreateManager(_resolver);

        // when
        var value = await sut.GetValueAsync(_FeatureKey, cancellationToken: AbortToken);

        // then acme's edition value applies, as it does in acme's HTTP requests
        value.Value.Should().Be("50");
        value.Provider!.Name.Should().Be(EditionFeatureValueProvider.ProviderName);
    }

    [Fact]
    public async Task should_read_a_tenants_fallback_through_its_edition_from_the_host()
    {
        // given a host administrator and a resolver that knows acme is on "pro"
        _principalAccessor.Principal.Returns(_Principal());
        var sut = _CreateManager(_resolver);

        // when
        var single = await sut.GetValueAsync(
            _FeatureKey,
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );
        var all = await sut.GetAllAsync(
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );

        // then
        single.Value.Should().Be("50");
        all.Should().ContainSingle().Which.Value.Should().Be("50");
        _currentTenant.Id.Should().BeNull();
    }

    [Fact]
    public async Task should_not_read_the_callers_edition_claim_for_another_tenant()
    {
        // given a user of tenant-b on "pro", and no edition resolver
        _principalAccessor.Principal.Returns(_Principal(tenantId: "tenant-b", editionId: "pro"));
        using var ambient = _currentTenant.Change("tenant-b");
        var sut = _CreateManager(editionResolver: null);

        // when that user reads acme's value with fallback
        var value = await sut.GetValueAsync(
            _FeatureKey,
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );

        // then tenant-b's edition is not reported as acme's
        value.Value.Should().Be("10");
        value.Provider!.Name.Should().Be(DefaultValueFeatureValueProvider.ProviderName);
    }

    [Fact]
    public async Task should_resolve_the_tenants_edition_through_the_cached_store_from_the_host()
    {
        // given a real cached store, where the host's own read already cached the Edition entry it resolves (none)
        _principalAccessor.Principal.Returns(_Principal());
        using var cache = new InMemoryCache(TimeProvider.System, new InMemoryCacheOptions());
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        repository
            .GetListAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                string.Equals(call.ArgAt<string>(0), EditionFeatureValueProvider.ProviderName, StringComparison.Ordinal)
                && string.Equals(call.ArgAt<string?>(1), "pro", StringComparison.Ordinal)
                    ?
                    [
                        new FeatureValueRecord(
                            Guid.NewGuid(),
                            _Feature,
                            "50",
                            EditionFeatureValueProvider.ProviderName,
                            "pro"
                        ),
                    ]
                    : []
            );
        var definitions = Substitute.For<IFeatureDefinitionManager>();
        definitions.FindAsync(_Feature, Arg.Any<CancellationToken>()).Returns(_definition);
        definitions.GetFeaturesAsync(Arg.Any<CancellationToken>()).Returns([_definition]);
        var store = new FeatureValueStore(
            definitions,
            repository,
            Substitute.For<IGuidGenerator>(),
            cache,
            NullLogger<FeatureValueStore>.Instance
        );
        var sut = _CreateManager(_resolver, store, definitions);
        (await sut.GetAsync(_FeatureKey, cancellationToken: AbortToken)).Should().Be("10");

        // when the administrator reads acme with fallback, twice so the second read is served from the cache
        var cold = await sut.GetValueAsync(
            _FeatureKey,
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );
        var warm = await sut.GetValueAsync(
            _FeatureKey,
            TenantFeatureValueProvider.ProviderName,
            _Tenant,
            cancellationToken: AbortToken
        );

        // then both resolve acme's edition, not the host's cached empty edition entry
        cold.Value.Should().Be("50");
        warm.Value.Should().Be("50");
        await _resolver.Received(2).GetEditionIdAsync(_Tenant, AbortToken);
    }

    [Fact]
    public async Task should_read_warm_tenant_overrides_even_when_the_edition_resolver_is_down()
    {
        _principalAccessor.Principal.Returns(_Principal());
        _resolver
            .GetEditionIdAsync(_Tenant, AbortToken)
            .Returns(ValueTask.FromException<string?>(new IOException("edition store unavailable")));
        using var ambient = _currentTenant.Change(_Tenant);
        using var cache = new InMemoryCache(TimeProvider.System, new InMemoryCacheOptions());
        var key = FeatureValueCacheItem.CalculateCacheKey(_Feature, TenantFeatureValueProvider.ProviderName, _Tenant);
        await cache.UpsertAsync(key, new FeatureValueCacheItem("25"), expiration: null, AbortToken);
        var definitions = Substitute.For<IFeatureDefinitionManager>();
        var store = new FeatureValueStore(
            definitions,
            Substitute.For<IFeatureValueRecordRepository>(),
            Substitute.For<IGuidGenerator>(),
            cache,
            NullLogger<FeatureValueStore>.Instance
        );
        var sut = _CreateManager(_resolver, store, definitions);

        (await sut.GetAsync(_FeatureKey, cancellationToken: AbortToken)).Should().Be("25");
        var batch = await sut.GetAllAsync(
            [.. new HashSet<string>(StringComparer.Ordinal) { _Feature }.Select(Feature.FromRuntimeName<string?>)],
            AbortToken
        );
        batch[_Feature].Value.Should().Be("25");
    }

    [Fact]
    public async Task should_refuse_edition_writes_and_deletes_without_active_edition_and_store_nothing()
    {
        // given host scope with no edition claim and no resolver
        _principalAccessor.Principal.Returns(_Principal());
        var sut = _CreateManager(editionResolver: null);
        var provider = new EditionFeatureValueProvider(_store, _currentTenant, _principalAccessor);
        var unit = Substitute.For<IUnitOfWork>();

        // when / then
        var setOne = () =>
            sut.SetAndCommitAsync(
                _FeatureKey,
                "99",
                EditionFeatureValueProvider.ProviderName,
                providerKey: null,
                cancellationToken: AbortToken
            );
        var setBatch = () =>
            sut.SetAndCommitAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal) { [_Feature] = "99" },
                EditionFeatureValueProvider.ProviderName,
                providerKey: null,
                cancellationToken: AbortToken
            );
        var setDirect = () => provider.SetAsync(_definition, "99", providerKey: null, AbortToken);
        var setAllDirect = () => provider.SetAllAsync([new(_definition, "99")], providerKey: null, AbortToken);
        var deleteAllDirect = () => provider.DeleteAllAsync(providerKey: null, AbortToken);
        var setEnlisted = () =>
            provider.SetAllEnlistedAsync(unit, [new(_definition, "99")], providerKey: null, AbortToken);
        var deleteEnlisted = () => provider.DeleteAllEnlistedAsync(unit, providerKey: null, AbortToken);
        var setVersioned = () =>
            provider.SetAllVersionedAsync([new(_definition, "99")], providerKey: null, "v1", AbortToken);
        var setVersionedEnlisted = () =>
            provider.SetAllVersionedEnlistedAsync(unit, [new(_definition, "99")], providerKey: null, "v1", AbortToken);

        foreach (
            var act in new Func<Task>[]
            {
                setOne,
                setBatch,
                setDirect,
                setAllDirect,
                deleteAllDirect,
                setEnlisted,
                deleteEnlisted,
                setVersioned,
                setVersionedEnlisted,
            }
        )
        {
            (await act.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should()
                .Contain("edition")
                .And.Contain("provider key");
        }

        _store.Find(_Feature, EditionFeatureValueProvider.ProviderName, providerKey: null).Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_edition_clear_without_active_edition_and_preserve_every_editions_rows()
    {
        // given two editions stored in a repository where FindAllAsync(name, "Edition", null) matches every edition
        _principalAccessor.Principal.Returns(_Principal());
        var rows = new List<FeatureValueRecord>
        {
            new(Guid.NewGuid(), _Feature, "50", EditionFeatureValueProvider.ProviderName, "pro"),
            new(Guid.NewGuid(), _Feature, "10", EditionFeatureValueProvider.ProviderName, "basic"),
        };
        var repository = Substitute.For<IFeatureValueRecordRepository>();
        repository
            .FindAllAsync(_Feature, EditionFeatureValueProvider.ProviderName, Arg.Any<string?>(), AbortToken)
            .Returns(call =>
            {
                var key = call.ArgAt<string?>(2);
                return key is null
                    ? [.. rows]
                    : [.. rows.Where(r => string.Equals(r.ProviderKey, key, StringComparison.Ordinal))];
            });
        repository
            .GetListAsync(
                Arg.Any<HashSet<string>>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var names = call.ArgAt<HashSet<string>>(0);
                var providerName = call.ArgAt<string>(1);
                var key = call.ArgAt<string?>(2);
                return
                [
                    .. rows.Where(r =>
                        names.Contains(r.Name)
                        && string.Equals(r.ProviderName, providerName, StringComparison.Ordinal)
                        && string.Equals(r.ProviderKey, key, StringComparison.Ordinal)
                    ),
                ];
            });
        repository
            .When(r => r.DeleteAsync(Arg.Any<IReadOnlyCollection<FeatureValueRecord>>(), AbortToken))
            .Do(call =>
            {
                var toRemove = call.ArgAt<IReadOnlyCollection<FeatureValueRecord>>(0).Select(r => r.Id).ToHashSet();
                rows.RemoveAll(r => toRemove.Contains(r.Id));
            });

        using var cache = new InMemoryCache(TimeProvider.System, new InMemoryCacheOptions());
        var definitions = Substitute.For<IFeatureDefinitionManager>();
        definitions.GetFeaturesAsync(AbortToken).Returns([_definition]);
        var store = new FeatureValueStore(
            definitions,
            repository,
            Substitute.For<IGuidGenerator>(),
            cache,
            NullLogger<FeatureValueStore>.Instance
        );
        var provider = new EditionFeatureValueProvider(store, _currentTenant, _principalAccessor);

        // when
        var act = () => provider.ClearAsync(_definition, providerKey: null, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
        rows.Should().HaveCount(2);
        await repository.DidNotReceiveWithAnyArgs().DeleteAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_return_empty_edition_reads_without_calling_store_when_resolver_returns_null()
    {
        // given a tenant whose edition resolver returns null (editionless tenant)
        _principalAccessor.Principal.Returns((ClaimsPrincipal?)null);
        using var ambient = _currentTenant.Change("free-tenant");
        var resolver = Substitute.For<ITenantEditionResolver>();
        resolver.GetEditionIdAsync("free-tenant", AbortToken).Returns((string?)null);
        var store = Substitute.For<IFeatureValueStore>();
        var provider = new EditionFeatureValueProvider(store, _currentTenant, _principalAccessor, resolver);
        var unit = Substitute.For<IUnitOfWork>();
        var expectedVersion = FeatureValueVersion.Compute(
            EditionFeatureValueProvider.ProviderName,
            providerKey: null,
            [_Feature],
            []
        );

        // when
        var single = await provider.GetOrDefaultAsync(_definition, providerKey: null, AbortToken);
        var all = await provider.GetAllAsync([_definition], providerKey: null, AbortToken);
        var singleEnlisted = await provider.GetOrDefaultEnlistedAsync(unit, _definition, providerKey: null, AbortToken);
        var allEnlisted = await provider.GetAllEnlistedAsync(unit, [_definition], providerKey: null, AbortToken);
        var versioned = await provider.GetAllVersionedAsync([_definition], providerKey: null, AbortToken);

        // then
        single.Should().BeNull();
        all.Should().ContainSingle().Which.Should().BeEquivalentTo(new FeatureValue(_Feature, Value: null));
        singleEnlisted.Should().BeNull();
        allEnlisted.Should().ContainSingle().Which.Should().BeEquivalentTo(new FeatureValue(_Feature, Value: null));
        versioned
            .Values.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(new FeatureValue(_Feature, Value: null));
        versioned.Version.Should().Be(expectedVersion);
        store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_skip_null_edition_key_in_cached_chain_prefetch_when_no_edition_is_active()
    {
        // given a remote cache that somehow holds a stale (Edition, null) entry, and a tenant with no edition
        _principalAccessor.Principal.Returns(_Principal());
        using var ambient = _currentTenant.Change("free-tenant");
        var cache = Substitute.For<ICache>();
        cache.Events.Returns(CacheEvents.NoOp);
        var tenantKey = FeatureValueCacheItem.CalculateCacheKey(
            _Feature,
            TenantFeatureValueProvider.ProviderName,
            "free-tenant"
        );
        var nullEditionKey = FeatureValueCacheItem.CalculateCacheKey(
            _Feature,
            EditionFeatureValueProvider.ProviderName,
            providerKey: null
        );
        cache
            .GetAsync<FeatureValueCacheItem>(tenantKey, AbortToken)
            .Returns(new CacheValue<FeatureValueCacheItem>(new FeatureValueCacheItem(null), hasValue: true));
        cache
            .GetAllAsync<FeatureValueCacheItem>(Arg.Any<IEnumerable<string>>(), AbortToken)
            .Returns(
                new Dictionary<string, CacheValue<FeatureValueCacheItem>>(StringComparer.Ordinal)
                {
                    [tenantKey] = new(new FeatureValueCacheItem(null), hasValue: true),
                    [nullEditionKey] = new(new FeatureValueCacheItem("leaked"), hasValue: true),
                }
            );
        var definitions = Substitute.For<IFeatureDefinitionManager>();
        var store = new FeatureValueStore(
            definitions,
            Substitute.For<IFeatureValueRecordRepository>(),
            Substitute.For<IGuidGenerator>(),
            cache,
            NullLogger<FeatureValueStore>.Instance
        );
        var sut = _CreateManager(editionResolver: null, store, definitions);

        // when
        var single = await sut.GetValueAsync(_FeatureKey, cancellationToken: AbortToken);
        var batch = await sut.GetAllAsync([_FeatureKey], AbortToken);

        // then both fall through to DefaultValue instead of serving the (Edition, null) entry
        single.Value.Should().Be("10");
        single.Provider!.Name.Should().Be(DefaultValueFeatureValueProvider.ProviderName);
        batch[_Feature].Value.Should().Be("10");
        batch[_Feature].Provider!.Name.Should().Be(DefaultValueFeatureValueProvider.ProviderName);
    }

    [Fact]
    public async Task should_read_edition_claim_without_tenant_claim_when_no_ambient_tenant_is_active()
    {
        // given no ambient tenant, and a principal carrying an edition claim without a tenant claim
        _principalAccessor.Principal.Returns(_Principal(tenantId: null, editionId: "pro"));
        var sut = _CreateManager(editionResolver: null);

        // when
        var value = await sut.GetValueAsync(_FeatureKey, cancellationToken: AbortToken);

        // then the edition claim applies (supports single-tenant or host-only apps with per-user editions)
        value.Value.Should().Be("50");
        value.Provider!.Name.Should().Be(EditionFeatureValueProvider.ProviderName);
    }

    [Fact]
    public async Task should_ignore_edition_claims_on_unauthenticated_identities()
    {
        // given an unauthenticated identity carrying a forged edition claim and a resolver returning the tenant's real edition
        var unauthenticated = new ClaimsPrincipal(
            new ClaimsIdentity([
                new Claim(UserClaimTypes.TenantId, _Tenant),
                new Claim(UserClaimTypes.EditionId, "pro"),
            ])
        );
        _principalAccessor.Principal.Returns(unauthenticated);
        _resolver.GetEditionIdAsync(_Tenant, AbortToken).Returns("basic");
        var sut = _CreateManager(_resolver);

        // when
        using var scope = _currentTenant.Change(_Tenant);
        var value = await sut.GetValueAsync(_FeatureKey, cancellationToken: AbortToken);

        // then the unauthenticated claim is ignored and the resolver supplies the real edition
        value.Value.Should().Be("10");
        value.Provider!.Name.Should().Be(EditionFeatureValueProvider.ProviderName);
        await _resolver.Received(1).GetEditionIdAsync(_Tenant, AbortToken);
    }

    [Fact]
    public async Task should_ignore_unauthenticated_identity_when_principal_also_has_authenticated_identity()
    {
        // given a principal whose first identity is unauthenticated with "pro" and second identity is authenticated with "basic"
        var principal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(UserClaimTypes.EditionId, "pro")]),
            new ClaimsIdentity(
                [new Claim(UserClaimTypes.TenantId, _Tenant), new Claim(UserClaimTypes.EditionId, "basic")],
                authenticationType: "test"
            ),
        ]);
        _principalAccessor.Principal.Returns(principal);
        var sut = _CreateManager(editionResolver: null);

        // when
        using var scope = _currentTenant.Change(_Tenant);
        var value = await sut.GetValueAsync(_FeatureKey, cancellationToken: AbortToken);

        // then only the authenticated identity's edition is used
        value.Value.Should().Be("10");
        value.Provider!.Name.Should().Be(EditionFeatureValueProvider.ProviderName);
    }

    [Fact]
    public async Task should_not_mix_tenant_and_edition_claims_across_different_authenticated_identities()
    {
        // given authenticated identity 1 matches current tenant (no edition) while authenticated identity 2 belongs to another tenant ("pro")
        var crossTenantPrincipal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(UserClaimTypes.TenantId, _Tenant)], authenticationType: "test"),
            new ClaimsIdentity(
                [new Claim(UserClaimTypes.TenantId, "tenant-other"), new Claim(UserClaimTypes.EditionId, "pro")],
                authenticationType: "test"
            ),
        ]);
        _principalAccessor.Principal.Returns(crossTenantPrincipal);
        _resolver.GetEditionIdAsync(_Tenant, AbortToken).Returns("basic");
        var sut = _CreateManager(_resolver);

        using var scope = _currentTenant.Change(_Tenant);
        var crossTenantResult = await sut.GetValueAsync(_FeatureKey, cancellationToken: AbortToken);

        // then tenant-other's "pro" edition is never leaked to _Tenant; the resolver supplies _Tenant's real edition
        crossTenantResult.Value.Should().Be("10");
        await _resolver.Received(1).GetEditionIdAsync(_Tenant, AbortToken);

        // given identity 1 belongs to another tenant while identity 2 matches _Tenant with "pro"
        var secondMatchesPrincipal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(UserClaimTypes.TenantId, "tenant-other")], authenticationType: "test"),
            new ClaimsIdentity(
                [new Claim(UserClaimTypes.TenantId, _Tenant), new Claim(UserClaimTypes.EditionId, "pro")],
                authenticationType: "test"
            ),
        ]);
        _principalAccessor.Principal.Returns(secondMatchesPrincipal);
        var noResolverSut = _CreateManager(editionResolver: null);
        var secondMatchResult = await noResolverSut.GetValueAsync(_FeatureKey, cancellationToken: AbortToken);

        // then identity 2's matching edition is used
        secondMatchResult.Value.Should().Be("50");
        secondMatchResult.Provider!.Name.Should().Be(EditionFeatureValueProvider.ProviderName);

        // given identity 1 matches _Tenant (no edition) and identity 2 is an unscoped enrichment identity carrying "pro"
        var enrichedPrincipal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(UserClaimTypes.TenantId, _Tenant)], authenticationType: "test"),
            new ClaimsIdentity([new Claim(UserClaimTypes.EditionId, "pro")], authenticationType: "enrichment"),
        ]);
        _principalAccessor.Principal.Returns(enrichedPrincipal);
        var enrichedResult = await noResolverSut.GetValueAsync(_FeatureKey, cancellationToken: AbortToken);

        // then the unscoped authenticated enrichment identity supplies the edition when no tenant conflicts
        enrichedResult.Value.Should().Be("50");
        enrichedResult.Provider!.Name.Should().Be(EditionFeatureValueProvider.ProviderName);
    }

    private FeatureManager _CreateManager(
        ITenantEditionResolver? editionResolver,
        IFeatureValueStore? store = null,
        IFeatureDefinitionManager? definitionManager = null
    )
    {
        store ??= _store;
        var definitions = definitionManager ?? Substitute.For<IFeatureDefinitionManager>();
        definitions.FindAsync(_Feature, Arg.Any<CancellationToken>()).Returns(_definition);
        definitions.GetFeaturesAsync(Arg.Any<CancellationToken>()).Returns([_definition]);

        var providers = Substitute.For<IFeatureValueProviderManager>();
        providers.ValueProviders.Returns([
            new TenantFeatureValueProvider(store, _currentTenant),
            new EditionFeatureValueProvider(store, _currentTenant, _principalAccessor, editionResolver),
            new DefaultValueFeatureValueProvider(),
        ]);

        var hostIdentity = Substitute.For<IHostIdentityAccessor>();
        hostIdentity.HostName.Returns("host");

        return new FeatureManager(
            definitions,
            store,
            providers,
            new DefaultFeatureErrorsDescriptor(),
            hostIdentity,
            _currentTenant
        );
    }

    private static ClaimsPrincipal _Principal(string? tenantId = null, string? editionId = null)
    {
        List<Claim> claims = [new(UserClaimTypes.UserId, Guid.NewGuid().ToString())];

        if (tenantId is not null)
        {
            claims.Add(new Claim(UserClaimTypes.TenantId, tenantId));
        }

        if (editionId is not null)
        {
            claims.Add(new Claim(UserClaimTypes.EditionId, editionId));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "test"));
    }
}
