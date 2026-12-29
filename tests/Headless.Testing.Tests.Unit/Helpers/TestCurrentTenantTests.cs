// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.Helpers;

public sealed class TestCurrentTenantTests : TestBase
{
    [Fact]
    public async Task should_not_leak_change_scope_upward_from_async_method()
    {
        var tenant = new TestCurrentTenant();

        await ChangeInsideAsyncMethodAsync(tenant);

        tenant.Id.Should().BeNull();
        tenant.IsAvailable.Should().BeFalse();

        static async Task ChangeInsideAsyncMethodAsync(TestCurrentTenant current)
        {
            await Task.Yield();
            _ = current.Change("leaked-tenant", "Leaked");
            current.Id.Should().Be("leaked-tenant");
        }
    }

    [Fact]
    public async Task should_not_flow_change_scope_across_suppressed_execution_context()
    {
        var tenant = new TestCurrentTenant();
        string? observedInSuppressedFlow;

        using (tenant.Change("tenant-a", "Tenant A"))
        {
            Task<string?> suppressedTask;

            using (ExecutionContext.SuppressFlow())
            {
                suppressedTask = Task.Run(() => tenant.Id, AbortToken);
            }

            observedInSuppressedFlow = await suppressedTask.Bounded();
        }

        observedInSuppressedFlow.Should().BeNull();
    }

    [Fact]
    public void should_restore_cleanly_on_out_of_order_and_double_dispose()
    {
        var tenant = new TestCurrentTenant { Id = "default", Name = "Default" };

        var first = tenant.Change("a", "A");
        var second = tenant.Change("b", "B");

        first.Dispose();
        tenant.Id.Should().Be("b");
        tenant.Name.Should().Be("B");

        second.Dispose();
        tenant.Id.Should().Be("default");
        tenant.Name.Should().Be("Default");

        // Double dispose must be a no-op.
        using (tenant.Change("c", "C"))
        {
            first.Dispose();
            tenant.Id.Should().Be("c");
        }

        tenant.Id.Should().Be("default");
    }

    [Fact]
    public async Task should_isolate_parallel_change_scopes()
    {
        var tenant = new TestCurrentTenant();
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;

        async Task<string?> runScopeAsync(string id)
        {
            using (tenant.Change(id))
            {
                if (Interlocked.Increment(ref entered) == 2)
                {
                    bothEntered.TrySetResult();
                }

                await bothEntered.Task.Bounded();
                return tenant.Id;
            }
        }

        var results = await Task.WhenAll(runScopeAsync("tenant-1"), runScopeAsync("tenant-2"));

        results.Should().Equal("tenant-1", "tenant-2");
        tenant.Id.Should().BeNull();
    }
}
