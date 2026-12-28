// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Microsoft.Extensions.Options;

namespace Tests.Internal;

public sealed class ProviderHeaderContributionTests
{
    private const string _ProviderHeader = "x-provider-key";
    private const string _OtherProviderHeader = "x-other-provider-key";

    [Fact]
    public void should_stamp_header_value_from_provider_contribution()
    {
        // given
        var factory = _CreateFactory(new FakeProviderConfig(_ProviderHeader, static message => message.Key));

        // when
        var prepared = factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        prepared.Message.Headers[_ProviderHeader].Should().Be("tenant-1");
    }

    [Fact]
    public void should_apply_multiple_provider_contributions()
    {
        // given
        var factory = _CreateFactory(
            new FakeProviderConfig(_ProviderHeader, static message => message.Key),
            new OtherProviderConfig(_OtherProviderHeader, static message => $"other-{message.Key}")
        );

        // when
        var prepared = factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        prepared.Message.Headers[_ProviderHeader].Should().Be("tenant-1");
        prepared.Message.Headers[_OtherProviderHeader].Should().Be("other-tenant-1");
    }

    [Fact]
    public void should_reject_reserved_contribution_header()
    {
        // given
        var factory = _CreateFactory(new FakeProviderConfig(Headers.MessageId, static message => message.Key));

        // when
        var act = () => factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*reserved header*headless-msg-id*");
    }

    [Fact]
    public void should_reject_contribution_header_names_a_transport_cannot_carry()
    {
        // given
        var factory = _CreateFactory(new FakeProviderConfig("x-provider\r\nkey", static message => message.Key));

        // when
        var act = () => factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*printable ASCII*");
    }

    [Fact]
    public void should_reject_tenant_id_contribution_header()
    {
        // given
        var factory = _CreateFactory(new FakeProviderConfig(Headers.TenantId, static message => message.Key));

        // when
        var act = () => factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*reserved header*headless-tenant-id*");
    }

    [Fact]
    public void should_reject_traceparent_contribution_header()
    {
        // given
        var factory = _CreateFactory(new FakeProviderConfig(Headers.TraceParent, static message => message.Key));

        // when
        var act = () => factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*reserved header*traceparent*");
    }

    [Theory]
    [InlineData("headless-request-id")]
    [InlineData("headless-reply-to")]
    [InlineData("headless-request-deadline")]
    [InlineData("headless-in-reply-to")]
    [InlineData("headless-reply-status")]
    public void should_reject_request_reply_contribution_header(string header)
    {
        // given
        var factory = _CreateFactory(new FakeProviderConfig(header, static message => message.Key));

        // when
        var act = () => factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage($"*reserved header*{header}*");
    }

    [Fact]
    public void should_reject_contribution_value_with_control_characters()
    {
        // given
        var factory = _CreateFactory(new FakeProviderConfig(_ProviderHeader, static _ => "bad\r\nvalue"));

        // when
        var act = () => factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*control characters*");
    }

    [Fact]
    public void should_skip_contribution_for_null_payload()
    {
        // given
        var invoked = false;
        var factory = _CreateFactory(new FakeProviderConfig(_ProviderHeader, message =>
            {
                invoked = true;
                return message.Key;
            }));

        // when
        var prepared = factory.Create<TestMessage>(TestMessage.Topic, null);

        // then
        invoked.Should().BeFalse();
        prepared.Message.Headers.Should().NotContainKey(_ProviderHeader);
    }

    [Fact]
    public void should_noop_when_no_provider_config_is_registered()
    {
        // given
        var factory = _CreateFactory();

        // when
        var prepared = factory.Create(TestMessage.Topic, new TestMessage("tenant-1"));

        // then
        prepared.Message.Headers.Should().NotContainKey(_ProviderHeader);
    }

    [Fact]
    public void should_validate_provider_header_contribution_init_setters()
    {
        // given
        var contribution = new ProviderHeaderContribution(_ProviderHeader, static _ => "value");

        // when
        var blankHeader = () => contribution with { HeaderName = " " };
        var nullSelector = () => contribution with { Selector = null! };

        // then
        blankHeader.Should().Throw<ArgumentException>();
        nullSelector.Should().Throw<ArgumentNullException>();
    }

    private static MessagePublishRequestFactory _CreateFactory(params object[] providerConfigs)
    {
        return _CreateFactory(
            new MessageRegistration(
                typeof(TestMessage),
                MessageLane.Bus,
                "test.message",
                null,
                providerConfigs.ToDictionary(static config => config.GetType(), static config => config),
                []
            )
        );
    }

    private static MessagePublishRequestFactory _CreateFactory(MessageRegistration registration)
    {
        return new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            Options.Create(new MessagingOptions()),
            new ConsumerRegistry(),
            new NullCurrentTenant(),
            new MessageMetadataRegistry([registration], new ConsumerRegistry())
        );
    }

    private sealed record TestMessage(string Key)
    {
        public static readonly CommittedTopic<TestMessage> Topic = new("test.message");
    }

    private sealed class FakeProviderConfig(string headerName, Func<TestMessage, string?> selector)
        : IProviderHeaderContributions
    {
        public IReadOnlyList<ProviderHeaderContribution> HeaderContributions { get; } =
        [new ProviderHeaderContribution(headerName, message => selector((TestMessage)message))];
    }

    private sealed class OtherProviderConfig(string headerName, Func<TestMessage, string?> selector)
        : IProviderHeaderContributions
    {
        public IReadOnlyList<ProviderHeaderContribution> HeaderContributions { get; } =
        [new ProviderHeaderContribution(headerName, message => selector((TestMessage)message))];
    }
}
