// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Context;
using Headless.Domain;
using Headless.MultiTenancy;
using Headless.Testing.Tests;

namespace Tests.Events;

public sealed class EventEmissionScopeTests : TestBase
{
    private sealed record Fact(string Value);

    private sealed class TestAggregate : AggregateRoot<int>
    {
        public void Raise(object payload) => AddDomainEvent(payload);

        public void Emit(object payload) => AddIntegrationEvent(payload);
    }

    private sealed class TenantTestAggregate : AggregateRoot<int>, IMultiTenant
    {
        public string? TenantId { get; init; }

        public void Raise(object payload) => AddDomainEvent(payload);

        public void Emit(object payload) => AddIntegrationEvent(payload);

        public void ForwardIntegration(EventContext<Fact> occurrence) => AddIntegrationEvent(occurrence);
    }

    [Fact]
    public void should_reject_invalid_occurrences_and_scopes_without_changing_ambient_context()
    {
        Action nullPayload = () => EventContext.Capture<object>(null!);
        Action nullIdentity = () => _ = new EventContext<Fact>(new Fact("payload"), null!, "root");
        Action blankIdentity = () => _ = new EventContext<Fact>(new Fact("payload"), " ", "root");
        Action blankCorrelation = () => _ = new EventEmissionContext(" ");
        Action nullScope = () => EventEmissionScope.Begin(null!);
        Action nullParent = () => EventEmissionScope.Begin<Fact>(null!);
        nullPayload.Should().Throw<ArgumentNullException>();
        nullIdentity.Should().Throw<ArgumentNullException>();
        blankIdentity.Should().Throw<ArgumentException>();
        blankCorrelation.Should().Throw<ArgumentException>();
        nullScope.Should().Throw<ArgumentNullException>();
        nullParent.Should().Throw<ArgumentNullException>();
        EventEmissionScope.Current.Should().BeNull();
    }

    [Fact]
    public void should_capture_two_occurrences_of_one_payload_and_clear_only_saved_batch()
    {
        var aggregate = new TestAggregate { Id = 1 };
        var payload = new Fact("same fact shape");
        aggregate.Raise(payload);
        var batch = aggregate.GetDomainEvents();
        aggregate.Raise(payload);
        var occurrences = aggregate.GetDomainEvents();

        batch.Should().ContainSingle();
        occurrences.Should().HaveCount(2);
        occurrences[0].EventId.Should().NotBe(occurrences[1].EventId);
        occurrences[0].Payload.Should().BeSameAs(payload);
        aggregate.ClearDomainEvents(batch);
        aggregate.GetDomainEvents().Should().Equal(occurrences[1]);
    }

    [Fact]
    public void should_forward_concrete_envelopes_through_both_emitter_buffers_without_recapture()
    {
        var aggregate = new TestAggregate { Id = 1 };
        EventContext<Fact> context;
        using (EventEmissionScope.Begin(new EventEmissionContext("root", "cause", "tenant")))
        {
            context = EventContext.Capture(new Fact("forwarded"));
        }

        ((IDomainEventEmitter)aggregate).AddDomainEvent(context);
        ((IIntegrationEventEmitter)aggregate).AddIntegrationEvent(context);

        aggregate.GetDomainEvents().Should().ContainSingle().Which.Should().BeEquivalentTo(context);
        aggregate.GetIntegrationEvents().Should().ContainSingle().Which.Should().BeEquivalentTo(context);
        aggregate.GetDomainEvents()[0].Payload.Should().BeSameAs(context.Payload);
        aggregate.GetIntegrationEvents()[0].Payload.Should().BeSameAs(context.Payload);
    }

    [Fact]
    public void should_root_business_correlation_independently_of_activity()
    {
        using var activity = new Activity("trace-only");
        activity.Start();
        var occurrence = EventContext.Capture<object>(new Fact("root"));
        occurrence.CorrelationId.Should().Be(occurrence.EventId);
        occurrence.CausationId.Should().BeNull();
        occurrence.TenantId.Should().BeNull();
        occurrence.CorrelationId.Should().NotBe(activity.Id);
    }

    [Fact]
    public void should_join_the_causal_scope_of_a_running_job_when_no_emission_scope_is_open()
    {
        using var scope = CausalScope.Begin("order-7", "run-1");

        var occurrence = EventContext.Capture<object>(new Fact("saved by a job"));

        occurrence.CorrelationId.Should().Be("order-7");
        occurrence.CausationId.Should().Be("run-1");
        occurrence.TenantId.Should().BeNull();
    }

    [Fact]
    public void should_prefer_the_emission_scope_over_the_causal_scope()
    {
        using var causal = CausalScope.Begin("order-7", "run-1");
        using var emission = EventEmissionScope.Begin(new EventEmissionContext("event-root", "parent-event"));

        var occurrence = EventContext.Capture<object>(new Fact("raised by a handler"));

        occurrence.CorrelationId.Should().Be("event-root");
        occurrence.CausationId.Should().Be("parent-event");
    }

    [Fact]
    public void should_restore_parent_after_exception_and_tolerate_out_of_order_disposal()
    {
        var parent = EventEmissionScope.Begin(new EventEmissionContext("root", "message", "tenant"));
        var child = EventEmissionScope.Begin(new EventEmissionContext("nested", "child"));
        child.Dispose();
        EventEmissionScope.Current!.CorrelationId.Should().Be("root");

        Action failingOperation = () =>
        {
            using var nested = EventEmissionScope.Begin(new EventEmissionContext("exception"));
            throw new InvalidOperationException("handler");
        };
        failingOperation.Should().Throw<InvalidOperationException>();
        EventEmissionScope.Current!.CorrelationId.Should().Be("root");
        parent.Dispose();
        EventEmissionScope.Current.Should().BeNull();

        var outer = EventEmissionScope.Begin(new EventEmissionContext("outer"));
        var inner = EventEmissionScope.Begin(new EventEmissionContext("inner"));
        Action closeOuterFirst = outer.Dispose;
        closeOuterFirst.Should().NotThrow();
        EventEmissionScope.Current!.CorrelationId.Should().Be("inner");
        inner.Dispose();
        EventEmissionScope.Current.Should().BeNull("the closed outer scope is not restored");
    }

    [Fact]
    public async Task should_isolate_parallel_flows_and_snapshot_lineage_at_raise()
    {
        using var outer = EventEmissionScope.Begin(new EventEmissionContext("outer"));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;

        async Task<EventContext<object>> captureAsync(string tenant)
        {
            using var scope = EventEmissionScope.Begin(new EventEmissionContext(tenant, "cause", tenant));
            if (Interlocked.Increment(ref arrived) == 2)
            {
                ready.SetResult();
            }

            await ready.Task.Bounded();
            return EventContext.Capture<object>(new Fact(tenant));
        }

        var occurrences = await Task.WhenAll(captureAsync("one"), captureAsync("two"));
        occurrences.Select(occurrence => occurrence.TenantId).Should().Equal("one", "two");
        occurrences.Select(occurrence => occurrence.CorrelationId).Should().Equal("one", "two");
        EventEmissionScope.Current!.CorrelationId.Should().Be("outer");
    }

    [Fact]
    public void should_capture_ambient_tenant_when_no_emission_scope_is_open()
    {
        var currentTenant = new CurrentTenant(AsyncLocalCurrentTenantAccessor.Instance);

        using (currentTenant.Change("tenant-a"))
        {
            var captured = EventContext.Capture(new Fact("ambient"));
            captured.TenantId.Should().Be("tenant-a");

            var aggregate = new TestAggregate { Id = 1 };
            aggregate.Raise(new Fact("domain"));
            aggregate.Emit(new Fact("integration"));
            aggregate.GetDomainEvents().Single().TenantId.Should().Be("tenant-a");
            aggregate.GetIntegrationEvents().Single().TenantId.Should().Be("tenant-a");

            using (currentTenant.Change(null))
            {
                EventContext.Capture(new Fact("cleared")).TenantId.Should().BeNull();
            }

            using (currentTenant.Change("   "))
            {
                EventContext.Capture(new Fact("whitespace")).TenantId.Should().BeNull();
            }
        }

        EventContext.Capture(new Fact("outside")).TenantId.Should().BeNull();
    }

    [Fact]
    public void should_preserve_explicit_system_emission_scope_over_ambient_and_entity_tenant()
    {
        var currentTenant = new CurrentTenant(AsyncLocalCurrentTenantAccessor.Instance);

        using (currentTenant.Change("tenant-a"))
        using (EventEmissionScope.Begin(new EventEmissionContext("root", "cause", TenantId: null)))
        {
            EventContext.Capture(new Fact("system")).TenantId.Should().BeNull();

            var aggregate = new TenantTestAggregate { Id = 1, TenantId = "tenant-a" };
            aggregate.Raise(new Fact("system-domain"));
            aggregate.Emit(new Fact("system-integration"));

            aggregate.GetDomainEvents().Single().TenantId.Should().BeNull();
            aggregate.GetIntegrationEvents().Single().TenantId.Should().BeNull();
        }
    }

    [Fact]
    public void should_capture_entity_tenant_on_multi_tenant_aggregate_and_preserve_forwarded_system_scope()
    {
        var currentTenant = new CurrentTenant(AsyncLocalCurrentTenantAccessor.Instance);

        var outside = new TenantTestAggregate { Id = 1, TenantId = "tenant-a" };
        outside.Raise(new Fact("domain-outside"));
        outside.Emit(new Fact("integration-outside"));
        outside.GetDomainEvents().Single().TenantId.Should().Be("tenant-a");
        outside.GetIntegrationEvents().Single().TenantId.Should().Be("tenant-a");

        using (currentTenant.Change("tenant-b"))
        {
            var ownedByA = new TenantTestAggregate { Id = 2, TenantId = "tenant-a" };
            ownedByA.Emit(new Fact("owned-by-a"));
            ownedByA.GetIntegrationEvents().Single().TenantId.Should().Be("tenant-a");

            var unstamped = new TenantTestAggregate { Id = 3, TenantId = null };
            unstamped.Emit(new Fact("unstamped"));
            unstamped.GetIntegrationEvents().Single().TenantId.Should().Be("tenant-b");

            var emptyTenant = new TenantTestAggregate { Id = 4, TenantId = "" };
            emptyTenant.Emit(new Fact("empty-tenant"));
            emptyTenant.GetIntegrationEvents().Single().TenantId.Should().Be("tenant-b");

            var whitespaceTenant = new TenantTestAggregate { Id = 5, TenantId = "   " };
            Action emitWhitespace = () => whitespaceTenant.Emit(new Fact("whitespace-tenant"));
            emitWhitespace.Should().Throw<ArgumentException>();

            var explicitSystem = new EventContext<Fact>(
                new Fact("explicit-system"),
                Guid.CreateVersion7().ToString(),
                "sys-root",
                TenantId: null
            );
            ownedByA.ForwardIntegration(explicitSystem);
            ownedByA.GetIntegrationEvents()[1].TenantId.Should().BeNull();
        }
    }
}
