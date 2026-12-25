// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions.Specialized;
using Headless;
using Headless.Features;
using Headless.Features.Resources;
using Headless.Primitives;
using Headless.Testing.Tests;
using NSubstitute.ExceptionExtensions;

namespace Tests.Values;

public sealed class FeatureManagerExtensionsTests : TestBase
{
    private readonly IFeatureManager _featureManager = Substitute.For<IFeatureManager>();

    private static ErrorDescriptor _DescriptorOf(ExceptionAssertions<ConflictException> assertions)
    {
        return assertions.Which.Error.Should().BeOfType<ConflictError>().Which.Errors.Should().ContainSingle().Which;
    }

    private void _SetupValues(params (string Name, string? Value)[] values)
    {
        _featureManager
            .GetAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), AbortToken)
            .Returns(call =>
            {
                var name = call.ArgAt<string>(0);
                var value = values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.Ordinal)).Value;

                return new FeatureValue(name, value, Provider: null);
            });
        _featureManager
            .GetAllAsync(Arg.Any<IReadOnlyCollection<string>>(), AbortToken)
            .Returns(call =>
            {
                var names = call.ArgAt<IReadOnlyCollection<string>>(0);

                return names.ToDictionary(
                    name => name,
                    name => new FeatureValue(
                        name,
                        values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.Ordinal)).Value,
                        Provider: null
                    ),
                    StringComparer.Ordinal
                );
            });
    }

    #region IsEnabledAsync (multi-name)

    [Fact]
    public async Task should_resolve_a_multi_name_check_through_one_batched_read()
    {
        // given
        _SetupValues(("A", "true"), ("B", "false"));

        // when
        var result = await _featureManager.IsEnabledAsync(requiresAll: false, ["A", "B"], AbortToken);

        // then — one GetAllAsync carries both names; no per-name GetAsync ran
        result.Should().BeTrue();
        await _featureManager.Received(1).GetAllAsync(Arg.Any<IReadOnlyCollection<string>>(), AbortToken);
        await _featureManager
            .DidNotReceive()
            .GetAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_require_every_name_when_requires_all()
    {
        // given
        _SetupValues(("A", "true"), ("B", "false"));

        // when
        var all = await _featureManager.IsEnabledAsync(requiresAll: true, ["A", "B"], AbortToken);
        var any = await _featureManager.IsEnabledAsync(requiresAll: false, ["A", "B"], AbortToken);

        // then
        all.Should().BeFalse();
        any.Should().BeTrue();
    }

    [Fact]
    public async Task should_treat_a_value_less_feature_as_disabled()
    {
        // given — A has no value anywhere in the chain, so the batch carries it with a null value
        _SetupValues(("A", null));

        // when
        var all = await _featureManager.IsEnabledAsync(requiresAll: true, ["A"], AbortToken);
        var any = await _featureManager.IsEnabledAsync(requiresAll: false, ["A"], AbortToken);

        // then
        all.Should().BeFalse();
        any.Should().BeFalse();
    }

    [Fact]
    public async Task should_report_a_not_defined_feature_in_a_multi_name_check()
    {
        // given — the batch omits the name, which is what GetAllAsync does for an undefined feature, and the
        // manager's single-name read reports it as not defined
        _featureManager
            .GetAllAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns((Dictionary<string, FeatureValue>)[with(StringComparer.Ordinal)]);
        _featureManager
            .GetAsync("Missing", Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(Error.Conflict(FeatureErrors.Codes.FeatureNotDefined, "The feature 'Missing' is undefined."));

        // when
        var act = async () => await _featureManager.IsEnabledAsync(requiresAll: true, ["Missing"], AbortToken);

        // then — GetAsync reproduces the manager's not-defined error, as the per-name loop did
        await act.Should().ThrowAsync<ConflictException>();
        await _featureManager.Received(1).GetAsync("Missing", null, null, true, AbortToken);
    }

    [Fact]
    public async Task should_throw_when_a_stored_value_is_not_a_boolean()
    {
        // given
        _SetupValues(("A", "yes-please"));

        // when
        var act = async () => await _featureManager.IsEnabledAsync(requiresAll: true, ["A"], AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    #endregion IsEnabledAsync (multi-name)

    #region EnsureEnabledAsync (multi-name)

    [Fact]
    public async Task should_resolve_a_multi_name_ensure_through_one_batched_read()
    {
        // given
        _SetupValues(("A", "true"), ("B", "true"));

        // when
        var act = () => _featureManager.EnsureEnabledAsync(requiresAll: true, ["A", "B"], AbortToken);

        // then
        await act.Should().NotThrowAsync();
        await _featureManager.Received(1).GetAllAsync(Arg.Any<IReadOnlyCollection<string>>(), AbortToken);
        await _featureManager
            .DidNotReceive()
            .GetAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_throw_the_single_error_when_feature_is_disabled()
    {
        // given
        _SetupValues(("A", "false"));

        // when
        var act = () => _featureManager.EnsureEnabledAsync("A", AbortToken);

        // then
        var error = _DescriptorOf(await act.Should().ThrowAsync<ConflictException>());
        error.Code.Should().Be(FeatureErrors.Codes.FeatureCurrentlyNotAvailable);
        error.Params!.Should().ContainKey("Type").WhoseValue.Should().Be("Single");
        error.Params!.Should().ContainKey("FeatureNames").WhoseValue.Should().BeEquivalentTo(new[] { "A" });
    }

    [Fact]
    public async Task should_throw_the_and_error_when_any_required_feature_is_disabled()
    {
        // given
        _SetupValues(("A", "true"), ("B", "false"));

        // when
        var act = () => _featureManager.EnsureEnabledAsync(requiresAll: true, ["A", "B"], AbortToken);

        // then
        var error = _DescriptorOf(await act.Should().ThrowAsync<ConflictException>());
        error.Code.Should().Be("g:feature_currently_not_available");
        error.Params!.Should().ContainKey("Type").WhoseValue.Should().Be("And");
        error.Params!.Should().ContainKey("FeatureNames").WhoseValue.Should().BeEquivalentTo(new[] { "A", "B" });
    }

    [Fact]
    public async Task should_throw_the_or_error_when_no_feature_is_enabled()
    {
        // given
        _SetupValues(("A", "false"), ("B", "false"));

        // when
        var act = () => _featureManager.EnsureEnabledAsync(requiresAll: false, ["A", "B"], AbortToken);

        // then
        var error = _DescriptorOf(await act.Should().ThrowAsync<ConflictException>());
        error.Params!.Should().ContainKey("Type").WhoseValue.Should().Be("Or");
    }

    [Fact]
    public async Task should_return_without_throwing_when_any_feature_is_enabled()
    {
        // given
        _SetupValues(("A", "false"), ("B", "true"));

        // when
        var act = () => _featureManager.EnsureEnabledAsync(requiresAll: false, ["A", "B"], AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    #endregion EnsureEnabledAsync (multi-name)

    #region GrantAsync / RevokeAsync

    [Fact]
    public async Task should_grant_and_revoke_single_feature_with_cancellation_token()
    {
        // when
        await _featureManager.GrantAsync("Reports", FeatureValueProviderNames.Tenant, "t1", AbortToken);
        await _featureManager.RevokeAsync("Billing", FeatureValueProviderNames.Edition, "e1", AbortToken);

        // then
        await _featureManager
            .Received(1)
            .SetAsync("Reports", "true", FeatureValueProviderNames.Tenant, "t1", forceToSet: true, AbortToken);
        await _featureManager
            .Received(1)
            .SetAsync("Billing", "false", FeatureValueProviderNames.Edition, "e1", forceToSet: true, AbortToken);
    }

    [Fact]
    public async Task should_grant_and_revoke_batch_of_features_folding_duplicates()
    {
        // when
        await _featureManager.GrantAsync(["A", "B", "A"], FeatureValueProviderNames.Tenant, "t1", AbortToken);
        await _featureManager.RevokeAsync(["C", "D", "C"], FeatureValueProviderNames.Edition, "e1", AbortToken);

        // then
        await _featureManager
            .Received(1)
            .SetAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["A"] == "true" && d["B"] == "true"
                ),
                FeatureValueProviderNames.Tenant,
                "t1",
                forceToSet: true,
                AbortToken
            );
        await _featureManager
            .Received(1)
            .SetAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["C"] == "false" && d["D"] == "false"
                ),
                FeatureValueProviderNames.Edition,
                "e1",
                forceToSet: true,
                AbortToken
            );
    }

    [Fact]
    public async Task should_throw_when_batch_grant_or_revoke_names_or_element_is_null()
    {
        // when / then
        var nullGrant = () =>
            _featureManager.GrantAsync((IReadOnlyCollection<string>)null!, "Tenant", "t1", AbortToken);
        var nullGrantElement = () => _featureManager.GrantAsync(["A", null!], "Tenant", "t1", AbortToken);
        var nullRevoke = () =>
            _featureManager.RevokeAsync((IReadOnlyCollection<string>)null!, "Tenant", "t1", AbortToken);
        var nullRevokeElement = () => _featureManager.RevokeAsync(["A", null!], "Tenant", "t1", AbortToken);

        await nullGrant.Should().ThrowAsync<ArgumentNullException>();
        await nullGrantElement.Should().ThrowAsync<ArgumentNullException>();
        await nullRevoke.Should().ThrowAsync<ArgumentNullException>();
        await nullRevokeElement.Should().ThrowAsync<ArgumentNullException>();
    }

    #endregion GrantAsync / RevokeAsync

    #region Scoped batch extensions

    [Fact]
    public async Task should_delegate_tenant_batch_extensions()
    {
        // given
        string[] names = ["F1", "F2"];
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["F1"] = "1", ["F2"] = null };
        IReadOnlyList<FeatureValue> expected = [new("F1", "1")];
        _featureManager.GetAllAsync(names, FeatureValueProviderNames.Tenant, "t1", false, AbortToken).Returns(expected);

        // when
        var read = await _featureManager.GetAllForTenantAsync(names, "t1", fallback: false, AbortToken);
        await _featureManager.SetAllForTenantAsync(values, "t1", forceToSet: true, AbortToken);
        await _featureManager.GrantToTenantAsync(names, "t1", AbortToken);
        await _featureManager.RevokeFromTenantAsync(names, "t1", AbortToken);

        // then
        read.Should().BeSameAs(expected);
        await _featureManager
            .Received(1)
            .SetAsync(values, FeatureValueProviderNames.Tenant, "t1", forceToSet: true, AbortToken);
        await _featureManager
            .Received(1)
            .SetAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "true" && d["F2"] == "true"
                ),
                FeatureValueProviderNames.Tenant,
                "t1",
                forceToSet: true,
                AbortToken
            );
        await _featureManager
            .Received(1)
            .SetAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "false" && d["F2"] == "false"
                ),
                FeatureValueProviderNames.Tenant,
                "t1",
                forceToSet: true,
                AbortToken
            );
    }

    [Fact]
    public async Task should_delegate_edition_batch_extensions()
    {
        // given
        string[] names = ["F1", "F2"];
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["F1"] = "10" };
        IReadOnlyList<FeatureValue> expected = [new("F1", "10")];
        _featureManager
            .GetAllAsync(names, FeatureValueProviderNames.Edition, "ed-1", false, AbortToken)
            .Returns(expected);

        // when
        var read = await _featureManager.GetAllForEditionAsync(names, "ed-1", fallback: false, AbortToken);
        await _featureManager.SetAllForEditionAsync(values, "ed-1", forceToSet: true, AbortToken);
        await _featureManager.GrantToEditionAsync(names, "ed-1", AbortToken);
        await _featureManager.RevokeFromEditionAsync(names, "ed-1", AbortToken);

        // then
        read.Should().BeSameAs(expected);
        await _featureManager
            .Received(1)
            .SetAsync(values, FeatureValueProviderNames.Edition, "ed-1", forceToSet: true, AbortToken);
        await _featureManager
            .Received(1)
            .SetAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "true" && d["F2"] == "true"
                ),
                FeatureValueProviderNames.Edition,
                "ed-1",
                forceToSet: true,
                AbortToken
            );
        await _featureManager
            .Received(1)
            .SetAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "false" && d["F2"] == "false"
                ),
                FeatureValueProviderNames.Edition,
                "ed-1",
                forceToSet: true,
                AbortToken
            );
    }

    [Fact]
    public async Task should_delegate_default_value_named_batch_extension()
    {
        // given
        string[] names = ["F1", "F2"];
        IReadOnlyList<FeatureValue> expected = [new("F1", "true")];
        _featureManager
            .GetAllAsync(names, FeatureValueProviderNames.DefaultValue, null, false, AbortToken)
            .Returns(expected);

        // when
        var read = await _featureManager.GetAllDefaultAsync(names, fallback: false, AbortToken);

        // then
        read.Should().BeSameAs(expected);
        await _featureManager
            .Received(1)
            .GetAllAsync(names, FeatureValueProviderNames.DefaultValue, null, false, AbortToken);
    }

    #endregion Scoped batch extensions
}
