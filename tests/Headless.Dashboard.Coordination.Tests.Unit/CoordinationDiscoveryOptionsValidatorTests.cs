// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard.Coordination;

namespace Tests;

public sealed class CoordinationDiscoveryOptionsValidatorTests
{
    private readonly CoordinationDiscoveryOptionsValidator _validator = new();

    [Theory]
    [InlineData("https://node-a.internal:5001")]
    [InlineData("https://node-a.internal")]
    [InlineData("http://10.0.0.12:8080")]
    [InlineData("https://node-a.internal:5001/dashboard-host")]
    public void should_accept_valid_advertised_address(string address)
    {
        var options = new CoordinationDiscoveryOptions { AdvertisedAddress = address };

        var result = _validator.Validate(options);

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/relative/path")]
    [InlineData("ftp://node-a.internal:21")]
    [InlineData("https://node-a.internal:5001?foo=bar")]
    [InlineData("https://node-a.internal:5001#section")]
    public void should_reject_invalid_advertised_address(string address)
    {
        var options = new CoordinationDiscoveryOptions { AdvertisedAddress = address };

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(CoordinationDiscoveryOptions.AdvertisedAddress));
    }

    [Fact]
    public void should_reject_empty_endpoint_key()
    {
        var options = new CoordinationDiscoveryOptions
        {
            AdvertisedAddress = "https://node-a.internal:5001",
            EndpointKey = "",
        };

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(CoordinationDiscoveryOptions.EndpointKey));
    }
}
