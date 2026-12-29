// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Cloudflare;
using Headless.Testing.Tests;

namespace Tests;

public sealed class CloudflareProxyOptionsValidatorTests : TestBase
{
    // Fake 32-byte secrets: the validator and the middleware only check length and equality.
    private static readonly string _Secret = new('a', 32);

    [Fact]
    public void should_accept_the_defaults()
    {
        _Errors(new CloudflareProxyOptions()).Should().BeEmpty();
    }

    [Fact]
    public void should_accept_a_complete_configuration()
    {
        var options = new CloudflareProxyOptions
        {
            RejectUnverifiedRequests = true,
            ExcludedPaths = ["/health", "/metrics"],
            BypassNetworks = ["10.0.0.0/8", "fd00::/8"],
            AdditionalTrustedProxies = ["192.168.10.0/24"],
            OriginSecretHeader = "X-Origin-Secret",
            OriginSecrets = [_Secret, _Secret + "-next"],
        };

        _Errors(options).Should().BeEmpty();
    }

    [Fact]
    public void should_require_the_secret_header_and_the_secrets_together()
    {
        _Errors(new CloudflareProxyOptions { OriginSecrets = [_Secret] })
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("OriginSecretHeader is required");

        _Errors(new CloudflareProxyOptions { OriginSecretHeader = "X-Origin-Secret" })
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("OriginSecrets are required");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_a_blank_secret_header(string header)
    {
        _Errors(new CloudflareProxyOptions { OriginSecretHeader = header, OriginSecrets = [_Secret] })
            .Should()
            .Contain(error => error.Contains("must not be empty or whitespace", StringComparison.Ordinal));
    }

    [Fact]
    public void should_reject_a_blank_secret_and_one_under_32_utf8_bytes()
    {
        _Errors(new CloudflareProxyOptions { OriginSecretHeader = "X-Origin-Secret", OriginSecrets = ["   "] })
            .Should()
            .Contain(error => error.Contains("must not be empty or whitespace", StringComparison.Ordinal));

        _Errors(new CloudflareProxyOptions { OriginSecretHeader = "X-Origin-Secret", OriginSecrets = [_Secret[..31]] })
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("at least 32 UTF-8 bytes");
    }

    [Fact]
    public void should_count_a_secret_in_utf8_bytes_not_characters()
    {
        // Sixteen two-byte characters: 16 characters, 32 bytes.
        var secret = new string('é', 16);

        _Errors(new CloudflareProxyOptions { OriginSecretHeader = "X-Origin-Secret", OriginSecrets = [secret] })
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData("health")]
    [InlineData("/")]
    [InlineData("")]
    [InlineData("/health/")]
    [InlineData("//")]
    [InlineData("/health//live")]
    [InlineData("/health?probe=1")]
    [InlineData("/health#top")]
    [InlineData("/health live")]
    public void should_reject_an_invalid_excluded_path(string path)
    {
        _Errors(new CloudflareProxyOptions { ExcludedPaths = [path] })
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("excluded path");
    }

    [Theory]
    [InlineData("10.0.0.1/8")]
    [InlineData("10.0.0.0")]
    [InlineData("not-a-network")]
    [InlineData("10.0.0.0/33")]
    [InlineData("::ffff:10.0.0.0/104")]
    public void should_reject_an_entry_that_is_not_a_network_address(string cidr)
    {
        _Errors(new CloudflareProxyOptions { AdditionalTrustedProxies = [cidr] })
            .Should()
            .Contain(error => error.Contains("not a network address", StringComparison.Ordinal));

        _Errors(new CloudflareProxyOptions { BypassNetworks = [cidr] })
            .Should()
            .Contain(error => error.Contains("not a network address", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    public void should_reject_a_network_that_matches_every_address(string cidr)
    {
        _Errors(new CloudflareProxyOptions { AdditionalTrustedProxies = [cidr] })
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("matches every address");

        _Errors(new CloudflareProxyOptions { BypassNetworks = [cidr] })
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("matches every address");
    }

    [Fact]
    public void should_reject_null_collection_options_without_throwing()
    {
        var originSecretsErrors = _Errors(new CloudflareProxyOptions { OriginSecrets = null! });
        var trustedProxiesErrors = _Errors(new CloudflareProxyOptions { AdditionalTrustedProxies = null! });
        var bypassNetworksErrors = _Errors(new CloudflareProxyOptions { BypassNetworks = null! });

        originSecretsErrors.Should().NotBeEmpty();
        trustedProxiesErrors.Should().NotBeEmpty();
        bypassNetworksErrors.Should().NotBeEmpty();
    }

    private static List<string> _Errors(CloudflareProxyOptions options) =>
        [.. new CloudflareProxyOptionsValidator().Validate(options).Errors.Select(static error => error.ErrorMessage)];
}
