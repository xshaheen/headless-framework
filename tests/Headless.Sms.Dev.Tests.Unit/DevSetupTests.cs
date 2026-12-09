// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Dev;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class DevSetupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_resolve_default_sender_with_same_instance_bulk_forward(bool useDev)
    {
        using var provider = _BuildProvider(setup =>
        {
            if (useDev)
            {
                setup.UseDevelopment(_TempPath());
            }
            else
            {
                setup.UseNoop();
            }
        });

        var sender = provider.GetRequiredService<ISmsSender>();
        sender.Should().BeOfType(useDev ? typeof(DevSmsSender) : typeof(NoopSmsSender));
        provider.GetRequiredService<IBulkSmsSender>().Should().BeSameAs(sender);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_resolve_named_sender_distinct_from_default_with_keyed_bulk_forward(bool useDev)
    {
        using var provider = _BuildProvider(setup =>
        {
            setup.UseNoop();
            setup.AddNamed(
                "named",
                instance =>
                {
                    if (useDev)
                    {
                        instance.UseDevelopment(_TempPath());
                    }
                    else
                    {
                        instance.UseNoop();
                    }
                }
            );
        });

        var defaultSender = provider.GetRequiredService<ISmsSender>();
        var namedSender = provider.GetRequiredService<ISmsSenderProvider>().GetSender("named");
        namedSender.Should().BeOfType(useDev ? typeof(DevSmsSender) : typeof(NoopSmsSender));
        namedSender.Should().NotBeSameAs(defaultSender);
        namedSender.Should().BeAssignableTo<IBulkSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("named").Should().BeSameAs(namedSender);
        provider.GetRequiredKeyedService<IBulkSmsSender>("named").Should().BeSameAs(namedSender);
    }

    [Fact]
    public void should_stay_isolated_when_two_named_dev_instances()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseNoop();
            setup.AddNamed("first", static instance => instance.UseDevelopment(_TempPath()));
            setup.AddNamed("second", static instance => instance.UseDevelopment(_TempPath()));
        });

        var senderProvider = provider.GetRequiredService<ISmsSenderProvider>();
        var first = senderProvider.GetSender("first");
        var second = senderProvider.GetSender("second");
        first.Should().NotBeSameAs(second);
        provider.GetRequiredKeyedService<IBulkSmsSender>("first").Should().BeSameAs(first);
        provider.GetRequiredKeyedService<IBulkSmsSender>("second").Should().BeSameAs(second);
    }

    private static string _TempPath()
    {
        return Path.Combine(Path.GetTempPath(), $"sms-{Guid.NewGuid():N}.txt");
    }

    private static ServiceProvider _BuildProvider(Action<HeadlessSmsSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(configure);

        return services.BuildServiceProvider();
    }
}
