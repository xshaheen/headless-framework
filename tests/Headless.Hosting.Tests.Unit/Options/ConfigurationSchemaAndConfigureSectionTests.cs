// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Options;

public sealed class ConfigurationSchemaAndConfigureSectionTests
{
    [Fact]
    public void should_construct_configuration_schema_attribute_for_class_and_assembly_targets()
    {
        var classAttr = new ConfigurationSchemaAttribute("Headless:Sample")
        {
            AllowNamedSections = true,
            ExclusionPaths = ["Internal"],
        };
        classAttr.Path.Should().Be("Headless:Sample");
        classAttr.Type.Should().BeNull();
        classAttr.AllowNamedSections.Should().BeTrue();
        classAttr.ExclusionPaths.Should().Equal("Internal");

        var assemblyAttr = new ConfigurationSchemaAttribute("Headless:Sample", typeof(TestSectionOptions));
        assemblyAttr.Path.Should().Be("Headless:Sample");
        assemblyAttr.Type.Should().Be(typeof(TestSectionOptions));
        assemblyAttr.AllowNamedSections.Should().BeFalse();
        assemblyAttr.ExclusionPaths.Should().BeNull();
    }

    [Fact]
    public void should_configure_and_validate_options_from_section_path_with_key_aware_errors()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sample:Host"] = "smtp.default.local",
                    ["Headless:Sample:marketing:Host"] = "",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.Configure<TestSectionOptions, TestSectionOptionsValidator>("Headless:Sample");
        services.Configure<TestSectionOptions, TestSectionOptionsValidator>("Headless:Sample:marketing", "marketing");

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<TestSectionOptions>>();

        monitor.CurrentValue.Host.Should().Be("smtp.default.local");

        var act = () => monitor.Get("marketing");
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Message.Should()
            .Contain("Headless:Sample:marketing:Host");
    }

    private sealed class TestSectionOptions
    {
        public string Host { get; set; } = string.Empty;
    }

    private sealed class TestSectionOptionsValidator : AbstractValidator<TestSectionOptions>
    {
        public TestSectionOptionsValidator()
        {
            RuleFor(x => x.Host).NotEmpty();
        }
    }
}
