// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Captcha;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class ReCaptchaConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_recaptcha_schema_contents_defaults_and_payloads()
    {
        ReCaptchaOptions.SectionPath.Should().Be("Headless:Captcha:ReCaptcha");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Captcha.ReCaptcha", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Captcha")
            .GetProperty("properties")
            .GetProperty("ReCaptcha")
            .GetProperty("properties");

        props.GetProperty("VerifyBaseUrl").GetProperty("default").GetString().Should().Be("https://www.google.com/");
        props.GetProperty("MinimumScore").GetProperty("default").GetDouble().Should().Be(0);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Captcha": {
                      "ReCaptcha": {
                        "SiteKey": "site-key",
                        "SiteSecret": "site-secret",
                        "MinimumScore": 0.5,
                        "ExpectedAction": "login",
                        "checkout": {
                          "SiteKey": "checkout-key",
                          "SiteSecret": "checkout-secret"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Captcha": { "ReCaptcha": { "SiteKeyy": "x" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Captcha": { "ReCaptcha": { "checkout": { "SiteKeyy": "x" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_recaptcha_in_isolation_and_report_key_on_validation_error()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Captcha:ReCaptcha:SiteKey"] = "default-key",
                    ["Headless:Captcha:ReCaptcha:SiteSecret"] = "default-secret",
                    ["Headless:Captcha:ReCaptcha:ExpectedAction"] = "default-action",
                    ["Headless:Captcha:ReCaptcha:checkout:SiteKey"] = "checkout-key",
                    ["Headless:Captcha:ReCaptcha:checkout:SiteSecret"] = "checkout-secret",
                    ["Headless:Captcha:ReCaptcha:v2-login:SiteKey"] = "v2-key",
                    ["Headless:Captcha:ReCaptcha:v2-login:SiteSecret"] = "v2-secret",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessCaptcha(captcha =>
            captcha
                .UseReCaptchaV3()
                .AddNamed("checkout", instance => instance.UseReCaptchaV3())
                .AddNamed("v2-login", instance => instance.UseReCaptchaV2())
        );

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<ReCaptchaOptions>>();

        var v3Default = monitor.Get(CaptchaConstants.ReCaptchaV3Provider);
        v3Default.SiteKey.Should().Be("default-key");
        v3Default.ExpectedAction.Should().Be("default-action");

        // Named instances read only their sub-section and never inherit ExpectedAction from default.
        var checkout = monitor.Get("checkout");
        checkout.SiteKey.Should().Be("checkout-key");
        checkout.ExpectedAction.Should().BeNull();

        var v2Named = monitor.Get("v2-login");
        v2Named.SiteKey.Should().Be("v2-key");
        v2Named.ExpectedAction.Should().BeNull();

        // Missing SiteKey reports canonical key.
        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddHeadlessCaptcha(captcha => captcha.UseReCaptchaV2());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () =>
            invalidProvider
                .GetRequiredService<IOptionsMonitor<ReCaptchaOptions>>()
                .Get(CaptchaConstants.ReCaptchaV2Provider);
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Captcha:ReCaptcha:SiteKey*");
    }

    private static string _FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "headless-framework.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository root above '{AppContext.BaseDirectory}'.");
    }
}
