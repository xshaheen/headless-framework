// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Reflection.Emit;
using System.Security.Claims;
using Headless;
using Headless.Features;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Authorization;

public sealed class FeatureRequirementHandlerTests : TestBase
{
    private const string _Reports = "Reports";
    private const string _Exports = "Exports";

    private static readonly Feature<bool> _ReportsFeature = new(_Reports);
    private static readonly Feature<bool> _ExportsFeature = new(_Exports);

    [Fact]
    public async Task should_succeed_when_the_required_feature_is_enabled()
    {
        // given
        await using var provider = _CreateProvider(_Reports);
        var policy = new AuthorizationPolicyBuilder()
            .AddRequirements(new FeatureRequirement([_ReportsFeature], false))
            .Build();

        // when
        var result = await _AuthorizeAsync(provider, policy);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_fail_with_the_feature_unavailable_reason_when_the_feature_is_disabled()
    {
        // given
        await using var provider = _CreateProvider();
        var requirement = new FeatureRequirement([_ReportsFeature], requiresAll: false);
        var policy = new AuthorizationPolicyBuilder().AddRequirements(requirement).Build();

        // when
        var result = await _AuthorizeAsync(provider, policy);

        // then - the reason is caller-facing text, never the feature name
        result.Succeeded.Should().BeFalse();
        result.Failure!.FailCalled.Should().BeTrue();
        result
            .Failure.FailureReasons.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Be("This feature is currently unavailable.")
            .And.NotContain(_Reports);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task should_honor_requires_all(bool requiresAll, bool expected)
    {
        // given - one of the two features is on
        await using var provider = _CreateProvider(_Reports);
        var policy = new AuthorizationPolicyBuilder()
            .AddRequirements(new FeatureRequirement([_ReportsFeature, _ExportsFeature], requiresAll))
            .Build();

        // when
        var result = await _AuthorizeAsync(provider, policy);

        // then
        result.Succeeded.Should().Be(expected);
    }

    [Fact]
    public async Task should_satisfy_every_feature_requirement_when_the_policy_disables_the_feature_check()
    {
        // given - the marker comes after the requirements it switches off, as a method-level opt-out does
        await using var provider = _CreateProvider();
        var policy = new AuthorizationPolicyBuilder()
            .AddRequirements([.. new RequiresFeatureAttribute(_Reports).GetRequirements()])
            .AddRequirements([.. new DisableFeatureCheckAttribute().GetRequirements()])
            .Build();

        // when
        var result = await _AuthorizeAsync(provider, policy);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_read_every_feature_of_a_combined_policy_once()
    {
        // given - a group-level and an endpoint-level requirement combined into one policy
        await using var provider = _CreateProvider(_Reports);
        var featureManager = provider.GetRequiredService<IFeatureManager>();
        var policy = new AuthorizationPolicyBuilder()
            .AddRequirements(new FeatureRequirement([_ReportsFeature], requiresAll: false))
            .AddRequirements(new FeatureRequirement([_ReportsFeature, _ExportsFeature], requiresAll: true))
            .Build();

        // when
        var result = await _AuthorizeAsync(provider, policy);

        // then - only the second requirement fails its rule, so the evaluation carries one reason
        result.Succeeded.Should().BeFalse();
        result.Failure!.FailCalled.Should().BeTrue();
        result.Failure.FailureReasons.Should().ContainSingle();
        await featureManager
            .Received(1)
            .GetAllAsync(
                Arg.Is<IReadOnlyCollection<Feature>>(keys =>
                    keys.Select(key => key.Name)
                        .ToHashSet(StringComparer.Ordinal)
                        .SetEquals(new[] { _Reports, _Exports })
                ),
                Arg.Any<CancellationToken>()
            );
        await featureManager.DidNotReceiveWithAnyArgs().GetValueAsync(default!, default, default, default, AbortToken);
    }

    [Fact]
    public async Task should_read_no_feature_when_the_policy_disables_the_feature_check()
    {
        // given
        await using var provider = _CreateProvider();
        var featureManager = provider.GetRequiredService<IFeatureManager>();
        var policy = new AuthorizationPolicyBuilder()
            .AddRequirements([.. new RequiresFeatureAttribute(_Reports).GetRequirements()])
            .AddRequirements([.. new DisableFeatureCheckAttribute().GetRequirements()])
            .Build();

        // when
        await _AuthorizeAsync(provider, policy);

        // then
        await featureManager.DidNotReceiveWithAnyArgs().GetAllAsync(default!, AbortToken);
    }

    [Fact]
    public void should_declare_no_requirement_for_an_attribute_without_features()
    {
        // when
        var requirements = new RequiresFeatureAttribute().GetRequirements();

        // then - matches EnsureEnabledAsync, which treats an empty list as satisfied
        requirements.Should().BeEmpty();
    }

    [Fact]
    public void should_declare_the_attribute_features_and_mode_as_the_requirement()
    {
        // when
        var requirement = new RequiresFeatureAttribute(_Reports, _Exports) { IsAnd = true }
            .GetRequirements()
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<FeatureRequirement>()
            .Subject;

        // then
        requirement.Features.Select(feature => feature.Name).Should().Equal(_Reports, _Exports);
        requirement.RequiresAll.Should().BeTrue();
    }

    [Fact]
    public void should_reject_a_requirement_without_features()
    {
        // when
        var act = static () => new FeatureRequirement([], requiresAll: false);

        // then
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_null_feature_in_requirement()
    {
        // when
        var act = static () => new FeatureRequirement([_ReportsFeature, null!], requiresAll: false);

        // then
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task should_keep_checking_the_attribute_outside_http()
    {
        // given
        await using var provider = _CreateProvider();
        var checker = provider.GetRequiredService<IMethodInvocationFeatureCheckerService>();
        var method = typeof(GatedService).GetMethod(
            nameof(GatedService.Run),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null
        )!;

        // when
        var act = () => checker.CheckAsync(new MethodInvocationFeatureCheckerContext(method), AbortToken);

        // then
        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task should_reject_null_context_or_method_in_method_invocation_checker()
    {
        // given
        await using var provider = _CreateProvider();
        var checker = provider.GetRequiredService<IMethodInvocationFeatureCheckerService>();

        // when / then
        var nullContext = () => checker.CheckAsync(null!, AbortToken);
        var nullMethod = () => checker.CheckAsync(new MethodInvocationFeatureCheckerContext(null!), AbortToken);

        await nullContext.Should().ThrowAsync<ArgumentNullException>();
        await nullMethod.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_check_dynamic_method_without_declaring_type()
    {
        // given
        await using var provider = _CreateProvider();
        var checker = provider.GetRequiredService<IMethodInvocationFeatureCheckerService>();
        var dynamicMethod = new DynamicMethod("DynamicOp", typeof(void), Type.EmptyTypes);

        // when
        var act = () => checker.CheckAsync(new MethodInvocationFeatureCheckerContext(dynamicMethod), AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_prefer_declared_method_attribute_over_inherited_attribute()
    {
        // given — Reports is disabled, Exports is disabled
        await using var provider = _CreateProvider();
        var checker = provider.GetRequiredService<IMethodInvocationFeatureCheckerService>();

        var requiresOverInheritedDisable = typeof(DerivedRequiringService).GetMethod(
            nameof(DerivedRequiringService.Run)
        )!;
        var disableOverInheritedRequires = typeof(DerivedDisablingService).GetMethod(
            nameof(DerivedDisablingService.Run)
        )!;
        var inheritedDisable = typeof(DerivedKeepingDisableService).GetMethod(
            nameof(DerivedKeepingDisableService.Run)
        )!;

        // when / then
        var actRequire = () =>
            checker.CheckAsync(new MethodInvocationFeatureCheckerContext(requiresOverInheritedDisable), AbortToken);
        var actDisable = () =>
            checker.CheckAsync(new MethodInvocationFeatureCheckerContext(disableOverInheritedRequires), AbortToken);
        var actKeepDisable = () =>
            checker.CheckAsync(new MethodInvocationFeatureCheckerContext(inheritedDisable), AbortToken);

        await actRequire.Should().ThrowAsync<ConflictException>();
        await actDisable.Should().NotThrowAsync();
        await actKeepDisable.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_not_leak_base_requirement_across_intermediate_disable_override()
    {
        // given — Reports is enabled, Exports is disabled
        await using var provider = _CreateProvider(_Reports);
        var checker = provider.GetRequiredService<IMethodInvocationFeatureCheckerService>();
        var leafMethod = typeof(LeafRequiringService).GetMethod(nameof(LeafRequiringService.Run))!;

        // when
        var act = () => checker.CheckAsync(new MethodInvocationFeatureCheckerContext(leafMethod), AbortToken);

        // then — MidBase's [DisableFeatureCheck] shields Leaf from GrandBase's [RequiresFeature(Exports)]
        await act.Should().NotThrowAsync();
    }

    private static ServiceProvider _CreateProvider(params string[] enabledFeatures)
    {
        var featureManager = Substitute.For<IFeatureManager>();
        featureManager
            .GetValueAsync(
                Arg.Any<Feature>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var name = call.ArgAt<Feature>(0).Name;
                var value = enabledFeatures.Contains(name, StringComparer.Ordinal) ? "true" : "false";

                return new FeatureValue(name, value, Provider: null);
            });
        featureManager
            .GetAllAsync(Arg.Any<IReadOnlyCollection<Feature>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var names = call.ArgAt<IReadOnlyCollection<Feature>>(0).Select(key => key.Name);

                return names.ToDictionary(
                    name => name,
                    name => new FeatureValue(
                        name,
                        enabledFeatures.Contains(name, StringComparer.Ordinal) ? "true" : "false",
                        Provider: null
                    ),
                    StringComparer.Ordinal
                );
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton(featureManager);
        services.AddTransient<IAuthorizationHandler, FeatureRequirementHandler>();
        services.AddSingleton<IMethodInvocationFeatureCheckerService, MethodInvocationFeatureCheckerService>();

        return services.BuildServiceProvider();
    }

    private static Task<AuthorizationResult> _AuthorizeAsync(IServiceProvider provider, AuthorizationPolicy policy)
    {
        return provider
            .GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity()), resource: null, policy);
    }

    [RequiresFeature(_Reports)]
    private sealed class GatedService
    {
        public void Run() { }
    }

    private class DisabledBaseService
    {
        [DisableFeatureCheck]
        public virtual void Run() { }
    }

    private sealed class DerivedRequiringService : DisabledBaseService
    {
        [RequiresFeature(_Reports)]
        public override void Run() { }
    }

    private sealed class DerivedKeepingDisableService : DisabledBaseService
    {
        public override void Run() { }
    }

    private class RequiringBaseService
    {
        [RequiresFeature(_Exports)]
        public virtual void Run() { }
    }

    private class MidDisablingService : RequiringBaseService
    {
        [DisableFeatureCheck]
        public override void Run() { }
    }

    private sealed class DerivedDisablingService : RequiringBaseService
    {
        [DisableFeatureCheck]
        public override void Run() { }
    }

    private sealed class LeafRequiringService : MidDisablingService
    {
        [RequiresFeature(_Reports)]
        public override void Run() { }
    }
}
