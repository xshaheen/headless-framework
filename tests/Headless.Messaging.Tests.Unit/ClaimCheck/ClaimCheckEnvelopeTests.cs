// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing.Tests;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests.ClaimCheck;

/// <summary>
/// The claim-check reference a claimed message carries, and the threshold rule that decides whether a body is claimed.
/// </summary>
public sealed class ClaimCheckEnvelopeTests : TestBase
{
    private static readonly string _Hash = new('a', 64);

    [Fact]
    public void should_parse_the_reference_it_formats_with_a_location_that_contains_the_separator()
    {
        // given
        var reference = new ClaimCheckReference("container/a;b/c", 42, _Hash);

        // when
        var parsed = ClaimCheckReference.TryParse(reference.Format(), out var result);

        // then
        parsed.Should().BeTrue();
        result.Should().Be(reference);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v2;length=1;sha256=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa;location=x")]
    [InlineData("v1;length=-1;sha256=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa;location=x")]
    [InlineData("v1;length=1;sha256=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA;location=x")]
    [InlineData("v1;length=1;sha256=aaaa;location=x")]
    [InlineData("v1;length=1;sha256=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa;location=")]
    [InlineData("v1;length=1;location=x")]
    public void should_reject_a_malformed_reference(string? header)
    {
        ClaimCheckReference.TryParse(header, out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_a_body_inline_when_its_length_equals_the_threshold()
    {
        // given
        var claimCheck = new FakeMessageClaimCheck();
        var (message, transport) = _Message(bodyLength: 10);

        // when
        var (origin, sent) = await _ClaimAsync(claimCheck, thresholdBytes: 10, message, transport);

        // then
        claimCheck.Stores.Should().BeEmpty();
        origin.Should().BeSameAs(message);
        sent.Body.Equals(transport.Body).Should().BeTrue();
        message.Headers.Should().NotContainKey(MessagingHeaders.ClaimCheck);
    }

    [Fact]
    public async Task should_claim_a_body_one_byte_over_the_threshold()
    {
        // given
        var claimCheck = new FakeMessageClaimCheck();
        var (message, transport) = _Message(bodyLength: 11);

        // when
        var (origin, sent) = await _ClaimAsync(claimCheck, thresholdBytes: 10, message, transport);

        // then: the body is stored once, and only its verified reference travels on
        var stored = claimCheck.Bodies.Should().ContainSingle().Subject;
        stored.Value.Should().Equal(transport.Body.ToArray());
        origin.Value.Should().BeNull();
        sent.Body.ToArray().Should().Equal("null"u8.ToArray());
        ClaimCheckReference.TryParse(sent.Headers[MessagingHeaders.ClaimCheck], out var reference).Should().BeTrue();
        reference.Location.Should().Be(stored.Key);
        reference.Length.Should().Be(11);
        reference.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(transport.Body.Span)));
    }

    [Fact]
    public async Task should_read_back_the_body_it_claimed()
    {
        // given
        var claimCheck = new FakeMessageClaimCheck();
        var (message, transport) = _Message(bodyLength: 32);
        var (origin, _) = await _ClaimAsync(claimCheck, thresholdBytes: 10, message, transport);

        // when
        var body = await ClaimCheckEnvelope.ReadAsync(claimCheck, origin, AbortToken);

        // then
        body.Should().Equal(transport.Body.ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad\nlocation")]
    public async Task should_refuse_a_location_that_cannot_travel_in_a_header(string location)
    {
        // given
        var claimCheck = new FixedLocationClaimCheck(location);
        var (message, transport) = _Message(bodyLength: 11);

        // when
        var claim = async () => await _ClaimAsync(claimCheck, thresholdBytes: 10, message, transport);

        // then
        await claim.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_report_the_claim_check_unavailable_when_none_is_registered()
    {
        // given
        var (message, _) = _Message(bodyLength: 1);
        message.Headers[MessagingHeaders.ClaimCheck] = new ClaimCheckReference("x", 1, _Hash).Format();

        // when
        var read = async () => await ClaimCheckEnvelope.ReadAsync(claimCheck: null, message, AbortToken);

        // then
        await read.Should().ThrowAsync<MessageClaimCheckUnavailableException>();
    }

    private static ValueTask<(Message Origin, TransportMessage Transport)> _ClaimAsync(
        IMessageClaimCheck claimCheck,
        int thresholdBytes,
        Message message,
        TransportMessage transport
    ) =>
        ClaimCheckEnvelope.ClaimAsync(
            claimCheck,
            thresholdBytes,
            message,
            "tests.claim",
            MessageLane.Queue,
            notBefore: null,
            transport,
            AbortToken
        );

    private static (Message Message, TransportMessage Transport) _Message(int bodyLength)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = "m-1",
            [MessagingHeaders.MessageName] = "tests.claim",
        };
        var body = Enumerable.Range(0, bodyLength).Select(static i => (byte)('a' + (i % 26))).ToArray();

        return (new Message(headers, "payload"), new TransportMessage(headers, body));
    }

    private sealed class FixedLocationClaimCheck(string location) : IMessageClaimCheck
    {
        public ValueTask<string> StoreAsync(
            MessageClaimStoreContext context,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(location);

        public ValueTask<byte[]?> ReadAsync(string messageName, string location, CancellationToken cancellationToken) =>
            ValueTask.FromResult<byte[]?>(null);

        public ValueTask<bool> ExistsAsync(string messageName, string location, CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);
    }
}
