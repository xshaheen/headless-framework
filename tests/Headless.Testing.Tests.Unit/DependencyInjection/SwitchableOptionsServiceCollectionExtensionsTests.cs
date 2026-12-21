// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing;
using Headless.Testing.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.DependencyInjection;

public sealed class SwitchableOptionsServiceCollectionExtensionsTests
{
    [Fact]
    public void should_replace_all_options_registrations_with_same_switchable_instance()
    {
        var services = new ServiceCollection();
        services.Configure<SampleOptions>(o => o.MaxRetries = 99);
        services.AddSingleton(Options.Create(new SampleOptions { MaxRetries = 88 }));

        var initial = new SampleOptions { MaxRetries = 3 };
        var returned = services.AddSwitchableOptions(initial);

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        var direct = sp.GetRequiredService<SwitchableOptions<SampleOptions>>();
        var options = sp.GetRequiredService<IOptions<SampleOptions>>();
        var snapshot = scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<SampleOptions>>();
        var monitor = sp.GetRequiredService<IOptionsMonitor<SampleOptions>>();

        direct.Should().BeSameAs(returned);
        options.Should().BeSameAs(returned);
        snapshot.Should().BeSameAs(returned);
        monitor.Should().BeSameAs(returned);

        options.Value.MaxRetries.Should().Be(3);

        var notified = 0;
        using var sub = monitor.OnChange((v, _) => notified = v.MaxRetries);

        using (returned.Use(new SampleOptions { MaxRetries = 7 }))
        {
            options.Value.MaxRetries.Should().Be(7);
            snapshot.Value.MaxRetries.Should().Be(7);
            monitor.CurrentValue.MaxRetries.Should().Be(7);
            notified.Should().Be(7);
        }

        options.Value.MaxRetries.Should().Be(3);
        notified.Should().Be(3);
    }

    [Fact]
    public void should_register_supplied_switchable_options_instance_and_replace_prior_switchable()
    {
        var services = new ServiceCollection();
        services.AddSwitchableOptions(new SampleOptions { MaxRetries = 1 });

        var replacement = new SwitchableOptions<SampleOptions>(new SampleOptions { MaxRetries = 10 });
        var returned = services.AddSwitchableOptions(replacement);

        using var sp = services.BuildServiceProvider();

        returned.Should().BeSameAs(replacement);
        sp.GetRequiredService<SwitchableOptions<SampleOptions>>().Should().BeSameAs(replacement);
        sp.GetRequiredService<IOptions<SampleOptions>>().Value.MaxRetries.Should().Be(10);
        sp.GetRequiredService<IOptionsSnapshot<SampleOptions>>().Value.MaxRetries.Should().Be(10);
        sp.GetRequiredService<IOptionsMonitor<SampleOptions>>().CurrentValue.MaxRetries.Should().Be(10);
    }

    [Fact]
    public void should_preserve_configured_options_and_validators_when_using_parameterless_overload()
    {
        var services = new ServiceCollection();
        services.Configure<SampleOptions>(o => o.MaxRetries = 4);
        services.PostConfigure<SampleOptions>(o => o.MaxRetries += 1);
        services.AddSwitchableOptions<SampleOptions>();

        using var sp = services.BuildServiceProvider();

        var switchable = sp.GetRequiredService<SwitchableOptions<SampleOptions>>();
        var options = sp.GetRequiredService<IOptions<SampleOptions>>();
        var snapshot = sp.GetRequiredService<IOptionsSnapshot<SampleOptions>>();
        var monitor = sp.GetRequiredService<IOptionsMonitor<SampleOptions>>();

        options.Should().BeSameAs(switchable);
        snapshot.Should().BeSameAs(switchable);
        monitor.Should().BeSameAs(switchable);
        switchable.DefaultValue.MaxRetries.Should().Be(5);

        using (switchable.Use(new SampleOptions { MaxRetries = 20 }))
        {
            options.Value.MaxRetries.Should().Be(20);
        }

        options.Value.MaxRetries.Should().Be(5);
    }

    [Fact]
    public void should_run_option_validators_when_creating_default_in_parameterless_overload()
    {
        var services = new ServiceCollection();
        services.AddOptions<SampleOptions>().Configure(o => o.MaxRetries = -1).Validate(o => o.MaxRetries >= 0);
        services.AddSwitchableOptions<SampleOptions>();

        using var sp = services.BuildServiceProvider();

        var act = () => sp.GetRequiredService<IOptions<SampleOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        IServiceCollection? nullServices = null;
        var services = new ServiceCollection();

        var nullServicesInitial = () => nullServices!.AddSwitchableOptions(new SampleOptions());
        var nullInitial = () => services.AddSwitchableOptions((SampleOptions)null!);
        var nullServicesHolder = () =>
            nullServices!.AddSwitchableOptions(new SwitchableOptions<SampleOptions>(new SampleOptions()));
        var nullHolder = () => services.AddSwitchableOptions((SwitchableOptions<SampleOptions>)null!);
        var nullServicesParameterless = () => nullServices!.AddSwitchableOptions<SampleOptions>();

        nullServicesInitial.Should().Throw<ArgumentNullException>().WithParameterName("services");
        nullInitial.Should().Throw<ArgumentNullException>().WithParameterName("initialValue");
        nullServicesHolder.Should().Throw<ArgumentNullException>().WithParameterName("services");
        nullHolder.Should().Throw<ArgumentNullException>().WithParameterName("options");
        nullServicesParameterless.Should().Throw<ArgumentNullException>().WithParameterName("services");
    }

    private sealed class SampleOptions
    {
        public int MaxRetries { get; set; }
    }
}
