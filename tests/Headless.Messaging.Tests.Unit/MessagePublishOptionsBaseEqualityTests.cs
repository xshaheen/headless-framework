// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

public sealed class MessagePublishOptionsBaseEqualityTests
{
    [Fact]
    public void should_compare_not_equal_when_only_message_type_differs()
    {
        // given
        var withType = new PublishOptions
        {
            CorrelationId = "corr-1",
            MessageType = MessageTypeHandle.For<SampleResponse>(),
        };
        var withoutType = withType with { MessageType = null };

        // when
        var areEqual = withType.Equals(withoutType);

        // then
        areEqual.Should().BeFalse("MessageType participates in equality so a captured response type is not lost");
        withType.GetHashCode().Should().NotBe(withoutType.GetHashCode());
    }

    [Fact]
    public void should_compare_equal_when_message_type_is_identical()
    {
        // given
        var first = new PublishOptions
        {
            CorrelationId = "corr-1",
            MessageType = MessageTypeHandle.For<SampleResponse>(),
        };
        var second = new PublishOptions
        {
            CorrelationId = "corr-1",
            MessageType = MessageTypeHandle.For<SampleResponse>(),
        };

        // when & then
        first.Should().Be(second);
        first.GetHashCode().Should().Be(second.GetHashCode());
    }

    [Fact]
    public void should_compare_equal_when_message_type_is_null_on_both()
    {
        // given (external callers always leave MessageType null)
        var first = new PublishOptions { CorrelationId = "corr-1" };
        var second = new PublishOptions { CorrelationId = "corr-1" };

        // when & then
        first.Should().Be(second);
        first.GetHashCode().Should().Be(second.GetHashCode());
    }

    [Theory]
    [InlineData("contract")]
    [InlineData("causation")]
    public void should_compare_not_equal_when_lineage_or_contract_metadata_differs(string field)
    {
        var baseline = new PublishOptions { ContractVersion = "1", CausationId = "parent-1" };
        var changed = string.Equals(field, "contract", StringComparison.Ordinal)
            ? baseline with
            {
                ContractVersion = "2",
            }
            : baseline with
            {
                CausationId = "parent-2",
            };

        baseline.Should().NotBe(changed);
        baseline.GetHashCode().Should().NotBe(changed.GetHashCode());
    }

    [Fact]
    public void should_include_ambient_business_context_policy_in_options_value_semantics()
    {
        var inherited = new PublishOptions();
        var captured = inherited with { SuppressAmbientBusinessContext = true };

        captured.Should().NotBe(inherited);
        captured.GetHashCode().Should().NotBe(inherited.GetHashCode());
        (captured with { }).Should().Be(captured);
        (captured with { }).GetHashCode().Should().Be(captured.GetHashCode());
    }

    [Fact]
    public void should_include_the_system_message_flag_in_options_value_semantics()
    {
        var application = new PublishOptions();
        var system = application with { IsSystemMessage = true };

        system.Should().NotBe(application);
        system.GetHashCode().Should().NotBe(application.GetHashCode());
        (system with { }).Should().Be(system);
        (system with { }).GetHashCode().Should().Be(system.GetHashCode());
    }

    [Fact]
    public void should_include_the_kept_culture_flag_in_options_value_semantics()
    {
        var plain = new PublishOptions { IsSystemMessage = true };
        var keeps = plain with { KeepsAmbientCulture = true };

        keeps.Should().NotBe(plain);
        keeps.GetHashCode().Should().NotBe(plain.GetHashCode());
        (keeps with { }).Should().Be(keeps);
    }

    [Theory]
    [InlineData("culture")]
    [InlineData("uiCulture")]
    public void should_include_culture_overrides_in_options_value_semantics(string field)
    {
        var baseline = new PublishOptions { Culture = "en-US", UICulture = "ar-EG" };
        var changed = string.Equals(field, "culture", StringComparison.Ordinal)
            ? baseline with
            {
                Culture = "fr-FR",
            }
            : baseline with
            {
                UICulture = "de-DE",
            };

        baseline.Should().NotBe(changed);
        baseline.GetHashCode().Should().NotBe(changed.GetHashCode());
        (baseline with { }).Should().Be(baseline);
        (baseline with { }).GetHashCode().Should().Be(baseline.GetHashCode());
    }

    private sealed record SampleResponse(string Status);
}
