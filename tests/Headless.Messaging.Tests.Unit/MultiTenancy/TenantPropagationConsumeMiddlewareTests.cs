// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.MultiTenancy;

public sealed class TenantPropagationConsumeMiddlewareTests : TestBase
{
    [Fact]
    public async Task should_make_tenant_context_visible_during_next()
    {
        // given
        var currentTenant = new TestCurrentTenant { Id = "ambient" };
        var middleware = new TenantPropagationConsumeMiddleware(currentTenant);
        var context = _CreateContext("acme");
        string? observedDuringNext = null;

        // when
        (
            await middleware.InvokeAsync(
                context,
                _ =>
                {
                    observedDuringNext = currentTenant.Id;
                    return ValueTask.FromResult(Result.Success);
                },
                AbortToken
            )
        ).ThrowIfFailed();

        // then
        observedDuringNext.Should().Be("acme");
        currentTenant.Id.Should().Be("ambient");
    }

    [Fact]
    public async Task should_run_next_with_no_tenant_when_context_has_no_tenant()
    {
        // given
        var currentTenant = new TestCurrentTenant { Id = "ambient" };
        var middleware = new TenantPropagationConsumeMiddleware(currentTenant);
        var context = _CreateContext(tenantId: null);
        string? observedDuringNext = "not run";

        // when
        (
            await middleware.InvokeAsync(
                context,
                _ =>
                {
                    observedDuringNext = currentTenant.Id;
                    return ValueTask.FromResult(Result.Success);
                },
                AbortToken
            )
        ).ThrowIfFailed();

        // then
        observedDuringNext.Should().BeNull();
        currentTenant.Id.Should().Be("ambient");
    }

    [Fact]
    public async Task should_restore_tenant_context_when_next_throws()
    {
        // given
        var currentTenant = new TestCurrentTenant { Id = "ambient" };
        var middleware = new TenantPropagationConsumeMiddleware(currentTenant);
        var context = _CreateContext("acme");

        // when
        var act = async () =>
            await middleware.InvokeAsync(
                context,
                _ => ValueTask.FromException<Result>(new InvalidOperationException("handler failed")),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler failed");
        currentTenant.Id.Should().Be("ambient");
    }

    [Fact]
    public async Task should_restore_tenant_context_when_next_is_cancelled()
    {
        // given
        var currentTenant = new TestCurrentTenant { Id = "ambient" };
        var middleware = new TenantPropagationConsumeMiddleware(currentTenant);
        var context = _CreateContext("acme");

        // when
        var act = async () =>
            await middleware.InvokeAsync(
                context,
                _ => ValueTask.FromCanceled<Result>(new CancellationToken(canceled: true)),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        currentTenant.Id.Should().Be("ambient");
    }

    [Fact]
    public void should_throw_argument_null_exception_when_constructed_with_null_tenant()
    {
        // when
        var act = () => new TenantPropagationConsumeMiddleware(currentTenant: null!);

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    private static ConsumeContext<Payload> _CreateContext(string? tenantId)
    {
        return new ConsumeContext<Payload>
        {
            Lane = MessageLane.Bus,
            Message = new Payload("hello"),
            MessageId = "msg-1",
            CorrelationId = null,
            TenantId = tenantId,
            Headers = new MessageHeader(new Dictionary<string, string?>(StringComparer.Ordinal)),
            Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            MessageName = "test.messageName",
        };
    }

    private sealed record Payload(string Value);
}
