// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Captcha;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CaptchaAspNetCoreConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_captcha_aspnetcore_schema_contents_defaults_and_payloads()
    {
        CaptchaAspNetCoreOptions.SectionPath.Should().Be("Headless:Captcha:AspNetCore");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Captcha.AspNetCore", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Captcha")
            .GetProperty("properties")
            .GetProperty("AspNetCore")
            .GetProperty("properties");

        props.GetProperty("HeaderName").GetProperty("default").GetString().Should().Be("X-Captcha-Token");
        props.GetProperty("AllowFormToken").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("AllowMultipartFormToken").GetProperty("default").GetBoolean().Should().BeFalse();
        props.GetProperty("MaxFormBodyBytes").GetProperty("default").GetInt32().Should().Be(64 * 1024);
        props.GetProperty("MaxTokenLength").GetProperty("default").GetInt32().Should().Be(4096);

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
                      "AspNetCore": {
                        "HeaderName": "X-Custom-Captcha",
                        "FormFieldNames": [ "captcha-token" ],
                        "AllowFormToken": true,
                        "AllowMultipartFormToken": false,
                        "MaxFormBodyBytes": 32768,
                        "MaxTokenLength": 2048,
                        "DefaultProviderName": "signup"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Captcha": { "AspNetCore": { "HeaderNamee": "X-Captcha" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_captcha_aspnetcore_from_canonical_section_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessCaptchaAspNetCore();

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider
                .GetRequiredService<IOptions<CaptchaAspNetCoreOptions>>()
                .Value.HeaderName.Should()
                .Be(CaptchaAspNetCoreOptions.DefaultHeaderName);
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Captcha:AspNetCore:HeaderName"] = "X-Custom-Captcha",
                    ["Headless:Captcha:AspNetCore:MaxTokenLength"] = "1024",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessCaptchaAspNetCore();

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<CaptchaAspNetCoreOptions>>().Value;
            options.HeaderName.Should().Be("X-Custom-Captcha");
            options.MaxTokenLength.Should().Be(1024);
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Captcha:AspNetCore:MaxTokenLength"] = "0",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessCaptchaAspNetCore();

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<CaptchaAspNetCoreOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Captcha:AspNetCore:MaxTokenLength*");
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
