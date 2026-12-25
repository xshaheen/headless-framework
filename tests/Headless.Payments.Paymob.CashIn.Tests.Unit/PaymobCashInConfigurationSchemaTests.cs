// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Payments.Paymob.CashIn;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class PaymobCashInConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_paymob_cashin_schema_contents_defaults_and_payloads()
    {
        PaymobCashInOptions.SectionPath.Should().Be("Headless:Payments:Paymob:CashIn");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Payments.Paymob.CashIn", "ConfigurationSchema.json");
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
            .GetProperty("CashIn")
            .GetProperty("properties");

        props.GetProperty("PaymentKeyLifetime").GetProperty("default").GetString().Should().Be("01:00:00");
        props.GetProperty("TokenRefreshBuffer").GetProperty("default").GetString().Should().Be("00:55:00");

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
                        "CashIn": {
                          "ApiKey": "api-key",
                          "Hmac": "hmac-secret",
                          "SecretKey": "secret-key",
                          "PaymentKeyLifetime": "00:30:00",
                          "TokenRefreshBuffer": "00:50:00"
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
            .Validate("""{ "Headless": { "Payments": { "Paymob": { "CashIn": { "ApiKeyy": "x" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_paymob_cashin_from_canonical_section_and_report_key_on_validation_error()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Payments:Paymob:CashIn:ApiKey"] = "api-key",
                    ["Headless:Payments:Paymob:CashIn:Hmac"] = "hmac-secret",
                    ["Headless:Payments:Paymob:CashIn:SecretKey"] = "secret-key",
                    ["Headless:Payments:Paymob:CashIn:PaymentKeyLifetime"] = "00:30:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddPaymobCashIn();

        using (var provider = services.BuildServiceProvider())
        {
            var options = provider.GetRequiredService<IOptions<PaymobCashInOptions>>().Value;
            options.ApiKey.Should().Be("api-key");
            options.PaymentKeyLifetime.Should().Be(TimeSpan.FromMinutes(30));
        }

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        invalidServices.AddPaymobCashIn();

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<PaymobCashInOptions>>().Value;
        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Payments:Paymob:CashIn:ApiKey*");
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
