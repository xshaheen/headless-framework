// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using FluentValidation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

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
    public void should_include_instance_name_for_named_delegate_only_options()
    {
        // given
        var services = new ServiceCollection();
        services.Configure<MyOptions, MyOptionsValidator>(options => options.PropertyName = "", name: "fallback");
        services.Configure<RootOnlyOptions, RootOnlyOptionsValidator>(static _ => { }, name: "fallback");

        using var provider = services.BuildServiceProvider();

        // when & then
        provider
            .Invoking(p => p.GetRequiredService<IOptionsMonitor<MyOptions>>().Get("fallback"))
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property MyOptions[fallback].PropertyName: Name is required.");

        provider
            .Invoking(p => p.GetRequiredService<IOptionsMonitor<RootOnlyOptions>>().Get("fallback"))
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property RootOnlyOptions[fallback]: Root invalid.");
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
        assertions
            .And.Failures.Should()
            .ContainSingle("Configuration key 'Sms:Twilio:PropertyName': Name is required.");
    }

    [Fact]
    public void should_report_missing_key_and_environment_variable_hint_when_key_is_not_set()
    {
        // given
        var config = _BuildConfig(("Sms:Twilio:Other", "value"));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("Sms:Twilio"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(
                "Configuration key 'Sms:Twilio:PropertyName' (not set; env: Sms__Twilio__PropertyName): Name is required."
            );
    }

    [Fact]
    public void should_report_json_file_source_provenance_when_key_comes_from_json_provider()
    {
        // given
        var fileProvider = new InMemoryFileProvider(
            "appsettings.Development.json",
            """{"Sms":{"Twilio":{"PropertyName":""}}}"""
        );
        var config = new ConfigurationBuilder()
            .AddJsonFile(fileProvider, "appsettings.Development.json", optional: false, reloadOnChange: false)
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("Sms:Twilio"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(
                "Configuration key 'Sms:Twilio:PropertyName' (from appsettings.Development.json): Name is required."
            );
    }

    [Fact]
    public void should_report_environment_variable_source_provenance_with_prefix()
    {
        // given
        var envProvider = new EnvironmentVariablesConfigurationProvider("MYAPP_");
        envProvider.Set("Sms:Twilio:PropertyName", "");
        var config = new ConfigurationRoot([envProvider]);
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.Configure<MyOptions, MyOptionsValidator>(config.GetSection("Sms:Twilio"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(
                "Configuration key 'Sms:Twilio:PropertyName' (from environment variable MYAPP_Sms__Twilio__PropertyName): Name is required."
            );
    }

    [Fact]
    public void should_report_command_line_and_in_memory_source_provenance()
    {
        // given
        var cliConfig = new ConfigurationBuilder().AddCommandLine(["--Sms:Twilio:PropertyName="]).Build();
        var cliServices = new ServiceCollection();
        cliServices.AddSingleton<IConfiguration>(cliConfig);
        cliServices.Configure<MyOptions, MyOptionsValidator>(cliConfig.GetSection("Sms:Twilio"));

        var memConfig = _BuildConfig(("Sms:Twilio:PropertyName", ""));
        var memServices = new ServiceCollection();
        memServices.AddSingleton<IConfiguration>(memConfig);
        memServices.Configure<MyOptions, MyOptionsValidator>(memConfig.GetSection("Sms:Twilio"));

        using var cliProvider = cliServices.BuildServiceProvider();
        using var memProvider = memServices.BuildServiceProvider();

        // when & then
        cliProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Configuration key 'Sms:Twilio:PropertyName' (from command line): Name is required.");

        memProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(
                "Configuration key 'Sms:Twilio:PropertyName' (from in-memory configuration): Name is required."
            );
    }

    [Fact]
    public void should_report_chained_and_custom_provider_source_provenance()
    {
        // given: chained configuration provider
        var inner = _BuildConfig(("Sms:Twilio:PropertyName", ""));
        var chainedConfig = new ConfigurationBuilder().AddConfiguration(inner).Build();
        var chainedServices = new ServiceCollection();
        chainedServices.AddSingleton<IConfiguration>(chainedConfig);
        chainedServices.Configure<MyOptions, MyOptionsValidator>(chainedConfig.GetSection("Sms:Twilio"));

        // given: custom provider with and without custom ToString
        var namedCustom = new CustomConfigurationProvider("Vault secret store");
        namedCustom.Set("Sms:Twilio:PropertyName", "");
        var namedCustomConfig = new ConfigurationRoot([namedCustom]);
        var namedCustomServices = new ServiceCollection();
        namedCustomServices.AddSingleton<IConfiguration>(namedCustomConfig);
        namedCustomServices.Configure<MyOptions, MyOptionsValidator>(namedCustomConfig.GetSection("Sms:Twilio"));

        var defaultToStringCustom = new CustomConfigurationProvider(description: null);
        defaultToStringCustom.Set("Sms:Twilio:PropertyName", "");
        var defaultCustomConfig = new ConfigurationRoot([defaultToStringCustom]);
        var defaultCustomServices = new ServiceCollection();
        defaultCustomServices.AddSingleton<IConfiguration>(defaultCustomConfig);
        defaultCustomServices.Configure<MyOptions, MyOptionsValidator>(defaultCustomConfig.GetSection("Sms:Twilio"));

        using var chainedProvider = chainedServices.BuildServiceProvider();
        using var namedCustomProvider = namedCustomServices.BuildServiceProvider();
        using var defaultCustomProvider = defaultCustomServices.BuildServiceProvider();

        // when & then
        chainedProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(
                "Configuration key 'Sms:Twilio:PropertyName' (from chained configuration): Name is required."
            );

        namedCustomProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Configuration key 'Sms:Twilio:PropertyName' (from Vault secret store): Name is required.");

        defaultCustomProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(
                "Configuration key 'Sms:Twilio:PropertyName' (from CustomConfigurationProvider): Name is required."
            );
    }

    [Fact]
    public void should_not_report_not_set_when_collection_property_has_configured_children()
    {
        // given
        var config = _BuildConfig(("App:Service:Tags:0", "only-one"));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.Configure<CollectionOptions, CollectionOptionsValidator>(config.GetSection("App:Service"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<CollectionOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Configuration key 'App:Service:Tags': Need at least two tags.");
    }

    [Fact]
    public void should_not_misattribute_provider_when_standalone_section_differs_from_di_configuration()
    {
        // given
        var diConfig = new ConfigurationBuilder().AddCommandLine(["--Sms:Twilio:PropertyName=from-cli"]).Build();
        var standaloneConfig = _BuildConfig(("Sms:Twilio:PropertyName", ""));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(diConfig);
        services.Configure<MyOptions, MyOptionsValidator>(standaloneConfig.GetSection("Sms:Twilio"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Configuration key 'Sms:Twilio:PropertyName': Name is required.");
    }

    [Fact]
    public void should_bind_and_track_section_by_path_string()
    {
        // given
        var config = _BuildConfig(("Sms:Twilio:Other", "value"));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddOptions<MyOptions, MyOptionsValidator>().BindSection("Sms:Twilio");

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(
                "Configuration key 'Sms:Twilio:PropertyName' (not set; env: Sms__Twilio__PropertyName): Name is required."
            );
    }

    [Fact]
    public void should_bind_and_track_options_via_atomic_service_collection_helpers()
    {
        // given: deferred BindOptions<TOptions> with explicit instance name
        var namedConfig = _BuildConfig(("App:Bound:PropertyName", ""));
        var namedServices = new ServiceCollection();
        namedServices.AddOptions<MyOptions, MyOptionsValidator>("secondary");
        namedServices.BindOptions<MyOptions>(namedConfig.GetSection("App:Bound"), name: "secondary");

        // given: eager BindOptions(instance, config)
        var eagerConfig = _BuildConfig(("App:Eager:PropertyName", ""));
        var eagerInstance = new MyOptions { PropertyName = "initial" };
        var eagerServices = new ServiceCollection();
        eagerServices.AddOptions<MyOptions, MyOptionsValidator>();
        eagerServices.BindOptions(eagerInstance, eagerConfig.GetSection("App:Eager"));
        eagerServices.Configure<MyOptions>(o => o.PropertyName = eagerInstance.PropertyName);

        using var namedProvider = namedServices.BuildServiceProvider();
        using var eagerProvider = eagerServices.BuildServiceProvider();

        // when & then
        eagerInstance.PropertyName.Should().Be("");

        namedProvider
            .Invoking(p => p.GetRequiredService<IOptionsMonitor<MyOptions>>().Get("secondary"))
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Configuration key 'App:Bound:PropertyName' (instance 'secondary'): Name is required.");

        eagerProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Configuration key 'App:Eager:PropertyName': Name is required.");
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
            .ContainSingle("Configuration key 'App:Mail:PropertyName': Name is required.");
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
        ex.Failures.Should()
            .ContainSingle("Configuration key 'Sms:Fallback:PropertyName' (instance 'fallback'): Name is required.");
        ex.Message.Should().NotContain("Sms:Primary");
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
            .ContainSingle("Configuration key 'Sms:Twilio:PropertyName': Name is required.");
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
            ("App:Service:Purposes:login", "0"),
            ("App:Service:Keys:v1", "")
        );
        var services = new ServiceCollection();
        services.Configure<ComplexOptions, ComplexOptionsValidator>(config.GetSection("App:Service"));

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<ComplexOptions>>().Value;

        // then
        var failures = act.Should().Throw<OptionsValidationException>().Which.Failures;
        failures.Should().Contain("Configuration key 'App:Service:Nested:Url': Nested url required.");
        failures.Should().Contain("Configuration key 'App:Service:Endpoints:0:Url': Endpoint url required.");
        failures.Should().Contain("Configuration key 'App:Service:Tags:1': Tag required.");
        failures.Should().Contain("Configuration section 'App:Service': Root invalid.");
        failures
            .Should()
            .Contain("Configuration section 'App:Service' (Purposes[0].Value): Purpose value must be positive.");
        failures.Should().Contain("Configuration section 'App:Service' (Keys[0]): Key value required.");
        failures.Should().Contain("Configuration section 'App:Service' (A + B): Composite invalid.");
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

        // given: validator registration before track via path string
        var afterConfig = _BuildConfig(("Order:After:PropertyName", ""));
        var afterServices = new ServiceCollection();
        afterServices.AddSingleton<IConfiguration>(afterConfig);
        afterServices
            .AddOptions<MyOptions, MyOptionsValidator>()
            .BindConfiguration("Order:After")
            .TrackConfigurationSection("Order:After");

        using var beforeProvider = beforeServices.BuildServiceProvider();
        using var afterProvider = afterServices.BuildServiceProvider();

        // when & then
        beforeProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Configuration key 'Order:Before:PropertyName': Name is required.");

        afterProvider
            .Invoking(p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle(
                "Configuration key 'Order:After:PropertyName' (from in-memory configuration): Name is required."
            );
    }

    [Fact]
    public void should_run_all_validators_registered_with_add_option_validator()
    {
        // given
        var services = new ServiceCollection();
        services
            .AddOptionValidator<MyOptions, MyOptionsValidator>()
            .AddOptionValidator<MyOptions, MinLengthOptionsValidator>();
        services.AddOptions<MyOptions>().Configure(static o => o.PropertyName = "").ValidateFluentValidation();

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        var failures = act.Should().Throw<OptionsValidationException>().Which.Failures;
        failures.Should().Contain("Property MyOptions.PropertyName: Name is required.");
        failures.Should().Contain("Property MyOptions.PropertyName: Name must be at least 3 characters.");
    }

    [Fact]
    public void should_run_both_validators_without_duplicates_when_add_options_is_called_with_two_validators()
    {
        // given
        var services = new ServiceCollection();
        services.AddOptions<MyOptions, MyOptionsValidator>();
        services.AddOptions<MyOptions, MinLengthOptionsValidator>();
        services.Configure<MyOptions>(static o => o.PropertyName = "a");

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<MyOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property MyOptions.PropertyName: Name must be at least 3 characters.");
    }

    [Fact]
    public void should_isolate_distinct_validators_per_named_options_instance()
    {
        // given
        var services = new ServiceCollection();
        services.Configure<MyOptions, MyOptionsValidator>(static o => o.PropertyName = "ab", name: "short-ok");
        services.Configure<MyOptions, MinLengthOptionsValidator>(static o => o.PropertyName = "ab", name: "min-3");
        services.Configure<MyOptions, MyOptionsValidator>(static o => o.PropertyName = "", name: "empty-bad");

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<MyOptions>>();

        // when & then
        monitor.Get("short-ok").PropertyName.Should().Be("ab");

        monitor
            .Invoking(m => m.Get("min-3"))
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property MyOptions[min-3].PropertyName: Name must be at least 3 characters.");

        monitor
            .Invoking(m => m.Get("empty-bad"))
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .ContainSingle("Property MyOptions[empty-bad].PropertyName: Name is required.");
    }

    [Fact]
    public void should_resolve_scoped_validator_for_named_options_regardless_of_registration_order()
    {
        // given — AddOptions before AddOptionValidator(..., Scoped)
        var optionsFirst = new ServiceCollection();
        optionsFirst.AddScoped<ScopedRuleDependency>();
        optionsFirst
            .AddOptions<MyOptions, ScopedMyOptionsValidator>("named")
            .Configure(static o => o.PropertyName = "ok");
        optionsFirst.AddOptionValidator<MyOptions, ScopedMyOptionsValidator>(ServiceLifetime.Scoped);

        // given — AddOptionValidator(..., Scoped) before AddOptions
        var validatorFirst = new ServiceCollection();
        validatorFirst.AddScoped<ScopedRuleDependency>();
        validatorFirst.AddOptionValidator<MyOptions, ScopedMyOptionsValidator>(ServiceLifetime.Scoped);
        validatorFirst
            .AddOptions<MyOptions, ScopedMyOptionsValidator>("named")
            .Configure(static o => o.PropertyName = "ok");

        // given — earlier Singleton IValidator overridden by a later Scoped IValidator before AddOptions
        var overriddenToScoped = new ServiceCollection();
        overriddenToScoped.AddScoped<ScopedRuleDependency>();
        overriddenToScoped.AddSingleton<IValidator<MyOptions>, ScopedMyOptionsValidator>();
        overriddenToScoped.AddScoped<IValidator<MyOptions>, ScopedMyOptionsValidator>();
        overriddenToScoped
            .AddOptions<MyOptions, ScopedMyOptionsValidator>("named")
            .Configure(static o => o.PropertyName = "ok");

        // given — default options AddOptions before AddOptionValidator(..., Scoped)
        var defaultOptionsFirst = new ServiceCollection();
        defaultOptionsFirst.AddScoped<ScopedRuleDependency>();
        defaultOptionsFirst
            .AddOptions<MyOptions, ScopedMyOptionsValidator>()
            .Configure(static o => o.PropertyName = "ok");
        defaultOptionsFirst.AddOptionValidator<MyOptions, ScopedMyOptionsValidator>(ServiceLifetime.Scoped);

        var spOptions = new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true };

        using var provider1 = optionsFirst.BuildServiceProvider(spOptions);
        using var provider2 = validatorFirst.BuildServiceProvider(spOptions);
        using var provider3 = overriddenToScoped.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        using var provider4 = defaultOptionsFirst.BuildServiceProvider(spOptions);

        // when & then
        provider1.GetRequiredService<IOptionsMonitor<MyOptions>>().Get("named").PropertyName.Should().Be("ok");
        provider2.GetRequiredService<IOptionsMonitor<MyOptions>>().Get("named").PropertyName.Should().Be("ok");
        provider3.GetRequiredService<IOptionsMonitor<MyOptions>>().Get("named").PropertyName.Should().Be("ok");
        provider4.GetRequiredService<IOptions<MyOptions>>().Value.PropertyName.Should().Be("ok");

        // and when — AddOptions before AddOptionValidator(..., Singleton) still honors Singleton lifetime
        var singletonSync = new ServiceCollection();
        singletonSync.AddOptions<MyOptions, MyOptionsValidator>("named").Configure(static o => o.PropertyName = "ok");
        singletonSync.AddOptionValidator<MyOptions, MyOptionsValidator>(ServiceLifetime.Singleton);
        singletonSync
            .Single(static d => !d.IsKeyedService && d.ServiceType == typeof(MyOptionsValidator))
            .Lifetime.Should()
            .Be(ServiceLifetime.Singleton);
    }

    [Fact]
    public void should_update_both_default_and_named_validators_when_default_and_named_options_precede_scoped_add_option_validator()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopedRuleDependency>();
        services.AddOptions<MyOptions, ScopedMyOptionsValidator>().Configure(static o => o.PropertyName = "ok");
        services.AddOptions<MyOptions, ScopedMyOptionsValidator>("named").Configure(static o => o.PropertyName = "ok");
        services.AddOptionValidator<MyOptions, ScopedMyOptionsValidator>(ServiceLifetime.Scoped);

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );

        provider.GetRequiredService<IOptions<MyOptions>>().Value.PropertyName.Should().Be("ok");
        provider.GetRequiredService<IOptionsMonitor<MyOptions>>().Get("named").PropertyName.Should().Be("ok");
    }

    [Fact]
    public void should_register_validator_when_earlier_auto_descriptor_was_removed()
    {
        // given: auto-added IValidator<MyOptions> removed before AddOptionValidator
        var ifaceRemoved = new ServiceCollection();
        ifaceRemoved.AddOptions<MyOptions, MyOptionsValidator>().Configure(static o => o.PropertyName = "");
        ifaceRemoved.RemoveAll<IValidator<MyOptions>>();
        ifaceRemoved.AddOptionValidator<MyOptions, MyOptionsValidator>(ServiceLifetime.Scoped);

        using var ifaceProvider = ifaceRemoved.BuildServiceProvider();
        ifaceProvider
            .Invoking(static p => p.GetRequiredService<IOptions<MyOptions>>().Value)
            .Should()
            .Throw<OptionsValidationException>();

        // given: auto-added concrete validator removed before a second named AddOptions call
        var concreteRemoved = new ServiceCollection();
        concreteRemoved.AddOptions<MyOptions, MyOptionsValidator>("first").Configure(static o => o.PropertyName = "ok");
        concreteRemoved.RemoveAll<MyOptionsValidator>();
        concreteRemoved.AddOptions<MyOptions, MyOptionsValidator>("second").Configure(static o => o.PropertyName = "");

        using var concreteProvider = concreteRemoved.BuildServiceProvider();
        concreteProvider
            .Invoking(static p => p.GetRequiredService<IOptionsMonitor<MyOptions>>().Get("second"))
            .Should()
            .Throw<OptionsValidationException>();
    }

    private sealed class ScopedRuleDependency
    {
        public string RequiredPrefix => "ok";
    }

    private sealed class ScopedMyOptionsValidator : AbstractValidator<MyOptions>
    {
        public ScopedMyOptionsValidator(ScopedRuleDependency dependency)
        {
            RuleFor(x => x.PropertyName)
                .Must(name => name is not null && name.StartsWith(dependency.RequiredPrefix, StringComparison.Ordinal))
                .WithMessage("Name must match scoped prefix.");
        }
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

    private sealed class CollectionOptions
    {
        public List<string> Tags { get; set; } = [];
    }

    private sealed class CustomConfigurationProvider(string? description) : ConfigurationProvider
    {
        public override string ToString() => description ?? GetType().FullName ?? nameof(CustomConfigurationProvider);
    }

    private sealed class ComplexOptions
    {
        public NestedOptions Nested { get; set; } = new();

        public List<NestedOptions> Endpoints { get; set; } = [];

        public List<string> Tags { get; set; } = [];

        public Dictionary<string, int> Purposes { get; set; } = [with(StringComparer.Ordinal)];

        public Dictionary<string, string> Keys { get; set; } = [with(StringComparer.Ordinal)];
    }

    private sealed class NestedOptions
    {
        public string? Url { get; set; }
    }

    private sealed class InMemoryFileProvider(string fileName, string contents) : IFileProvider
    {
        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IFileInfo GetFileInfo(string subpath)
        {
            return string.Equals(subpath, fileName, StringComparison.Ordinal)
                ? new InMemoryFileInfo(fileName, contents)
                : new NotFoundFileInfo(subpath);
        }

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }

    private sealed class InMemoryFileInfo(string name, string contents) : IFileInfo
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(contents);

        public bool Exists => true;
        public long Length => _bytes.Length;
        public string? PhysicalPath => null;
        public string Name => name;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public bool IsDirectory => false;

        public Stream CreateReadStream() => new MemoryStream(_bytes, writable: false);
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

    private sealed class MinLengthOptionsValidator : AbstractValidator<MyOptions>
    {
        public MinLengthOptionsValidator()
        {
            RuleFor(x => x.PropertyName).MinimumLength(3).WithMessage("Name must be at least 3 characters.");
        }
    }

    private sealed class RootOnlyOptionsValidator : AbstractValidator<RootOnlyOptions>
    {
        public RootOnlyOptionsValidator()
        {
            RuleFor(x => x).Must(static _ => false).WithMessage("Root invalid.");
        }
    }

    private sealed class CollectionOptionsValidator : AbstractValidator<CollectionOptions>
    {
        public CollectionOptionsValidator()
        {
            RuleFor(x => x.Tags).Must(tags => tags.Count >= 2).WithMessage("Need at least two tags.");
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
            RuleForEach(x => x.Keys).Must(pair => !string.IsNullOrEmpty(pair.Value)).WithMessage("Key value required.");
            RuleFor(x => x).Must(static _ => false).OverridePropertyName("A + B").WithMessage("Composite invalid.");
        }
    }

    #endregion
}
