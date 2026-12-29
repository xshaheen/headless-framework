// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Tests.MultiTenancy;

/// <summary>
/// Tests covering <see cref="SetupMessagingTenancy"/> messaging tenancy registration through the root
/// <c>AddHeadlessTenancy</c> surface — startup-time validation that fails fast when only the
/// framework's fallback <see cref="NullCurrentTenant"/> is registered.
/// </summary>
public sealed class SetupMessagingTenancyTests : TestBase
{
    [Fact]
    public void should_register_tenant_propagation_middleware_from_headless_tenancy_root()
    {
        // given
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );

        // when
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));

        // then
        builder
            .Services.Where(descriptor =>
                descriptor.ServiceType == typeof(IConsumeMiddleware<ConsumeContext>)
                && descriptor.ImplementationType == typeof(TenantPropagationConsumeMiddleware)
            )
            .Should()
            .ContainSingle()
            .Subject.Lifetime.Should()
            .Be(ServiceLifetime.Scoped);
        builder
            .Services.Where(descriptor =>
                descriptor.ServiceType == typeof(IPublishMiddleware<PublishContext>)
                && descriptor.ImplementationType == typeof(TenantPropagationPublishMiddleware)
            )
            .Should()
            .ContainSingle()
            .Subject.Lifetime.Should()
            .Be(ServiceLifetime.Scoped);

        var manifest = builder.Services.GetOrAddTenantPostureManifest();
        var seam = manifest.GetSeam("Messaging");
        seam.Should().NotBeNull();
        seam!.Status.Should().Be(TenantPostureStatus.Propagating);
        seam.Capabilities.Should().BeEquivalentTo("propagate-tenant");
    }

    [Fact]
    public void should_register_tenant_propagation_middleware_on_both_lanes()
    {
        // given
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );

        // when
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));

        // then: one descriptor per lane for each middleware, all at the framework priority
        var registry = MessagingBuilder.GetOrAddMiddlewareDescriptorRegistry(builder.Services);
        var consume = registry
            .Descriptors.Where(x => x.MiddlewareType == typeof(TenantPropagationConsumeMiddleware))
            .ToList();
        var publish = registry
            .Descriptors.Where(x => x.MiddlewareType == typeof(TenantPropagationPublishMiddleware))
            .ToList();

        consume.Select(x => x.Lane).Should().BeEquivalentTo([MessageLane.Bus, MessageLane.Queue]);
        consume.Should().OnlyContain(x => x.Priority == TenantPropagationConsumeMiddleware.Priority);
        publish.Select(x => x.Lane).Should().BeEquivalentTo([MessageLane.Bus, MessageLane.Queue]);
        publish.Should().OnlyContain(x => x.Priority == TenantPropagationPublishMiddleware.Priority);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_enable_strict_publish_from_headless_tenancy_root_regardless_of_messaging_setup_order(
        bool addMessagingBeforeTenancy
    )
    {
        // given
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging();
        builder.Services.AddSingleton(Substitute.For<ICurrentTenant>());

        // when
        if (addMessagingBeforeTenancy)
        {
            builder.Services.AddHeadlessMessaging(_ => { });
            builder.AddHeadlessTenancy(tenancy =>
                tenancy.Messaging(messaging => messaging.PropagateTenant().RequireTenantOnPublish())
            );
        }
        else
        {
            builder.AddHeadlessTenancy(tenancy =>
                tenancy.Messaging(messaging => messaging.PropagateTenant().RequireTenantOnPublish())
            );
            builder.Services.AddHeadlessMessaging(_ => { });
        }

        using var provider = builder.Services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<MessagingOptions>>().Value;

        // then
        options.TenantContextRequired.Should().BeTrue();

        var manifest = builder.Services.GetOrAddTenantPostureManifest();
        var seam = manifest.GetSeam("Messaging");
        seam.Should().NotBeNull();
        seam!.Status.Should().Be(TenantPostureStatus.Enforcing);
        seam.Capabilities.Should().BeEquivalentTo("propagate-tenant", "require-tenant-on-publish");
    }

    [Fact]
    public void should_not_duplicate_tenant_propagation_middleware_when_root_called_twice()
    {
        // given
        var rootBuilder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );

        // when — repeated root configuration must not double-register either middleware type.
        rootBuilder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        rootBuilder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));

        // then
        rootBuilder
            .Services.Where(descriptor =>
                descriptor.ServiceType == typeof(IConsumeMiddleware<ConsumeContext>)
                && descriptor.ImplementationType == typeof(TenantPropagationConsumeMiddleware)
            )
            .Should()
            .ContainSingle();
        rootBuilder
            .Services.Where(descriptor =>
                descriptor.ServiceType == typeof(IPublishMiddleware<PublishContext>)
                && descriptor.ImplementationType == typeof(TenantPropagationPublishMiddleware)
            )
            .Should()
            .ContainSingle();
        rootBuilder
            .Services.Where(descriptor =>
                descriptor.ServiceType == typeof(IHeadlessTenancyValidator)
                && string.Equals(
                    descriptor.ImplementationType?.Name,
                    "TenantPropagationStartupValidator",
                    StringComparison.Ordinal
                )
            )
            .Should()
            .ContainSingle();
    }

    [Fact]
    public async Task should_emit_propagation_error_diagnostic_when_no_other_tenant_seam_or_override_is_registered()
    {
        // given — only Messaging propagation is wired: no HTTP / EF / Mediator seam contributes,
        // and the consumer did not supply an ICurrentTenant override. The default CurrentTenant
        // is registered (AsyncLocal-backed) but no one populates the accessor.
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging();
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));

        await using var provider = builder.Services.BuildServiceProvider();
        provider.GetRequiredService<ICurrentTenant>().Should().BeOfType<CurrentTenant>();
        var validator = provider
            .GetServices<IHeadlessTenancyValidator>()
            .Single(v =>
                string.Equals(v.GetType().Name, "TenantPropagationStartupValidator", StringComparison.Ordinal)
            );
        var manifest = provider.GetRequiredService<TenantPostureManifest>();
        var context = new HeadlessTenancyValidationContext(provider, manifest);

        // when
        var diagnostics = validator.Validate(context).ToArray();

        // then
        diagnostics.Should().ContainSingle();
        diagnostics[0].Severity.Should().Be(HeadlessTenancyDiagnosticSeverity.Error);
        diagnostics[0].Code.Should().Be("HEADLESS_TENANCY_MESSAGING_PROPAGATION_NULL_CURRENT_TENANT");
        diagnostics[0].Seam.Should().Be(HeadlessMessagingTenancyBuilder.Seam);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task should_emit_no_propagation_diagnostic_when_consumer_supplied_i_current_tenant_is_registered()
    {
        // given — a consumer-supplied (non-CurrentTenant, non-NullCurrentTenant) ICurrentTenant
        // is registered before tenancy root configures messaging propagation. The validator should
        // recognize the override as a real tenant source and emit no diagnostic.
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging();
        builder.Services.AddSingleton(Substitute.For<ICurrentTenant>());
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));

        await using var provider = builder.Services.BuildServiceProvider();
        var validator = provider
            .GetServices<IHeadlessTenancyValidator>()
            .Single(v =>
                string.Equals(v.GetType().Name, "TenantPropagationStartupValidator", StringComparison.Ordinal)
            );
        var manifest = provider.GetRequiredService<TenantPostureManifest>();
        var context = new HeadlessTenancyValidationContext(provider, manifest);

        // when
        var diagnostics = validator.Validate(context).ToArray();

        // then
        diagnostics.Should().BeEmpty();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task should_emit_propagation_error_when_only_consumer_seams_are_recorded()
    {
        // given — consumer seams (EntityFramework, Jobs, Blobs, Authorization, Tus) and Http without claim resolution
        // do not populate ICurrentTenant; propagation would still be a silent no-op.
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging();
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        var manifest = builder.Services.GetOrAddTenantPostureManifest();
        manifest.RecordSeam("EntityFramework", TenantPostureStatus.Enforcing, "guard-tenant-writes");
        manifest.RecordSeam("Jobs", TenantPostureStatus.Propagating, "propagate-tenant");
        manifest.RecordSeam("Blobs", TenantPostureStatus.Enforcing, "isolate-blobs");
        manifest.RecordSeam("Http", TenantPostureStatus.Enforcing, "require-tenant");

        await using var provider = builder.Services.BuildServiceProvider();
        var validator = provider
            .GetServices<IHeadlessTenancyValidator>()
            .Single(v =>
                string.Equals(v.GetType().Name, "TenantPropagationStartupValidator", StringComparison.Ordinal)
            );
        var context = new HeadlessTenancyValidationContext(provider, manifest);

        // when
        var diagnostics = validator.Validate(context).ToArray();

        // then
        diagnostics.Should().ContainSingle();
        diagnostics[0].Severity.Should().Be(HeadlessTenancyDiagnosticSeverity.Error);
        diagnostics[0].Code.Should().Be("HEADLESS_TENANCY_MESSAGING_PROPAGATION_NULL_CURRENT_TENANT");
    }

    [Fact]
    public async Task should_emit_require_tenant_warning_when_only_consumer_seams_are_recorded()
    {
        // given — RequireTenantOnPublish with only consumer seams recorded (no Http claim resolution or custom ICurrentTenant)
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging();
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.RequireTenantOnPublish()));
        var manifest = builder.Services.GetOrAddTenantPostureManifest();
        manifest.RecordSeam("EntityFramework", TenantPostureStatus.Enforcing, "guard-tenant-writes");
        manifest.RecordSeam("Jobs", TenantPostureStatus.Propagating, "propagate-tenant");

        await using var provider = builder.Services.BuildServiceProvider();
        var validator = provider
            .GetServices<IHeadlessTenancyValidator>()
            .Single(v =>
                string.Equals(v.GetType().Name, "MessagingTenantRequiredCrossSeamValidator", StringComparison.Ordinal)
            );
        var context = new HeadlessTenancyValidationContext(provider, manifest);

        // when
        var diagnostics = validator.Validate(context).ToArray();

        // then
        diagnostics.Should().ContainSingle();
        diagnostics[0].Severity.Should().Be(HeadlessTenancyDiagnosticSeverity.Warning);
        diagnostics[0].Code.Should().Be("HEADLESS_TENANCY_MESSAGING_REQUIRE_TENANT_ISOLATED");
    }

    [Fact]
    public async Task should_emit_no_diagnostics_when_http_claim_resolution_seam_is_recorded()
    {
        // given — Http seam with resolve-from-claims supplies ambient tenant context
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Messaging(messaging => messaging.PropagateTenant().RequireTenantOnPublish())
        );
        var manifest = builder.Services.GetOrAddTenantPostureManifest();
        manifest.RecordSeam("Http", TenantPostureStatus.Enforcing, "resolve-from-claims");

        await using var provider = builder.Services.BuildServiceProvider();
        var validators = provider
            .GetServices<IHeadlessTenancyValidator>()
            .Where(v =>
                string.Equals(v.GetType().Name, "TenantPropagationStartupValidator", StringComparison.Ordinal)
                || string.Equals(
                    v.GetType().Name,
                    "MessagingTenantRequiredCrossSeamValidator",
                    StringComparison.Ordinal
                )
            )
            .ToArray();
        var context = new HeadlessTenancyValidationContext(provider, manifest);

        // when
        var diagnostics = validators.SelectMany(v => v.Validate(context)).ToArray();

        // then
        validators.Should().HaveCount(2);
        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_emit_no_diagnostics_when_catalog_resolution_seam_is_recorded()
    {
        // given — Catalog seam with catalog-resolution supplies ambient tenant context
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Messaging(messaging => messaging.PropagateTenant().RequireTenantOnPublish())
        );
        var manifest = builder.Services.GetOrAddTenantPostureManifest();
        manifest.RecordSeam("Catalog", TenantPostureStatus.Enforcing, "catalog-resolution");

        await using var provider = builder.Services.BuildServiceProvider();
        var validators = provider
            .GetServices<IHeadlessTenancyValidator>()
            .Where(v =>
                string.Equals(v.GetType().Name, "TenantPropagationStartupValidator", StringComparison.Ordinal)
                || string.Equals(
                    v.GetType().Name,
                    "MessagingTenantRequiredCrossSeamValidator",
                    StringComparison.Ordinal
                )
            )
            .ToArray();
        var context = new HeadlessTenancyValidationContext(provider, manifest);

        // when
        var diagnostics = validators.SelectMany(v => v.Validate(context)).ToArray();

        // then
        validators.Should().HaveCount(2);
        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_emit_diagnostics_when_only_catalog_accessor_is_recorded_without_resolution()
    {
        // given — catalog-accessor reads tenant metadata but does not populate ambient ICurrentTenant
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddLogging();
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Messaging(messaging => messaging.PropagateTenant().RequireTenantOnPublish())
        );
        var manifest = builder.Services.GetOrAddTenantPostureManifest();
        manifest.RecordSeam("Catalog", TenantPostureStatus.Configured, "catalog-accessor");

        await using var provider = builder.Services.BuildServiceProvider();
        var validators = provider
            .GetServices<IHeadlessTenancyValidator>()
            .Where(v =>
                string.Equals(v.GetType().Name, "TenantPropagationStartupValidator", StringComparison.Ordinal)
                || string.Equals(
                    v.GetType().Name,
                    "MessagingTenantRequiredCrossSeamValidator",
                    StringComparison.Ordinal
                )
            )
            .ToArray();
        var context = new HeadlessTenancyValidationContext(provider, manifest);

        // when
        var diagnostics = validators.SelectMany(v => v.Validate(context)).ToArray();

        // then
        diagnostics.Should().HaveCount(2);
        diagnostics
            .Select(static d => d.Code)
            .Should()
            .BeEquivalentTo(
                "HEADLESS_TENANCY_MESSAGING_PROPAGATION_NULL_CURRENT_TENANT",
                "HEADLESS_TENANCY_MESSAGING_REQUIRE_TENANT_ISOLATED"
            );
    }
}
