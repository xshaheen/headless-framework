// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

public sealed class JobOptionsBuilderTests : TestBase
{
    [Fact]
    public void empty_builder_preserves_canonical_defaults()
    {
        var builder = new JobOptionsBuilder();
        builder.Build().Should().Be(new JobOptions());
        builder.Build().Should().NotBeSameAs(builder.Build());
    }

    [Fact]
    public void retry_arrays_are_copied_on_input_and_for_each_snapshot()
    {
        var delays = new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) };
        var builder = new JobOptionsBuilder().WithRetryDelays(delays);
        delays[0] = TimeSpan.FromSeconds(99);
        var first = builder.Build();
        var second = builder.Build();
        first.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        first.RetryDelays![0] = TimeSpan.FromSeconds(7);
        second.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        builder.Build().RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        builder.WithRetryDelays(TimeSpan.FromSeconds(10));
        second.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        builder.Build().RetryDelays.Should().Equal(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void building_preserves_invalid_values_for_the_existing_scheduling_validator()
    {
        var options = new JobOptionsBuilder()
            .WithRetries(-1)
            .WithRetryDelays(TimeSpan.FromSeconds(-2))
            .WithNodeDeathPolicy((NodeDeathPolicy)999)
            .Build();
        options.Retries.Should().Be(-1);
        options.RetryDelays.Should().Equal(TimeSpan.FromSeconds(-2));
        options.OnNodeDeath.Should().Be((NodeDeathPolicy)999);
    }

    [Fact]
    public void nullable_setters_restore_inheritance_while_boolean_assertions_survive_reuse()
    {
        var builder = new JobOptionsBuilder()
            .WithRetries(0)
            .WithRetryDelays()
            .WithNodeDeathPolicy(NodeDeathPolicy.MarkFailed)
            .WithCorrelationId("correlation")
            .WithCausationId("cause")
            .WithDescription("description")
            .WithTenantId("tenant")
            .WithCulture("fr-FR", "ar-EG")
            .AsSystemJob();
        var explicitOptions = builder.Build();
        explicitOptions.Retries.Should().Be(0);
        explicitOptions.RetryDelays.Should().NotBeNull().And.BeEmpty();
        explicitOptions.Culture.Should().Be("fr-FR");
        explicitOptions.UICulture.Should().Be("ar-EG");
        builder
            .WithRetries(null)
            .WithRetryDelays(null)
            .WithNodeDeathPolicy(null)
            .WithCorrelationId(null)
            .WithCausationId(null)
            .WithDescription(null)
            .WithTenantId(null)
            .WithCulture(null);
        builder.Build().Should().Be(new JobOptions { IsSystemJob = true });
        explicitOptions.OnNodeDeath.Should().Be(NodeDeathPolicy.MarkFailed);
        explicitOptions.TenantId.Should().Be("tenant");
    }
}
