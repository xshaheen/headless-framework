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
    private static readonly Feature<bool> _A = new("A");
    private static readonly Feature<bool> _B = new("B");
    private static readonly Feature<bool> _F1 = new("F1");
    private static readonly Feature<bool> _F2 = new("F2");
    private static readonly Feature<bool> _Missing = new("Missing");
    private static readonly Feature<int> _Seats = new("Seats");
    private static readonly Feature<string?> _Plan = new("Plan");

    private readonly IFeatureManager _featureManager = Substitute.For<IFeatureManager>();

    private static Error _DescriptorOf(ExceptionAssertions<ConflictException> assertions)
    {
        return assertions.Which.Error.Should().BeOfType<ConflictError>().Which;
    }

    private void _SetupValues(params (string Name, string? Value)[] values)
    {
        _featureManager
            .GetValueAsync(Arg.Any<Feature>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), AbortToken)
            .Returns(call =>
            {
                var name = call.ArgAt<Feature>(0).Name;
                var value = values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.Ordinal)).Value;

                return new FeatureValue(name, value, Provider: null);
            });
        _featureManager
            .GetAllAsync(Arg.Any<IReadOnlyCollection<Feature>>(), AbortToken)
            .Returns(call =>
            {
                var names = call.ArgAt<IReadOnlyCollection<Feature>>(0).Select(feature => feature.Name);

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
        var result = await _featureManager.IsEnabledAsync(requiresAll: false, [_A, _B], AbortToken);

        // then — one GetAllAsync carries both names; no per-name GetValueAsync ran
        result.Should().BeTrue();
        await _featureManager.Received(1).GetAllAsync(Arg.Any<IReadOnlyCollection<Feature>>(), AbortToken);
        await _featureManager
            .DidNotReceive()
            .GetValueAsync(
                Arg.Any<Feature>(),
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
        var all = await _featureManager.IsEnabledAsync(requiresAll: true, [_A, _B], AbortToken);
        var any = await _featureManager.IsEnabledAsync(requiresAll: false, [_A, _B], AbortToken);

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
        var all = await _featureManager.IsEnabledAsync(requiresAll: true, [_A], AbortToken);
        var any = await _featureManager.IsEnabledAsync(requiresAll: false, [_A], AbortToken);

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
            .GetAllAsync(Arg.Any<IReadOnlyCollection<Feature>>(), Arg.Any<CancellationToken>())
            .Returns((Dictionary<string, FeatureValue>)[with(StringComparer.Ordinal)]);
        _featureManager
            .GetValueAsync(
                _Missing,
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(Error.Conflict(FeatureErrors.Codes.FeatureNotDefined, "The feature 'Missing' is undefined."));

        // when
        var act = async () => await _featureManager.IsEnabledAsync(requiresAll: true, [_Missing], AbortToken);

        // then — GetValueAsync reproduces the manager's not-defined error, as the per-name loop did
        await act.Should().ThrowAsync<ConflictException>();
        await _featureManager.Received(1).GetValueAsync(_Missing, null, null, true, AbortToken);
    }

    [Fact]
    public async Task should_throw_when_a_stored_value_is_not_a_boolean()
    {
        // given
        _SetupValues(("A", "yes-please"));

        // when
        var act = async () => await _featureManager.IsEnabledAsync(requiresAll: true, [_A], AbortToken);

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
        var act = () => _featureManager.EnsureEnabledAsync(requiresAll: true, [_A, _B], AbortToken);

        // then
        await act.Should().NotThrowAsync();
        await _featureManager.Received(1).GetAllAsync(Arg.Any<IReadOnlyCollection<Feature>>(), AbortToken);
        await _featureManager
            .DidNotReceive()
            .GetValueAsync(
                Arg.Any<Feature>(),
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
        var act = () => _featureManager.EnsureEnabledAsync(_A, AbortToken);

        // then
        var error = _DescriptorOf(await act.Should().ThrowAsync<ConflictException>());
        error.Code.Should().Be(FeatureErrors.Codes.FeatureCurrentlyNotAvailable);
        error.Params!.Should().ContainKey("type").WhoseValue.Should().Be("Single");
        error.Params!.Should().ContainKey("featureNames").WhoseValue.Should().BeEquivalentTo(new[] { "A" });
    }

    [Fact]
    public async Task should_throw_the_and_error_when_any_required_feature_is_disabled()
    {
        // given
        _SetupValues(("A", "true"), ("B", "false"));

        // when
        var act = () => _featureManager.EnsureEnabledAsync(requiresAll: true, [_A, _B], AbortToken);

        // then
        var error = _DescriptorOf(await act.Should().ThrowAsync<ConflictException>());
        error.Code.Should().Be("g:feature_currently_not_available");
        error.Params!.Should().ContainKey("type").WhoseValue.Should().Be("And");
        error.Params!.Should().ContainKey("featureNames").WhoseValue.Should().BeEquivalentTo(new[] { "A", "B" });
    }

    [Fact]
    public async Task should_throw_the_or_error_when_no_feature_is_enabled()
    {
        // given
        _SetupValues(("A", "false"), ("B", "false"));

        // when
        var act = () => _featureManager.EnsureEnabledAsync(requiresAll: false, [_A, _B], AbortToken);

        // then
        var error = _DescriptorOf(await act.Should().ThrowAsync<ConflictException>());
        error.Params!.Should().ContainKey("type").WhoseValue.Should().Be("Or");
    }

    [Fact]
    public async Task should_return_without_throwing_when_any_feature_is_enabled()
    {
        // given
        _SetupValues(("A", "false"), ("B", "true"));

        // when
        var act = () => _featureManager.EnsureEnabledAsync(requiresAll: false, [_A, _B], AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    #endregion EnsureEnabledAsync (multi-name)

    #region Typed values

    [Theory]
    [InlineData("TRUE", true)]
    [InlineData("False", false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData(null, false)]
    public async Task should_read_a_boolean_in_any_letter_case_and_a_blank_as_disabled(string? stored, bool expected)
    {
        // given
        _SetupValues(("A", stored));

        // when
        var single = await _featureManager.IsEnabledAsync(_A, AbortToken);
        var batch = await _featureManager.IsEnabledAsync(requiresAll: true, [_A], AbortToken);

        // then
        single.Should().Be(expected);
        batch.Should().Be(expected);
    }

    [Fact]
    public async Task should_read_a_string_raw_and_every_other_type_from_json()
    {
        // given
        _SetupValues(("Seats", "25"), ("Plan", "\"gold\""));

        // when
        var seats = await _featureManager.GetAsync(_Seats, AbortToken);
        var plan = await _featureManager.GetForTenantAsync(_Plan, "t1", AbortToken);

        // then
        seats.Should().Be(25);
        plan.Should().Be("\"gold\"");
    }

    [Fact]
    public async Task should_refuse_a_missing_owner_id_instead_of_using_the_current_one()
    {
        // given
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "1" };

        // when
        Func<Task>[] acts =
        [
            async () => await _featureManager.GetAllForTenantAsync(null!, cancellationToken: AbortToken),
            async () => await _featureManager.GetAllForTenantAsync([_A], null!, cancellationToken: AbortToken),
            async () => await _featureManager.SetAllForTenantAndCommitAsync(values, null!, AbortToken),
            async () => await _featureManager.DeleteForTenantAndCommitAsync(null!, AbortToken),
            async () => await _featureManager.GrantToTenantAndCommitAsync(_A, null!, AbortToken),
            async () => await _featureManager.GrantToTenantAndCommitAsync([_A], null!, AbortToken),
            async () => await _featureManager.RevokeFromTenantAndCommitAsync(_A, null!, AbortToken),
            async () => await _featureManager.RevokeFromTenantAndCommitAsync([_A], null!, AbortToken),
            async () => await _featureManager.GetAllForEditionAsync(null!, cancellationToken: AbortToken),
            async () => await _featureManager.GetAllForEditionAsync([_A], null!, cancellationToken: AbortToken),
            async () => await _featureManager.SetAllForEditionAndCommitAsync(values, null!, AbortToken),
            async () => await _featureManager.DeleteForEditionAndCommitAsync(null!, AbortToken),
            async () => await _featureManager.GrantToEditionAndCommitAsync(_A, null!, AbortToken),
            async () => await _featureManager.GrantToEditionAndCommitAsync([_A], null!, AbortToken),
            async () => await _featureManager.RevokeFromEditionAndCommitAsync(_A, null!, AbortToken),
            async () => await _featureManager.RevokeFromEditionAndCommitAsync([_A], null!, AbortToken),
        ];

        // then
        foreach (var act in acts)
        {
            await act.Should().ThrowAsync<ArgumentNullException>();
        }
    }

    [Fact]
    public async Task should_refuse_a_missing_value_and_one_of_another_type()
    {
        // given
        _SetupValues(("Seats", null), ("A", "many"));

        // when
        var readMissing = async () => await _featureManager.GetAsync(_Seats, AbortToken);
        var readInvalid = async () => await _featureManager.GetAsync(_A, AbortToken);

        // then
        await readMissing
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                "The feature 'Seats' has no stored value and no default it may use. Define it with a default value, and list 'DefaultValue' when the definition limits its providers."
            );
        await readInvalid
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("The stored value of the feature 'A' is not a valid Boolean.");
    }

    [Fact]
    public async Task should_write_a_string_raw_and_every_other_type_as_json_and_remove_with_null()
    {
        // when
        await _featureManager.SetForTenantAndCommitAsync(_Plan, "gold", "t1", AbortToken);
        await _featureManager.SetForEditionAndCommitAsync(_Seats, 25, "e1", AbortToken);
        await _featureManager.UnsetForTenantAndCommitAsync(_Seats, "t1", AbortToken);

        // then
        await receivedAsync("Plan", "gold", FeatureValueProviderNames.Tenant, "t1");
        await receivedAsync("Seats", "25", FeatureValueProviderNames.Edition, "e1");
        await receivedAsync("Seats", text: null, FeatureValueProviderNames.Tenant, "t1");

        Task receivedAsync(string name, string? text, string providerName, string providerKey) =>
            _featureManager
                .Received(1)
                .SetAndCommitAsync(
                    Arg.Is<IReadOnlyDictionary<string, string?>>(d => d.Count == 1 && d[name] == text),
                    providerName,
                    providerKey,
                    AbortToken
                );
    }

    #endregion Typed values

    #region GrantAsync / RevokeAsync

    [Fact]
    public async Task should_grant_and_revoke_single_feature_with_cancellation_token()
    {
        // when
        await _featureManager.GrantToTenantAndCommitAsync(_A, "t1", AbortToken);
        await _featureManager.RevokeFromEditionAndCommitAsync(_B, "e1", AbortToken);

        // then
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d => d.Count == 1 && d["A"] == "true"),
                FeatureValueProviderNames.Tenant,
                "t1",
                AbortToken
            );
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d => d.Count == 1 && d["B"] == "false"),
                FeatureValueProviderNames.Edition,
                "e1",
                AbortToken
            );
    }

    [Fact]
    public async Task should_grant_and_revoke_batch_of_features_folding_duplicates()
    {
        // when
        await _featureManager.GrantToTenantAndCommitAsync([_A, _B, _A], "t1", AbortToken);
        await _featureManager.RevokeFromEditionAndCommitAsync([_F1, _F2, _F1], "e1", AbortToken);

        // then
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["A"] == "true" && d["B"] == "true"
                ),
                FeatureValueProviderNames.Tenant,
                "t1",
                cancellationToken: AbortToken
            );
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "false" && d["F2"] == "false"
                ),
                FeatureValueProviderNames.Edition,
                "e1",
                cancellationToken: AbortToken
            );
    }

    [Fact]
    public async Task should_throw_when_batch_grant_or_revoke_names_or_element_is_null()
    {
        // when / then
        var nullGrant = () =>
            _featureManager.GrantToTenantAndCommitAsync((IReadOnlyCollection<Feature<bool>>)null!, "t1", AbortToken);
        var nullGrantElement = () => _featureManager.GrantToTenantAndCommitAsync([_A, null!], "t1", AbortToken);
        var nullRevoke = () =>
            _featureManager.RevokeFromTenantAndCommitAsync((IReadOnlyCollection<Feature<bool>>)null!, "t1", AbortToken);
        var nullRevokeElement = () => _featureManager.RevokeFromTenantAndCommitAsync([_A, null!], "t1", AbortToken);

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
        Feature<bool>[] features = [_F1, _F2];
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["F1"] = "1", ["F2"] = null };
        IReadOnlyList<FeatureValue> expected = [new("F1", "1")];
        _featureManager
            .GetAllAsync(features, FeatureValueProviderNames.Tenant, "t1", false, AbortToken)
            .Returns(expected);

        // when
        var read = await _featureManager.GetAllForTenantAsync(features, "t1", fallback: false, AbortToken);
        await _featureManager.SetAllForTenantAndCommitAsync(values, "t1", cancellationToken: AbortToken);
        await _featureManager.GrantToTenantAndCommitAsync(features, "t1", AbortToken);
        await _featureManager.RevokeFromTenantAndCommitAsync(features, "t1", AbortToken);

        // then
        read.Should().BeSameAs(expected);
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(values, FeatureValueProviderNames.Tenant, "t1", cancellationToken: AbortToken);
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "true" && d["F2"] == "true"
                ),
                FeatureValueProviderNames.Tenant,
                "t1",
                cancellationToken: AbortToken
            );
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "false" && d["F2"] == "false"
                ),
                FeatureValueProviderNames.Tenant,
                "t1",
                cancellationToken: AbortToken
            );
    }

    [Fact]
    public async Task should_delegate_edition_batch_extensions()
    {
        // given
        Feature<bool>[] features = [_F1, _F2];
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["F1"] = "10" };
        IReadOnlyList<FeatureValue> expected = [new("F1", "10")];
        _featureManager
            .GetAllAsync(features, FeatureValueProviderNames.Edition, "ed-1", false, AbortToken)
            .Returns(expected);

        // when
        var read = await _featureManager.GetAllForEditionAsync(features, "ed-1", fallback: false, AbortToken);
        await _featureManager.SetAllForEditionAndCommitAsync(values, "ed-1", cancellationToken: AbortToken);
        await _featureManager.GrantToEditionAndCommitAsync(features, "ed-1", AbortToken);
        await _featureManager.RevokeFromEditionAndCommitAsync(features, "ed-1", AbortToken);

        // then
        read.Should().BeSameAs(expected);
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(values, FeatureValueProviderNames.Edition, "ed-1", cancellationToken: AbortToken);
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "true" && d["F2"] == "true"
                ),
                FeatureValueProviderNames.Edition,
                "ed-1",
                cancellationToken: AbortToken
            );
        await _featureManager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(static d =>
                    d.Count == 2 && d["F1"] == "false" && d["F2"] == "false"
                ),
                FeatureValueProviderNames.Edition,
                "ed-1",
                cancellationToken: AbortToken
            );
    }

    [Fact]
    public void should_expose_trailing_optional_cancellation_token_on_every_scoped_async_extension()
    {
        // given
        Type[] extensionTypes = [typeof(EditionFeatureManagerExtensions), typeof(TenantFeatureManagerExtensions)];

        // when
        var missingTokenMethods = extensionTypes
            .SelectMany(t =>
                t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                    .Where(m =>
                    {
                        if (!typeof(Task).IsAssignableFrom(m.ReturnType))
                        {
                            return false;
                        }

                        var parameters = m.GetParameters();
                        return parameters.Length == 0
                            || parameters[^1].ParameterType != typeof(CancellationToken)
                            || !parameters[^1].HasDefaultValue;
                    })
                    .Select(m => $"{t.Name}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.Name))})")
            )
            .ToList();

        // then
        missingTokenMethods.Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_null_explicit_scope_keys_without_calling_manager()
    {
        // given
        Feature<bool>[] keys = [_F1];
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["F1"] = "true" };

        (Func<Task> Call, string ParamName)[] cases =
        [
            (
                async () => _ = await _featureManager.GetForTenantAsync(_F1, null!, cancellationToken: AbortToken),
                "tenantId"
            ),
            (
                async () =>
                    _ = await _featureManager.GetAllForTenantAsync((string)null!, cancellationToken: AbortToken),
                "tenantId"
            ),
            (
                async () => _ = await _featureManager.GetAllForTenantAsync(keys, null!, cancellationToken: AbortToken),
                "tenantId"
            ),
            (() => _featureManager.SetForTenantAndCommitAsync(_F1, true, null!, AbortToken), "tenantId"),
            (() => _featureManager.UnsetForTenantAndCommitAsync(_F1, null!, AbortToken), "tenantId"),
            (() => _featureManager.SetAllForTenantAndCommitAsync(values, null!, AbortToken), "tenantId"),
            (() => _featureManager.DeleteForTenantAndCommitAsync(null!, AbortToken), "tenantId"),
            (() => _featureManager.GrantToTenantAndCommitAsync(_F1, null!, AbortToken), "tenantId"),
            (() => _featureManager.GrantToTenantAndCommitAsync(keys, null!, AbortToken), "tenantId"),
            (() => _featureManager.RevokeFromTenantAndCommitAsync(_F1, null!, AbortToken), "tenantId"),
            (() => _featureManager.RevokeFromTenantAndCommitAsync(keys, null!, AbortToken), "tenantId"),
            (
                async () => _ = await _featureManager.GetForEditionAsync(_F1, null!, cancellationToken: AbortToken),
                "editionId"
            ),
            (
                async () =>
                    _ = await _featureManager.GetAllForEditionAsync((string)null!, cancellationToken: AbortToken),
                "editionId"
            ),
            (
                async () => _ = await _featureManager.GetAllForEditionAsync(keys, null!, cancellationToken: AbortToken),
                "editionId"
            ),
            (() => _featureManager.DeleteForEditionAndCommitAsync(null!, AbortToken), "editionId"),
            (() => _featureManager.SetForEditionAndCommitAsync(_F1, true, null!, AbortToken), "editionId"),
            (() => _featureManager.UnsetForEditionAndCommitAsync(_F1, null!, AbortToken), "editionId"),
            (() => _featureManager.SetAllForEditionAndCommitAsync(values, null!, AbortToken), "editionId"),
            (() => _featureManager.GrantToEditionAndCommitAsync(_F1, null!, AbortToken), "editionId"),
            (() => _featureManager.GrantToEditionAndCommitAsync(keys, null!, AbortToken), "editionId"),
            (() => _featureManager.RevokeFromEditionAndCommitAsync(_F1, null!, AbortToken), "editionId"),
            (() => _featureManager.RevokeFromEditionAndCommitAsync(keys, null!, AbortToken), "editionId"),
        ];

        // when / then
        foreach (var (call, paramName) in cases)
        {
            await call.Should().ThrowAsync<ArgumentNullException>().WithParameterName(paramName);
        }

        _featureManager.ReceivedCalls().Should().BeEmpty();
    }
    #endregion Scoped batch extensions
}
