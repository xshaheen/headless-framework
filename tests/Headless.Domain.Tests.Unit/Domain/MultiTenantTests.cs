// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.MultiTenancy;
using Headless.Testing.Tests;

namespace Tests.Domain;

public sealed class MultiTenantTests : TestBase
{
    [Fact]
    public void should_allow_strongly_typed_non_nullable_and_nullable_tenant_keys_without_explicit_boilerplate()
    {
        var orgId = new OrganizationId("org-1");
        var order = new TypedOrder { Id = new OrderId("order-1"), TenantId = orgId };
        var hostSetting = new NullableTypedSetting { Id = Guid.CreateVersion7(), TenantId = null };
        var scopedSetting = new NullableTypedSetting { Id = Guid.CreateVersion7(), TenantId = orgId };

        IMultiTenant<OrganizationId> requiredContract = order;
        IMultiTenant<OrganizationId?> optionalHostContract = hostSetting;
        IMultiTenant<OrganizationId?> optionalScopedContract = scopedSetting;

        requiredContract.TenantId.Should().Be(orgId);
        optionalHostContract.TenantId.Should().BeNull();
        optionalScopedContract.TenantId.Should().Be(orgId);
        typeof(TypedOrder).Should().NotBeAssignableTo<IMultiTenant>();
        typeof(NullableTypedSetting).Should().NotBeAssignableTo<IMultiTenant>();
    }

    [Fact]
    public void should_support_value_type_and_nullable_value_type_tenant_keys()
    {
        var key = new OrganizationKey("org-struct");
        var required = new StructTypedOrder { Id = Guid.CreateVersion7(), TenantId = key };
        var optional = new NullableStructTypedSetting { Id = Guid.CreateVersion7(), TenantId = null };

        IMultiTenant<OrganizationKey> requiredContract = required;
        IMultiTenant<OrganizationKey?> optionalContract = optional;

        requiredContract.TenantId.Should().Be(key);
        optionalContract.TenantId.Should().BeNull();
    }

    [Fact]
    public void should_treat_non_generic_multi_tenant_as_string_generic_multi_tenant_for_implicit_and_explicit_implementations()
    {
        var legacy = new LegacyStringRow { TenantId = "tenant-a" };
        var explicitRow = new ExplicitLegacyRow { TenantId = new OrganizationId("tenant-b") };

        IMultiTenant<string?> legacyGeneric = legacy;
        IMultiTenant<string?> explicitGeneric = explicitRow;

        legacyGeneric.TenantId.Should().Be("tenant-a");
        explicitGeneric.TenantId.Should().Be("tenant-b");
        ((IMultiTenant)explicitRow).TenantId.Should().Be("tenant-b");
    }

    [Fact]
    public void should_be_covariant_for_reference_type_tenant_keys()
    {
        var requiredString = new StrictStringAggregate { Id = Guid.CreateVersion7(), TenantId = "tenant-a" };

        IMultiTenant<string?> covariant = requiredString;

        covariant.TenantId.Should().Be("tenant-a");
    }

    [Fact]
    public void should_work_with_nsubstitute_for_both_non_generic_and_generic_interfaces()
    {
        var stringTenant = Substitute.For<IMultiTenant>();
        stringTenant.TenantId.Returns("tenant-a");

        var typedTenant = Substitute.For<IMultiTenant<OrganizationId>>();
        typedTenant.TenantId.Returns(new OrganizationId("org-a"));

        stringTenant.TenantId.Should().Be("tenant-a");
        ((IMultiTenant<string?>)stringTenant).TenantId.Should().Be("tenant-a");
        typedTenant.TenantId.Should().Be(new OrganizationId("org-a"));
    }

    [Fact]
    public void should_capture_entity_tenant_for_string_generic_aggregates_and_event_buffers_without_corrupting_typed_keys()
    {
        var currentTenant = new CurrentTenant(AsyncLocalCurrentTenantAccessor.Instance);

        using (currentTenant.Change("ambient-tenant"))
        {
            var stringAggregate = new StrictStringAggregate { Id = Guid.CreateVersion7(), TenantId = "entity-tenant" };
            stringAggregate.Raise(new SampleEvent("domain"));
            stringAggregate.Emit(new SampleEvent("integration"));

            stringAggregate.GetDomainEvents().Single().TenantId.Should().Be("entity-tenant");
            stringAggregate.GetIntegrationEvents().Single().TenantId.Should().Be("entity-tenant");

            var buffer = new EventBuffer(stringAggregate);
            buffer.Add(new SampleEvent("buffered"));
            buffer.Snapshot().Single().TenantId.Should().Be("entity-tenant");

            // A strongly typed key cannot be converted to a string without its EF ValueConverter;
            // events fall back to the ambient tenant rather than calling ToString().
            var typedAggregate = new TypedOrder { Id = new OrderId("order-1"), TenantId = new OrganizationId("org-a") };
            typedAggregate.Raise(new SampleEvent("typed-domain"));
            typedAggregate.Emit(new SampleEvent("typed-integration"));

            typedAggregate.GetDomainEvents().Single().TenantId.Should().Be("ambient-tenant");
            typedAggregate.GetIntegrationEvents().Single().TenantId.Should().Be("ambient-tenant");
        }
    }

    private sealed record SampleEvent(string Value);

    private sealed record OrderId(string Value);

    public sealed record OrganizationId(string Value);

    private readonly record struct OrganizationKey(string Value);

    private sealed class TypedOrder : AggregateRoot<OrderId>, IMultiTenant<OrganizationId>
    {
        public required OrganizationId TenantId { get; init; }

        public void Raise(object payload) => AddDomainEvent(payload);

        public void Emit(object payload) => AddIntegrationEvent(payload);
    }

    private sealed class NullableTypedSetting : AggregateRoot<Guid>, IMultiTenant<OrganizationId?>
    {
        public OrganizationId? TenantId { get; set; }
    }

    private sealed class StructTypedOrder : Entity<Guid>, IMultiTenant<OrganizationKey>
    {
        public required OrganizationKey TenantId { get; init; }
    }

    private sealed class NullableStructTypedSetting : Entity<Guid>, IMultiTenant<OrganizationKey?>
    {
        public OrganizationKey? TenantId { get; set; }
    }

    private sealed class StrictStringAggregate : AggregateRoot<Guid>, IMultiTenant<string>
    {
        public required string TenantId { get; init; }

        public void Raise(object payload) => AddDomainEvent(payload);

        public void Emit(object payload) => AddIntegrationEvent(payload);
    }

    private sealed class LegacyStringRow : IMultiTenant
    {
        public string? TenantId { get; set; }
    }

    private sealed class ExplicitLegacyRow : IMultiTenant
    {
        public OrganizationId? TenantId { get; set; }

        string? IMultiTenant<string?>.TenantId => TenantId?.Value;
    }
}
