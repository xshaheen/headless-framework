// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Emails.Dev;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SetupDevEmailTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_resolve_default_sender_as_singleton(bool useDev)
    {
        var services = new ServiceCollection();
        services.AddHeadlessEmails(setup =>
        {
            if (useDev)
            {
                setup.UseDevelopment("out.txt");
            }
            else
            {
                setup.UseNoop();
            }
        });
        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<IEmailSender>();
        first.Should().BeOfType(useDev ? typeof(DevEmailSender) : typeof(NoopEmailSender));
        provider.GetRequiredService<IEmailSender>().Should().BeSameAs(first);
    }

    [Fact]
    public void should_reject_empty_path_when_use_development()
    {
        var services = new ServiceCollection();

        var act = () => services.AddHeadlessEmails(static setup => setup.UseDevelopment(""));

        act.Should().Throw<ArgumentException>();
    }
}
