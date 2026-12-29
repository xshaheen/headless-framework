// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs.CloudflareR2;
using Headless.Testing.Tests;

namespace Tests;

public sealed class R2BlobStorageOptionsTests : TestBase
{
    [Fact]
    public void default_jurisdiction_uses_global_endpoint()
    {
        var options = new R2BlobStorageOptions { AccountId = "acc123" };

        options.GetEffectiveEndpointUrl().Should().Be("https://acc123.r2.cloudflarestorage.com");
    }

    [Fact]
    public void eu_jurisdiction_uses_eu_endpoint()
    {
        var options = new R2BlobStorageOptions { AccountId = "acc123", Jurisdiction = R2Jurisdiction.EuropeanUnion };

        options.GetEffectiveEndpointUrl().Should().Be("https://acc123.eu.r2.cloudflarestorage.com");
    }

    [Fact]
    public void fedramp_jurisdiction_uses_fedramp_endpoint()
    {
        var options = new R2BlobStorageOptions { AccountId = "acc123", Jurisdiction = R2Jurisdiction.FedRamp };

        options.GetEffectiveEndpointUrl().Should().Be("https://acc123.fedramp.r2.cloudflarestorage.com");
    }

    [Fact]
    public void explicit_endpoint_url_overrides_jurisdiction()
    {
        var options = new R2BlobStorageOptions
        {
            AccountId = "acc123",
            Jurisdiction = R2Jurisdiction.EuropeanUnion,
            EndpointUrl = "https://{0}.custom.example.com",
        };

        options.GetEffectiveEndpointUrl().Should().Be("https://acc123.custom.example.com");
    }

    [Fact]
    public void default_options_preserve_ninety_day_cache_control_and_null_health_check()
    {
        var options = new R2BlobStorageOptions();

        options.CacheControl.Should().Be("must-revalidate, max-age=7776000");
        options.HealthCheckContainerName.Should().BeNull();
        options.PublicContainerBaseUrls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("http://{0}:9000", "localhost", true)]
    [InlineData("http://{0}:9000", "storage.example.com", false)]
    [InlineData("http://localhost.example.com", "account", false)]
    [InlineData("http://127.0.0.1@remote.example.com", "account", false)]
    [InlineData("http://10.0.0.1:9000", "account", false)]
    [InlineData("ftp://localhost", "account", false)]
    [InlineData("relative", "account", false)]
    public void validator_checks_the_effective_endpoint(string endpoint, string account, bool valid)
    {
        var options = new R2BlobStorageOptions
        {
            AccountId = account,
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            EndpointUrl = endpoint,
        };

        var result = new R2BlobStorageOptionsValidator().Validate(options);
        result.IsValid.Should().Be(valid);
        if (!valid)
        {
            result
                .Errors.Should()
                .ContainSingle(error => error.PropertyName == nameof(R2BlobStorageOptions.EndpointUrl));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../assets")]
    [InlineData("bad\nname")]
    public void validator_rejects_invalid_health_check_container_name(string containerName)
    {
        var options = new R2BlobStorageOptions
        {
            AccountId = "acc123",
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            HealthCheckContainerName = containerName,
        };

        new R2BlobStorageOptionsValidator().Validate(options).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("", "https://cdn.example.com")]
    [InlineData("   ", "https://cdn.example.com")]
    [InlineData("assets", "http://cdn.example.com")]
    [InlineData("assets", "/relative")]
    [InlineData("assets", "https://cdn.example.com?q=1")]
    [InlineData("assets", "https://cdn.example.com#frag")]
    public void validator_rejects_invalid_public_container_base_urls(string container, string baseUrl)
    {
        var options = new R2BlobStorageOptions
        {
            AccountId = "acc123",
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            PublicContainerBaseUrls = new Dictionary<string, string>(StringComparer.Ordinal) { [container] = baseUrl },
        };

        new R2BlobStorageOptionsValidator().Validate(options).IsValid.Should().BeFalse();
    }

    [Fact]
    public void validator_rejects_r2_colliding_normalized_container_keys()
    {
        // R2 strips dots, so "my.assets" and "myassets" normalize to the same bucket.
        var options = new R2BlobStorageOptions
        {
            AccountId = "acc123",
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            PublicContainerBaseUrls = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["my.assets"] = "https://cdn-a.example.com",
                ["myassets"] = "https://cdn-b.example.com",
            },
        };

        new R2BlobStorageOptionsValidator().Validate(options).IsValid.Should().BeFalse();
    }

    [Fact]
    public void validator_rejects_undefined_jurisdiction()
    {
        var options = new R2BlobStorageOptions
        {
            AccountId = "acc123",
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            Jurisdiction = (R2Jurisdiction)99,
        };

        var result = new R2BlobStorageOptionsValidator().Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(error => error.PropertyName == nameof(R2BlobStorageOptions.Jurisdiction));
    }
}
