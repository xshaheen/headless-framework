// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Features;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests.Values;

public sealed class UnitOfWorkFeaturesTests : TestBase
{
    private static readonly Feature<string?> _Seats = new("Seats");
    private static readonly Feature<bool> _Api = new("Api");
    private static readonly Feature<bool> _Sso = new("Sso");

    private static readonly (string Provider, string Key)[] _Scopes =
    [
        (FeatureValueProviderNames.Tenant, "t1"),
        (FeatureValueProviderNames.Edition, "pro"),
    ];

    private readonly IUnitOfWorkFeatures _feature = Substitute.For<IUnitOfWorkFeatures>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();

    public UnitOfWorkFeaturesTests()
    {
        _unit
            .GetOrAdd(
                Arg.Any<IUnitOfWorkFeatures>(),
                Arg.Any<Func<IUnitOfWork, IUnitOfWorkFeatures, UnitOfWorkFeatures>>()
            )
            .Returns(call =>
                call.Arg<Func<IUnitOfWork, IUnitOfWorkFeatures, UnitOfWorkFeatures>>()(
                    _unit,
                    call.Arg<IUnitOfWorkFeatures>()
                )
            );
    }

    [Fact]
    public async Task should_bind_every_write_to_the_unit_it_was_read_from()
    {
        // given
        _unit.GetFeature<IUnitOfWorkFeatures>().Returns(_feature);
        var features = _unit.Features;
        var batch = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Exports"] = "false" };

        // when
        await features.SetAsync(
            Feature.FromRuntimeName<string>("Reports"),
            "10",
            "Edition",
            "pro",
            cancellationToken: AbortToken
        );
        await features.SetAsync(batch, "Tenant", "t1", cancellationToken: AbortToken);
        await features.SetForTenantAsync(
            Feature.FromRuntimeName<string>("Seats"),
            "5",
            "t1",
            cancellationToken: AbortToken
        );
        await features.GrantToTenantAsync(Feature.FromRuntimeName<bool>("Api"), "t1", AbortToken);
        await features.RevokeFromTenantAsync(Feature.FromRuntimeName<bool>("Sso"), "t1", AbortToken);
        await features.SetForEditionAsync(
            Feature.FromRuntimeName<string>("Seats"),
            "50",
            "pro",
            cancellationToken: AbortToken
        );
        await features.SetVersionedAsync(batch, "Tenant", "t1", "v1", AbortToken);
        await features.DeleteAsync("Tenant", "t1", AbortToken);
        await features.DeleteAsync("Workspace", ["ws:u1", "ws:u2"], AbortToken);
        await features.DeleteByProviderKeyPrefixAsync("Workspace", "ws:", AbortToken);

        // then
        await _feature.Received(1).SetVersionedAsync(_unit, batch, "Tenant", "t1", "v1", AbortToken);
        await _feature
            .Received(1)
            .SetAsync(_unit, _One("Reports", "10"), "Edition", "pro", cancellationToken: AbortToken);
        await _feature.Received(1).SetAsync(_unit, batch, "Tenant", "t1", cancellationToken: AbortToken);
        await _feature
            .Received(1)
            .SetAsync(_unit, _One("Seats", "5"), FeatureValueProviderNames.Tenant, "t1", cancellationToken: AbortToken);
        await _feature
            .Received(1)
            .SetAsync(
                _unit,
                _One("Api", "true"),
                FeatureValueProviderNames.Tenant,
                "t1",
                cancellationToken: AbortToken
            );
        await _feature
            .Received(1)
            .SetAsync(
                _unit,
                _One("Sso", "false"),
                FeatureValueProviderNames.Tenant,
                "t1",
                cancellationToken: AbortToken
            );
        await _feature
            .Received(1)
            .SetAsync(
                _unit,
                _One("Seats", "50"),
                FeatureValueProviderNames.Edition,
                "pro",
                cancellationToken: AbortToken
            );
        await _feature.Received(1).DeleteAsync(_unit, "Tenant", "t1", AbortToken);
        await _feature
            .Received(1)
            .DeleteAsync(
                _unit,
                "Workspace",
                Arg.Is<IReadOnlyCollection<string>>(keys => keys.SequenceEqual(new[] { "ws:u1", "ws:u2" })),
                AbortToken
            );
        await _feature.Received(1).DeleteByProviderKeyPrefixAsync(_unit, "Workspace", "ws:", AbortToken);
    }

    [Fact]
    public async Task should_write_clear_and_delete_for_a_tenant_and_an_edition()
    {
        // given
        _unit.GetFeature<IUnitOfWorkFeatures>().Returns(_feature);
        var features = _unit.Features;
        var batch = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Seats"] = "7", ["Api"] = null };

        // when
        await features.UnsetForTenantAsync(_Seats, "t1", AbortToken);
        await features.SetAllForTenantAsync(batch, "t1", AbortToken);
        await features.GrantToTenantAsync(_Api, "t1", AbortToken);
        await features.GrantToTenantAsync([_Api, _Sso, _Api], "t1", AbortToken);
        await features.RevokeFromTenantAsync(_Api, "t1", AbortToken);
        await features.RevokeFromTenantAsync([_Api, _Sso, _Api], "t1", AbortToken);
        await features.DeleteForTenantAsync("t1", AbortToken);
        await features.UnsetForEditionAsync(_Seats, "pro", AbortToken);
        await features.SetAllForEditionAsync(batch, "pro", AbortToken);
        await features.GrantToEditionAsync(_Api, "pro", AbortToken);
        await features.GrantToEditionAsync([_Api, _Sso, _Api], "pro", AbortToken);
        await features.RevokeFromEditionAsync(_Api, "pro", AbortToken);
        await features.RevokeFromEditionAsync([_Api, _Sso, _Api], "pro", AbortToken);
        await features.DeleteForEditionAsync("pro", AbortToken);

        // then
        foreach (var (provider, key) in _Scopes)
        {
            await _feature.Received(1).SetAsync(_unit, _Stored(("Seats", null)), provider, key, AbortToken);
            await _feature.Received(1).SetAsync(_unit, batch, provider, key, AbortToken);
            await _feature.Received(1).SetAsync(_unit, _Stored(("Api", "true")), provider, key, AbortToken);
            await _feature
                .Received(1)
                .SetAsync(_unit, _Stored(("Api", "true"), ("Sso", "true")), provider, key, AbortToken);
            await _feature.Received(1).SetAsync(_unit, _Stored(("Api", "false")), provider, key, AbortToken);
            await _feature
                .Received(1)
                .SetAsync(_unit, _Stored(("Api", "false"), ("Sso", "false")), provider, key, AbortToken);
            await _feature.Received(1).DeleteAsync(_unit, provider, key, AbortToken);
        }
    }

    [Fact]
    public async Task should_refuse_a_null_tenant_or_edition_id()
    {
        // given
        _unit.GetFeature<IUnitOfWorkFeatures>().Returns(_feature);
        var features = _unit.Features;
        var batch = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Seats"] = "7" };
        Func<Task>[] writes =
        [
            () => features.SetForTenantAsync(_Seats, "5", null!, AbortToken),
            () => features.UnsetForTenantAsync(_Seats, null!, AbortToken),
            () => features.SetAllForTenantAsync(batch, null!, AbortToken),
            () => features.GrantToTenantAsync(_Api, null!, AbortToken),
            () => features.GrantToTenantAsync([_Api], null!, AbortToken),
            () => features.RevokeFromTenantAsync(_Api, null!, AbortToken),
            () => features.RevokeFromTenantAsync([_Api], null!, AbortToken),
            () => features.DeleteForTenantAsync(null!, AbortToken),
            () => features.SetForEditionAsync(_Seats, "5", null!, AbortToken),
            () => features.UnsetForEditionAsync(_Seats, null!, AbortToken),
            () => features.SetAllForEditionAsync(batch, null!, AbortToken),
            () => features.GrantToEditionAsync(_Api, null!, AbortToken),
            () => features.GrantToEditionAsync([_Api], null!, AbortToken),
            () => features.RevokeFromEditionAsync(_Api, null!, AbortToken),
            () => features.RevokeFromEditionAsync([_Api], null!, AbortToken),
            () => features.DeleteForEditionAsync(null!, AbortToken),
        ];

        // when & then
        foreach (var write in writes)
        {
            await write.Should().ThrowAsync<ArgumentNullException>();
        }

        _feature.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_null_feature_in_a_batch()
    {
        // given
        _unit.GetFeature<IUnitOfWorkFeatures>().Returns(_feature);
        var features = _unit.Features;

        // when
        var grant = () => features.GrantToTenantAsync([_Api, null!], "t1", AbortToken);
        var revoke = () =>
            features.RevokeFromEditionAsync((IReadOnlyCollection<Feature<bool>>)null!, "pro", AbortToken);

        // then
        await grant.Should().ThrowAsync<ArgumentNullException>();
        await revoke.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void should_name_the_registration_when_features_are_not_registered()
    {
        // given
        _unit.GetFeature<IUnitOfWorkFeatures>().Returns((IUnitOfWorkFeatures?)null);

        // when
        var act = () => _unit.Features;

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*AddHeadlessFeatures*UsePostgreSql, UseSqlServer, or UseSqlite.*")
            .Which.Message.Should()
            .NotContain("UseEntityFramework");
    }

    [Fact]
    public async Task should_reject_null_explicit_scope_keys_without_calling_unit_feature()
    {
        // given
        _unit.GetFeature<IUnitOfWorkFeatures>().Returns(_feature);
        var features = _unit.Features;

        (Func<Task> Call, string ParamName)[] cases =
        [
            (() => features.SetForTenantAsync(_Seats, "5", null!, AbortToken), "tenantId"),
            (() => features.GrantToTenantAsync(_Api, null!, AbortToken), "tenantId"),
            (() => features.RevokeFromTenantAsync(_Sso, null!, AbortToken), "tenantId"),
            (() => features.SetForEditionAsync(_Seats, "50", null!, AbortToken), "editionId"),
            (() => features.DeleteAsync("Tenant", (string)null!, AbortToken), "providerKey"),
            (() => features.DeleteAsync("Workspace", (IReadOnlyCollection<string>)null!, AbortToken), "providerKeys"),
            (() => features.DeleteByProviderKeyPrefixAsync("Workspace", null!, AbortToken), "providerKeyPrefix"),
        ];

        // when / then
        foreach (var (call, paramName) in cases)
        {
            await call.Should().ThrowAsync<ArgumentNullException>().WithParameterName(paramName);
        }

        _feature.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_null_feature_with_public_parameter_name()
    {
        // given
        _unit.GetFeature<IUnitOfWorkFeatures>().Returns(_feature);
        var features = _unit.Features;

        Func<Task>[] cases =
        [
            () => features.SetAsync<string>(null!, "true", "Tenant", "t1", AbortToken),
            () => features.SetForTenantAsync<string>(null!, "true", "t1", AbortToken),
            () => features.GrantToTenantAsync((Feature<bool>)null!, "t1", AbortToken),
            () => features.RevokeFromTenantAsync((Feature<bool>)null!, "t1", AbortToken),
            () => features.SetForEditionAsync<string>(null!, "true", "pro", AbortToken),
        ];

        // when / then
        foreach (var call in cases)
        {
            await call.Should().ThrowAsync<ArgumentNullException>().WithParameterName("feature");
        }

        _feature.ReceivedCalls().Should().BeEmpty();
    }

    private static IReadOnlyDictionary<string, string?> _One(string name, string value)
    {
        return Arg.Is<IReadOnlyDictionary<string, string?>>(x =>
            x.Count == 1 && x.ContainsKey(name) && x[name] == value
        );
    }

    private static IReadOnlyDictionary<string, string?> _Stored(params (string Name, string? Value)[] values)
    {
        return Arg.Is<IReadOnlyDictionary<string, string?>>(x =>
            x.Count == values.Length && values.All(v => x.ContainsKey(v.Name) && x[v.Name] == v.Value)
        );
    }
}
