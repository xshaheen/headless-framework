// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Cloudflare;
using Headless.Testing.Tests;

namespace Tests;

public sealed class CloudflareAccessOptionsValidatorTests : TestBase
{
    [Fact]
    public void should_accept_a_team_domain_and_an_audience_with_the_defaults()
    {
        var options = _Valid();

        _Errors(options).Should().BeEmpty();
        options.AllowCookieFallback.Should().BeFalse();
        options.AllowServiceTokens.Should().BeFalse();
        options.MaxTokenLength.Should().Be(16384);
        options.EffectiveMetadataAddress.Should().Be("https://myteam.cloudflareaccess.com/cdn-cgi/access/certs");
        options.Issuer.Should().Be("https://myteam.cloudflareaccess.com");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://myteam.cloudflareaccess.com")]
    [InlineData("myteam.cloudflareaccess.com:443")]
    [InlineData("myteam.cloudflareaccess.com/cdn-cgi")]
    [InlineData("user@myteam.cloudflareaccess.com")]
    [InlineData("192.0.2.10")]
    [InlineData("[2001:db8::1]")]
    [InlineData("2001:db8::1")]
    [InlineData("my team.cloudflareaccess.com")]
    [InlineData("myteam.cloudflareaccess.com\n")]
    [InlineData("MyTeam.cloudflareaccess.com")]
    [InlineData("localhost")]
    [InlineData("-myteam.cloudflareaccess.com")]
    [InlineData("myteam..cloudflareaccess.com")]
    public void should_reject_a_team_domain_that_is_not_a_lower_case_host_name(string teamDomain)
    {
        // A blank value fails NotEmpty, named 'Team Domain'. Under the stop-at-first-failure cascade an AddHeadless()
        // host sets process-wide, that is its only message; otherwise the host-name rule's message follows it.
        _Errors(_Valid(o => o.TeamDomain = teamDomain))
            .Should()
            .Contain(error =>
                error.Contains("TeamDomain", StringComparison.Ordinal)
                || error.Contains("'Team Domain'", StringComparison.Ordinal)
            );
    }

    [Theory]
    [InlineData("http://certs.example.com/cdn-cgi/access/certs")]
    [InlineData("ftp://certs.example.com/certs")]
    [InlineData("https://user:secret@certs.example.com/certs")]
    [InlineData("/cdn-cgi/access/certs")]
    public void should_reject_a_metadata_address_that_is_not_https_or_loopback_http(string address)
    {
        _Errors(_Valid(o => o.MetadataAddress = address))
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("MetadataAddress");
    }

    [Theory]
    [InlineData("https://certs.example.com/cdn-cgi/access/certs")]
    [InlineData("http://127.0.0.1:5080/certs")]
    [InlineData("http://localhost:5080/certs")]
    public void should_accept_an_https_or_loopback_http_metadata_address(string address)
    {
        _Errors(_Valid(o => o.MetadataAddress = address)).Should().BeEmpty();
    }

    [Fact]
    public void should_reject_no_audience_and_a_blank_audience()
    {
        _Errors(_Valid(o => o.AllowedAudiences = [])).Should().ContainSingle().Which.Should().Contain("at least one");
        _Errors(_Valid(o => o.AllowedAudiences = ["  "]))
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("must not be empty");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData((256 * 1024) + 1)]
    public void should_reject_a_max_token_length_out_of_range(int length)
    {
        _Errors(_Valid(o => o.MaxTokenLength = length)).Should().ContainSingle();
    }

    private static readonly Dictionary<string, Action<CloudflareAccessOptions>> _OutOfRangeTimes = new(
        StringComparer.Ordinal
    )
    {
        { "zero refresh interval", static o => o.JwksAutomaticRefreshInterval = TimeSpan.Zero },
        { "refresh interval under 5 minutes", static o => o.JwksAutomaticRefreshInterval = TimeSpan.FromMinutes(4) },
        { "refresh interval over 30 days", static o => o.JwksAutomaticRefreshInterval = TimeSpan.FromDays(31) },
        { "zero cooldown", static o => o.JwksRefreshCooldown = TimeSpan.Zero },
        { "cooldown over 1 hour", static o => o.JwksRefreshCooldown = TimeSpan.FromHours(2) },
        {
            "cooldown above the refresh interval",
            static o =>
            {
                o.JwksAutomaticRefreshInterval = TimeSpan.FromMinutes(5);
                o.JwksRefreshCooldown = TimeSpan.FromMinutes(10);
            }
        },
        { "negative clock skew", static o => o.ClockSkew = TimeSpan.FromSeconds(-1) },
        { "clock skew over 15 minutes", static o => o.ClockSkew = TimeSpan.FromMinutes(16) },
        { "empty name claim type", static o => o.NameClaimType = "" },
        { "empty role claim type", static o => o.RoleClaimType = "" },
    };

    public static TheoryData<string> OutOfRangeTimes => [.. _OutOfRangeTimes.Keys];

    [Theory]
    [MemberData(nameof(OutOfRangeTimes))]
    public void should_reject_an_out_of_range_setting(string reason)
    {
        var change = _OutOfRangeTimes[reason];
        _Errors(_Valid(change)).Should().NotBeEmpty(reason);
    }

    private static CloudflareAccessOptions _Valid(Action<CloudflareAccessOptions>? change = null)
    {
        var options = new CloudflareAccessOptions
        {
            TeamDomain = "myteam.cloudflareaccess.com",
            AllowedAudiences = ["aud-tag"],
        };
        change?.Invoke(options);

        return options;
    }

    private static List<string> _Errors(CloudflareAccessOptions options) =>
        [.. new CloudflareAccessOptionsValidator().Validate(options).Errors.Select(static error => error.ErrorMessage)];
}
