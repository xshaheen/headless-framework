// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Security.Cryptography;
using Headless.PushNotifications.WebPush.Internal;
using Headless.Testing.Tests;

namespace Tests;

public sealed class WebPushPayloadEncryptorTests : TestBase
{
    [Fact]
    public void should_match_rfc_8291_appendix_a_test_vector_byte_for_byte()
    {
        // RFC 8291 Appendix A ("Intermediate Values for Encryption")
        var plaintext = "When I grow up, I want to be a watermelon"u8;

        var asPublic = Base64Url.DecodeFromChars(
            "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8"
        );
        var asPrivate = Base64Url.DecodeFromChars("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");

        var uaPublic = Base64Url.DecodeFromChars(
            "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"
        );
        var uaPrivate = Base64Url.DecodeFromChars("q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94");

        var salt = Base64Url.DecodeFromChars("DGv6ra1nlYgDCS1FRnbzlw");
        var authSecret = Base64Url.DecodeFromChars("BTBZMqHH6r4Tts7J_aSIgg");

        var expectedHeader = Base64Url.DecodeFromChars(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8"
        );
        var expectedCiphertext = Base64Url.DecodeFromChars(
            "8pfeW0KbunFT06SuDKoJH9Ql87S1QUrdirN6GcG7sFz1y1sqLgVi1VhjVkHsUoEsbI_0LpXMuGvnzQ"
        );
        byte[] expectedBody = [.. expectedHeader, .. expectedCiphertext];

        using var asKey = ECDiffieHellman.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = asPrivate,
                Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] },
            }
        );

        // when
        var encrypted = WebPushPayloadEncryptor.Encrypt(plaintext, uaPublic, authSecret, asKey, salt);

        // then - header and ciphertext match RFC 8291 Appendix A verbatim.
        encrypted.Should().Equal(expectedBody);

        // And decrypting with the RFC 8291 Appendix A user-agent private key recovers the plaintext.
        using var uaKey = ECDiffieHellman.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = uaPrivate,
                Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..65] },
            }
        );

        var decrypted = WebPushTestRig.DecryptAes128Gcm(encrypted, uaKey, uaPublic, authSecret);
        decrypted.Should().Equal(plaintext.ToArray());
    }

    [Fact]
    public void should_round_trip_unicode_and_large_payloads_with_unique_ephemeral_keys()
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var parsed = WebPushSubscription.Parse(subscription.Json, "clientIdentifier");
        var payload = Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(
                new
                {
                    title = "مرحبا",
                    body = new string('x', 5000),
                    data = new { emoji = "🚀" },
                }
            )
        );

        var first = WebPushPayloadEncryptor.Encrypt(payload, parsed);
        var second = WebPushPayloadEncryptor.Encrypt(payload, parsed);

        // Fresh random salt and ephemeral key per encryption produce distinct ciphertexts.
        first.Should().NotEqual(second);

        WebPushTestRig
            .DecryptAes128Gcm(first, subscription.UserAgentKey, subscription.PublicKeyBytes, subscription.AuthBytes)
            .Should()
            .Equal(payload);
        WebPushTestRig
            .DecryptAes128Gcm(second, subscription.UserAgentKey, subscription.PublicKeyBytes, subscription.AuthBytes)
            .Should()
            .Equal(payload);
    }

    [Theory]
    [InlineData(4078)]
    [InlineData(4079)]
    [InlineData(4080)]
    public void should_set_record_size_strictly_greater_than_encrypted_record_length_at_boundary(int plaintextLength)
    {
        using var subscription = WebPushTestRig.CreateSubscription();
        var parsed = WebPushSubscription.Parse(subscription.Json, "clientIdentifier");
        var plaintext = new byte[plaintextLength];
        Array.Fill(plaintext, (byte)'a');

        var encrypted = WebPushPayloadEncryptor.Encrypt(plaintext, parsed);

        var decrypted = WebPushTestRig.DecryptAes128Gcm(
            encrypted,
            subscription.UserAgentKey,
            subscription.PublicKeyBytes,
            subscription.AuthBytes
        );
        decrypted.Should().Equal(plaintext);
    }

    [Theory]
    [InlineData("AQID", true)]
    [InlineData("AQID==", false)] // bad total length with padding
    [InlineData("AQI=", true)]
    [InlineData("AQ==", true)]
    [InlineData("AQ =", false)] // embedded space
    [InlineData("AQ ID", false)] // embedded space
    [InlineData("AQID ", false)] // trailing space
    [InlineData("AQ+D", false)] // standard base64 char '+'
    [InlineData("AQ/D", false)] // standard base64 char '/'
    [InlineData("A===", false)] // > 2 padding chars
    public void should_validate_base64url_alphabet_strictly(string input, bool expectedValid)
    {
        WebPushBase64Url.TryDecode(input, out _).Should().Be(expectedValid);
    }

    [Theory]
    [InlineData("+/8=", true, new byte[] { 0xFB, 0xFF })]
    [InlineData("+/8", true, new byte[] { 0xFB, 0xFF })]
    [InlineData("-_8=", true, new byte[] { 0xFB, 0xFF })]
    [InlineData("-_8", true, new byte[] { 0xFB, 0xFF })]
    [InlineData("+ /8=", false, new byte[0])]
    [InlineData("+/8 ", false, new byte[0])]
    [InlineData("+/8==", false, new byte[0])]
    [InlineData("+$8=", false, new byte[0])]
    public void should_decode_standard_and_url_base64_tolerantly_while_rejecting_whitespace(
        string input,
        bool expectedValid,
        byte[] expectedBytes
    )
    {
        var ok = WebPushBase64Url.TryDecodeTolerant(input, out var decoded);

        ok.Should().Be(expectedValid);

        if (expectedValid)
        {
            decoded.Should().Equal(expectedBytes);
        }
    }
}
