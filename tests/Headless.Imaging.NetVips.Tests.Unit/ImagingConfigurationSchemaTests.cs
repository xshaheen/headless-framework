// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Imaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class ImagingConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_imaging_and_netvips_schema_contents_defaults_and_payloads()
    {
        ImagingOptions.SectionPath.Should().Be("Headless:Imaging");
        NetVipsOptions.SectionPath.Should().Be("Headless:Imaging:NetVips");

        var imagingSchemaPath = Path.Combine(_RepoRoot, "src", "Headless.Imaging", "ConfigurationSchema.json");
        var netVipsSchemaPath = Path.Combine(_RepoRoot, "src", "Headless.Imaging.NetVips", "ConfigurationSchema.json");
        File.Exists(imagingSchemaPath).Should().BeTrue();
        File.Exists(netVipsSchemaPath).Should().BeTrue();

        var imagingJson = await File.ReadAllTextAsync(imagingSchemaPath, TestContext.Current.CancellationToken);
        var netVipsJson = await File.ReadAllTextAsync(netVipsSchemaPath, TestContext.Current.CancellationToken);

        using (var imagingDoc = JsonDocument.Parse(imagingJson))
        {
            var props = imagingDoc
                .RootElement.GetProperty("properties")
                .GetProperty("Headless")
                .GetProperty("properties")
                .GetProperty("Imaging")
                .GetProperty("properties");

            props.GetProperty("DefaultResizeMode").GetProperty("default").GetString().Should().Be("None");
            props.GetProperty("MaxInputBytes").GetProperty("default").GetInt64().Should().Be(64 * 1024 * 1024);

            foreach (var property in props.EnumerateObject())
            {
                property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
            }
        }

        using (var netVipsDoc = JsonDocument.Parse(netVipsJson))
        {
            var props = netVipsDoc
                .RootElement.GetProperty("properties")
                .GetProperty("Headless")
                .GetProperty("properties")
                .GetProperty("Imaging")
                .GetProperty("properties")
                .GetProperty("NetVips")
                .GetProperty("properties");

            props.GetProperty("JpegQuality").GetProperty("default").GetInt32().Should().Be(75);
            props.GetProperty("WebpQuality").GetProperty("default").GetInt32().Should().Be(75);
            props.GetProperty("AvifQuality").GetProperty("default").GetInt32().Should().Be(50);
            props.GetProperty("PngCompressionLevel").GetProperty("default").GetInt32().Should().Be(9);
            props.GetProperty("StripMetadata").GetProperty("default").GetBoolean().Should().BeTrue();
            props.GetProperty("ChromaSubsampling").GetProperty("default").GetString().Should().Be("Auto");
            props.GetProperty("CropFocus").GetProperty("default").GetString().Should().Be("Center");

            foreach (var property in props.EnumerateObject())
            {
                property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
            }
        }

        var imagingSchema = await JsonSchema.FromJsonAsync(imagingJson, TestContext.Current.CancellationToken);
        imagingSchema
            .Validate("""{ "Headless": { "Imaging": { "DefaultResizeMode": "Crop", "MaxInputBytes": 1048576 } } }""")
            .Should()
            .BeEmpty();
        imagingSchema
            .Validate("""{ "Headless": { "Imaging": { "DefaultResizeMode": "Unknown" } } }""")
            .Should()
            .NotBeEmpty();
        imagingSchema.Validate("""{ "Headless": { "Imaging": { "MaxInputBytess": 1024 } } }""").Should().NotBeEmpty();

        var netVipsSchema = await JsonSchema.FromJsonAsync(netVipsJson, TestContext.Current.CancellationToken);
        netVipsSchema
            .Validate(
                """
                {
                  "Headless": {
                    "Imaging": {
                      "NetVips": {
                        "JpegQuality": 85,
                        "JpegProgressive": true,
                        "ChromaSubsampling": "Off",
                        "CropFocus": "Attention"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();
        netVipsSchema
            .Validate("""{ "Headless": { "Imaging": { "NetVips": { "CropFocus": "Invalid" } } } }""")
            .Should()
            .NotBeEmpty();
        netVipsSchema
            .Validate("""{ "Headless": { "Imaging": { "NetVips": { "JpegQualityy": 85 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_imaging_and_netvips_from_canonical_sections_and_work_on_bare_di()
    {
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessImaging(imaging => imaging.UseNetVips());

        using (var bareProvider = bareServices.BuildServiceProvider())
        {
            bareProvider.GetRequiredService<IOptions<NetVipsOptions>>().Value.JpegQuality.Should().Be(75);
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Imaging:DefaultResizeMode"] = "Crop",
                    ["Headless:Imaging:MaxInputBytes"] = "1048576",
                    ["Headless:Imaging:NetVips:JpegQuality"] = "90",
                    ["Headless:Imaging:NetVips:CropFocus"] = "Attention",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessImaging(imaging => imaging.Configure().UseNetVips());

        using (var provider = services.BuildServiceProvider())
        {
            var imagingOptions = provider.GetRequiredService<IOptions<ImagingOptions>>().Value;
            imagingOptions.DefaultResizeMode.Should().Be(ImageResizeMode.Crop);
            imagingOptions.MaxInputBytes.Should().Be(1048576);

            var netVipsOptions = provider.GetRequiredService<IOptions<NetVipsOptions>>().Value;
            netVipsOptions.JpegQuality.Should().Be(90);
            netVipsOptions.CropFocus.Should().Be(NetVipsCropFocus.Attention);
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Imaging:MaxInputBytes"] = "0",
                    ["Headless:Imaging:NetVips:JpegQuality"] = "200",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessImaging(imaging => imaging.Configure().UseNetVips());

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var imagingAct = () => invalidProvider.GetRequiredService<IOptions<ImagingOptions>>().Value;
        imagingAct.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Imaging:MaxInputBytes*");

        var netVipsAct = () => invalidProvider.GetRequiredService<IOptions<NetVipsOptions>>().Value;
        netVipsAct.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Imaging:NetVips:JpegQuality*");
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
