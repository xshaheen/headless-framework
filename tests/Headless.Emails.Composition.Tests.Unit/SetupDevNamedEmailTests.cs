// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Emails.Dev;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SetupDevNamedEmailTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_resolve_default_and_named_senders_independently(bool namedIsDev)
    {
        var services = new ServiceCollection();
        services.AddHeadlessEmails(setup =>
        {
            if (namedIsDev)
            {
                setup.UseNoop();
                setup.AddNamed("named", static instance => instance.UseDevelopment("out.txt"));
            }
            else
            {
                setup.UseDevelopment("default.txt");
                setup.AddNamed("named", static instance => instance.UseNoop());
            }
        });
        using var provider = services.BuildServiceProvider();

        var defaultType = namedIsDev ? typeof(NoopEmailSender) : typeof(DevEmailSender);
        var namedType = namedIsDev ? typeof(DevEmailSender) : typeof(NoopEmailSender);

        provider.GetRequiredService<IEmailSender>().Should().BeOfType(defaultType);
        provider.GetRequiredKeyedService<IEmailSender>("named").Should().BeOfType(namedType);
        provider.GetRequiredService<IEmailSenderProvider>().GetSender("named").Should().BeOfType(namedType);
    }
}
