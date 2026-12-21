// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Payments.Paymob.CashOut;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class PaymobCashOutConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_paymob_cashout_schema_contents_defaults_and_payloads()
    {
        PaymobCashOutOptions.SectionPath.Should().Be("Headless:Payments:Paymob:CashOut");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Payments.Paymob.CashOut", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Payments")
            .GetProperty("properties")
            .GetProperty("Paymob")
            .GetProperty("properties")
            .GetProperty("CashOut")
            .GetProperty("properties");

        props.GetProperty("TokenRefreshBuffer").GetProperty("default").GetString().Should().Be("00:10:00");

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
                    "Payments": {
                      "Paymob": {
                        "CashOut": {
                          "ApiBaseUrl": "https://accept.paymob.com/v1/",
                          "UserName": "merchant",
                          "Password": "secret",
                          "ClientId": "client-id",
                          "ClientSecret": "client-secret",
                          "TokenRefreshBuffer": "00:15:00"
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
            .Validate("""{ "Headless": { "Payments": { "Paymob": { "CashOut": { "ClientIdd": "x" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_paymob_cashout_from_canonical_section_and_report_key_on_validation_error()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Payments:Paymob:CashOut:ApiBaseUrl"] = "https://accept.paymob.com/v1/",
                    ["Headless:Payments:Paymob:CashOut:UserName"] = "merchant",
                    ["Headless:Payments:Paymob:CashOut:Password"] = "secret",
                    ["Headless:Payments:Paymob:CashOut:ClientId"] = "client-id",
                    ["Headless:Payments:Paymob:CashOut:ClientSecret"] = "client-secret",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddPaymobCashOut();

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<PaymobCashOutOptions>>().Value;
            options.ApiBaseUrl.Should().Be("https://accept.paymob.com/v1/");
            options.ClientId.Should().Be("client-id");
        }

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddPaymobCashOut();

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<PaymobCashOutOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Payments:Paymob:CashOut:ApiBaseUrl*");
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
