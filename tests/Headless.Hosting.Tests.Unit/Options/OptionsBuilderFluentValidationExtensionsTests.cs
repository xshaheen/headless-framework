// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Options;

public sealed class OptionsBuilderFluentValidationExtensionsTests
{
    [Fact]
    public void should_register_valid_options_when_validate_fluent_validation()
    {
        // given
        var serviceCollection = new ServiceCollection();

        serviceCollection.AddSingleton<IValidator<MyOptions>, MyOptionsValidator>();

        serviceCollection.AddOptions<MyOptions>().ValidateFluentValidation();

        // when
        serviceCollection.Configure<MyOptions>(options => options.PropertyName = "Test");

        var serviceProvider = serviceCollection.BuildServiceProvider();
        var result = serviceProvider.GetRequiredService<IOptions<MyOptions>>();

        // then
        result.Value.PropertyName.Should().Be("Test");
    }

    [Fact]
    public void should_fail_for_invalid_options_when_validate_fluent_validation()
    {
        // given
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddScoped<IValidator<MyOptions>, MyOptionsValidator>();

        serviceCollection.AddOptions<MyOptions>().ValidateFluentValidation();

        // when
        serviceCollection.Configure<MyOptions>(options => options.PropertyName = null);

        var serviceProvider = serviceCollection.BuildServiceProvider();
        var result = serviceProvider.GetRequiredService<IOptions<MyOptions>>();

        // then
        var assertions = result.Invoking(r => r.Value).Should().Throw<OptionsValidationException>();
        assertions.And.OptionsType.Should().Be<MyOptions>();
        assertions.And.Failures.Should().ContainSingle("Property MyOptions.PropertyName: Name is required.");
        assertions.And.Message.Should().Be("Property MyOptions.PropertyName: Name is required.");
    }

    [Fact]
    public void should_name_configuration_key_when_bound_from_configuration_section()
    {
        // given
        var config = _BuildConfig(("Sms:Twilio:PropertyName", ""));
        var services = new ServiceCollection();
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("Sms:Twilio"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        var assertions = act.Should().Throw<OptionsValidationException>();
        assertions.And.Failures.Should().ContainSingle("Property Sms:Twilio:PropertyName: Name is required.");
    }

    [Fact]
    public void should_name_configuration_key_when_using_configure_with_validate_fluent_validation()
    {
        // given
        var config = _BuildConfig(("App:Mail:PropertyName", ""));
        var services = new ServiceCollection();
        services.AddSingleton<IValidator<MyOptions>, MyOptionsValidator>();
        services.ConfigureWithValidateFluentValidation<MyOptions>(config.GetSection("App:Mail"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property App:Mail:PropertyName: Name is required.");
    }

    [Fact]
    public void should_name_distinct_configuration_keys_for_named_instances()
    {
        // given
        var config = _BuildConfig(("Sms:Primary:PropertyName", "valid"), ("Sms:Fallback:PropertyName", ""));
        var services = new ServiceCollection();
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("Sms:Primary"), name: "primary");
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("Sms:Fallback"), name: "fallback");

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<MyOptions>>();

        // when & then
        monitor.Get("primary").PropertyName.Should().Be("valid");

        var act = () => monitor.Get("fallback");
        var ex = act.Should().Throw<OptionsValidationException>().Which;
        ex.Message.Should().Contain("Sms:Fallback:PropertyName").And.NotContain("Sms:Primary");
    }

    [Fact]
    public void should_isolate_configuration_keys_across_hosts_in_same_process()
    {
        // given
        var configA = _BuildConfig(("HostA:Section:PropertyName", ""));
        var configB = _BuildConfig(("HostB:Section:PropertyName", ""));

        var servicesA = new ServiceCollection();
        servicesA.Configure<MyOptions, MyOptionsValidator>(configA.GetSection("HostA:Section"));

        var servicesB = new ServiceCollection();
        servicesB.Configure<MyOptions, MyOptionsValidator>(configB.GetSection("HostB:Section"));

        using var providerA = servicesA.BuildServiceProvider();
        using var providerB = servicesB.BuildServiceProvider();

        // when & then
        providerA
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*HostA:Section:PropertyName*")
            .Which.Message.Should()
            .NotContain("HostB");

        providerB
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*HostB:Section:PropertyName*")
            .Which.Message.Should()
            .NotContain("HostA");
    }

    [Fact]
    public void should_use_last_registered_section_path_when_bound_more_than_once()
    {
        // given
        var config = _BuildConfig(("First:Section:PropertyName", "valid"), ("Second:Section:PropertyName", ""));
        var services = new ServiceCollection();
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("First:Section"));
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("Second:Section"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Second:Section:PropertyName*")
            .Which.Message.Should()
            .NotContain("First:Section");
    }

    [Fact]
    public void should_keep_configuration_key_when_combined_with_delegate_configuration()
    {
        // given
        var config = _BuildConfig(("Sms:Twilio:PropertyName", "valid"));
        var services = new ServiceCollection();
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("Sms:Twilio"));
        services.Configure<MyOptions>(options => options.PropertyName = "");

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property Sms:Twilio:PropertyName: Name is required.");
    }

    [Fact]
    public void should_keep_type_and_property_name_when_bound_from_root_configuration_or_empty_section()
    {
        // given
        var rootConfig = _BuildConfig(("PropertyName", ""));

        var rootServices = new ServiceCollection();
        rootServices.Configure<MyOptions, MyOptionsValidator>(rootConfig);

        var emptySectionServices = new ServiceCollection();
        emptySectionServices.Configure<MyOptions, MyOptionsValidator>(rootConfig.GetSection(""));

        using var rootProvider = rootServices.BuildServiceProvider();
        using var emptySectionProvider = emptySectionServices.BuildServiceProvider();

        // when & then
        rootProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property MyOptions.PropertyName: Name is required.");

        emptySectionProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property MyOptions.PropertyName: Name is required.");
    }

    [Fact]
    public void should_map_nested_indexed_root_dictionary_and_composite_property_paths()
    {
        // given
        var config = _BuildConfig(
            ("App:Service:Nested:Url", ""),
            ("App:Service:Endpoints:0:Url", ""),
            ("App:Service:Tags:0", "ok"),
            ("App:Service:Tags:1", ""),
            ("App:Service:Purposes:login", "0")
        );
        var services = new ServiceCollection();
        services.Configure<ComplexOptions, ComplexOptionsValidator>(config.GetSection("App:Service"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<ComplexOptions>>().Value;

        // then
        var failures = act.Should().Throw<OptionsValidationException>().Which.Failures;
        failures.Should().Contain("Property App:Service:Nested:Url: Nested url required.");
        failures.Should().Contain("Property App:Service:Endpoints:0:Url: Endpoint url required.");
        failures.Should().Contain("Property App:Service:Tags:1: Tag required.");
        failures.Should().Contain("Property App:Service: Root invalid.");
        failures.Should().Contain("Property App:Service (Purposes[0].Value): Purpose value must be positive.");
        failures.Should().Contain("Property App:Service (A + B): Composite invalid.");
    }

    [Theory]
    [InlineData("App:Service", "Dict[0].Key", "App:Service (Dict[0].Key)")]
    [InlineData("App:Service", "Dict[0].Value.Url", "App:Service (Dict[0].Value.Url)")]
    [InlineData("App:Service", "Items[abc].Url", "App:Service (Items[abc].Url)")]
    [InlineData("App:Service", "Items[0", "App:Service (Items[0)")]
    [InlineData("App:Service", "Trailing.", "App:Service (Trailing.)")]
    [InlineData("App:Service", ".Leading", "App:Service (.Leading)")]
    [InlineData("App:Service", "A..B", "App:Service (A..B)")]
    [InlineData("App:Service", "Items[0]Extra", "App:Service (Items[0]Extra)")]
    [InlineData("App:Service", "   ", "App:Service")]
    [InlineData("App:Service", "Endpoints[0].KeyName", "App:Service:Endpoints:0:KeyName")]
    [InlineData("App:Service", "Endpoints[0].ValueType", "App:Service:Endpoints:0:ValueType")]
    public void should_format_unmappable_and_boundary_property_paths(
        string sectionPath,
        string propertyName,
        string expected
    )
    {
        // when
        var actual = OptionsConfigurationKeyFormatter.Format(sectionPath, nameof(MyOptions), propertyName);

        // then
        actual.Should().Be(expected);
    }

    [Fact]
    public void should_omit_trailing_dot_for_delegate_only_root_rule()
    {
        // given
        var services = new ServiceCollection();
        services.Configure<RootOnlyOptions, RootOnlyOptionsValidator>(static _ => { });

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<RootOnlyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property RootOnlyOptions: Root invalid.");
    }

    [Fact]
    public void should_name_configuration_key_regardless_of_registration_order()
    {
        // given: track before validator registration
        var config = _BuildConfig(("Order:Before:PropertyName", ""));
        var beforeServices = new ServiceCollection();
        beforeServices.TrackOptionsConfigurationSection<MyOptions>(config.GetSection("Order:Before"));
        beforeServices.AddOptions<MyOptions, MyOptionsValidator>().Bind(config.GetSection("Order:Before"));

        // given: validator registration before track
        var afterConfig = _BuildConfig(("Order:After:PropertyName", ""));
        var afterServices = new ServiceCollection();
        afterServices
            .AddOptions<MyOptions, MyOptionsValidator>()
            .Bind(afterConfig.GetSection("Order:After"))
            .TrackConfigurationSection(afterConfig.GetSection("Order:After"));

        using var beforeProvider = beforeServices.BuildServiceProvider();
        using var afterProvider = afterServices.BuildServiceProvider();

        // when & then
        beforeProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property Order:Before:PropertyName: Name is required.");

        afterProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property Order:After:PropertyName: Name is required.");
    }

    private static IConfigurationRoot _BuildConfig(params (string Key, string? Value)[] entries)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(static e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();
    }

    #region Helper Classes

    private sealed class MyOptions
    {
        public string? PropertyName { get; set; }
    }

    private sealed class RootOnlyOptions;

    private sealed class ComplexOptions
    {
        public NestedOptions Nested { get; set; } = new();

        public List<NestedOptions> Endpoints { get; set; } = [];

        public List<string> Tags { get; set; } = [];

        public Dictionary<string, int> Purposes { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class NestedOptions
    {
        public string? Url { get; set; }
    }

    #endregion

    #region Helper Validators

    private sealed class MyOptionsValidator : AbstractValidator<MyOptions>
    {
        public MyOptionsValidator()
        {
            RuleFor(x => x.PropertyName).NotEmpty().WithMessage("Name is required.");
        }
    }

    private sealed class RootOnlyOptionsValidator : AbstractValidator<RootOnlyOptions>
    {
        public RootOnlyOptionsValidator()
        {
            RuleFor(x => x).Must(static _ => false).WithMessage("Root invalid.");
        }
    }

    private sealed class ComplexOptionsValidator : AbstractValidator<ComplexOptions>
    {
        public ComplexOptionsValidator()
        {
            RuleFor(x => x.Nested.Url).NotEmpty().WithMessage("Nested url required.");
            RuleForEach(x => x.Endpoints)
                .ChildRules(endpoint => endpoint.RuleFor(e => e.Url).NotEmpty().WithMessage("Endpoint url required."));
            RuleForEach(x => x.Tags).NotEmpty().WithMessage("Tag required.");
            RuleFor(x => x).Must(static _ => false).WithMessage("Root invalid.");
            RuleForEach(x => x.Purposes)
                .ChildRules(pair =>
                    pair.RuleFor(p => p.Value).GreaterThan(0).WithMessage("Purpose value must be positive.")
                );
            RuleFor(x => x).Must(static _ => false).OverridePropertyName("A + B").WithMessage("Composite invalid.");
        }
    }

    #endregion
}
