// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Captcha;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class TurnstileConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_turnstile_schema_contents_defaults_and_payloads()
    {
        TurnstileOptions.SectionPath.Should().Be("Headless:Captcha:Turnstile");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Captcha.Turnstile", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Captcha")
            .GetProperty("properties")
            .GetProperty("Turnstile")
            .GetProperty("properties");

        props
            .GetProperty("VerifyBaseUrl")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://challenges.cloudflare.com/");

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
                      "Turnstile": {
                        "SiteKey": "site-key",
                        "SiteSecret": "site-secret",
                        "ExpectedAction": "signup",
                        "login": {
                          "SiteKey": "login-key",
                          "SiteSecret": "login-secret"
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
            .Validate("""{ "Headless": { "Captcha": { "Turnstile": { "SiteKeyy": "x" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Captcha": { "Turnstile": { "login": { "SiteKeyy": "x" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_turnstile_in_isolation_and_report_key_on_validation_error()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Captcha:Turnstile:SiteKey"] = "default-key",
                    ["Headless:Captcha:Turnstile:SiteSecret"] = "default-secret",
                    ["Headless:Captcha:Turnstile:ExpectedAction"] = "signup",
                    ["Headless:Captcha:Turnstile:login:SiteKey"] = "login-key",
                    ["Headless:Captcha:Turnstile:login:SiteSecret"] = "login-secret",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessCaptcha(captcha =>
            captcha.UseTurnstile().AddNamed("login", instance => instance.UseTurnstile())
        );

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<TurnstileOptions>>();

        var defaultOptions = monitor.Get(CaptchaConstants.TurnstileProvider);
        defaultOptions.SiteKey.Should().Be("default-key");
        defaultOptions.ExpectedAction.Should().Be("signup");

        var loginOptions = monitor.Get("login");
        loginOptions.SiteKey.Should().Be("login-key");
        loginOptions.ExpectedAction.Should().BeNull();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddHeadlessCaptcha(captcha => captcha.UseTurnstile());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () =>
            invalidProvider
                .GetRequiredService<IOptionsMonitor<TurnstileOptions>>()
                .Get(CaptchaConstants.TurnstileProvider);
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Captcha:Turnstile:SiteKey*");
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
