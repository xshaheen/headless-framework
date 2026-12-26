// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests;

public sealed class TransportMessageEqualityTests : TestBase
{
    [Fact]
    public void should_be_equal_when_headers_and_body_match_structurally()
    {
        // given
        var headersA = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1", ["b"] = "2" };
        var headersB = new Dictionary<string, string?>(StringComparer.Ordinal) { ["b"] = "2", ["a"] = "1" };
        var bodyA = "hello"u8.ToArray();
        var bodyB = "hello"u8.ToArray();

        // when
        var left = new TransportMessage(headersA, bodyA);
        var right = new TransportMessage(headersB, bodyB);

        // then
        left.Equals(right).Should().BeTrue();
        left.GetHashCode().Should().Be(right.GetHashCode());
        (left == right).Should().BeTrue();
    }

    [Fact]
    public void should_not_be_equal_when_body_bytes_differ()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1" };
        var left = new TransportMessage(headers, "abc"u8.ToArray());
        var right = new TransportMessage(headers, "abd"u8.ToArray());

        // then
        left.Equals(right).Should().BeFalse();
        (left != right).Should().BeTrue();
    }

    [Fact]
    public void should_not_be_equal_when_header_values_differ()
    {
        // given
        var leftHeaders = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1" };
        var rightHeaders = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "2" };

        var left = new TransportMessage(leftHeaders, ReadOnlyMemory<byte>.Empty);
        var right = new TransportMessage(rightHeaders, ReadOnlyMemory<byte>.Empty);

        // then
        left.Equals(right).Should().BeFalse();
    }

    [Fact]
    public void should_not_be_equal_when_header_counts_differ()
    {
        // given
        var leftHeaders = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1", ["b"] = "2" };
        var rightHeaders = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1" };

        var left = new TransportMessage(leftHeaders, ReadOnlyMemory<byte>.Empty);
        var right = new TransportMessage(rightHeaders, ReadOnlyMemory<byte>.Empty);

        // then
        left.Equals(right).Should().BeFalse();
    }

    [Fact]
    public void should_produce_different_hash_when_same_length_body_has_different_content()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1" };
        var left = new TransportMessage(headers, "abcdefgh"u8.ToArray());
        var right = new TransportMessage(headers, "abcdefgi"u8.ToArray());

        // then
        left.Equals(right).Should().BeFalse();
        // Different content should typically produce different hashes; this guards against
        // a regression to a length-only body hash that would collide every same-length payload.
        left.GetHashCode().Should().NotBe(right.GetHashCode());
    }

    [Fact]
    public void should_produce_different_hash_when_short_body_content_differs()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1" };
        var left = new TransportMessage(headers, new byte[] { 0x01, 0x02 });
        var right = new TransportMessage(headers, new byte[] { 0x03, 0x04 });

        // then
        left.Equals(right).Should().BeFalse();
        left.GetHashCode().Should().NotBe(right.GetHashCode());
    }

    [Fact]
    public void should_compare_and_hash_without_throwing_when_message_is_default()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1" };
        var message = new TransportMessage(headers, "abc"u8.ToArray());
        var empty = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.Ordinal),
            ReadOnlyMemory<byte>.Empty
        );
        TransportMessage none = default;

        // then
        none.Equals(default).Should().BeTrue();
        none.Equals(message).Should().BeFalse();
        message.Equals(none).Should().BeFalse();
        none.Equals(empty).Should().BeTrue();
        none.GetHashCode().Should().Be(empty.GetHashCode());
        (none == message).Should().BeFalse();
    }

    [Fact]
    public void should_compare_header_keys_ordinally_and_symmetrically_regardless_of_dictionary_comparer()
    {
        // given
        var body = "payload"u8.ToArray();
        var ordinal = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["a"] = "1" },
            body
        );
        var ignoreCaseDifferentCase = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["A"] = "1" },
            body
        );
        var ignoreCaseSameCase = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["a"] = "1" },
            body
        );
        var ignoreCaseLower = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["a"] = "1" },
            body
        );

        // then — case mismatch is unequal in both directions, even when both sides ignore case
        ordinal.Equals(ignoreCaseDifferentCase).Should().BeFalse();
        ignoreCaseDifferentCase.Equals(ordinal).Should().BeFalse();
        ignoreCaseLower.Equals(ignoreCaseDifferentCase).Should().BeFalse();
        ignoreCaseDifferentCase.Equals(ignoreCaseLower).Should().BeFalse();

        // exact-case match is equal in both directions with matching hash codes
        ordinal.Equals(ignoreCaseSameCase).Should().BeTrue();
        ignoreCaseSameCase.Equals(ordinal).Should().BeTrue();
        ordinal.GetHashCode().Should().Be(ignoreCaseSameCase.GetHashCode());
    }
}
