// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Builds a messaging host with every registration validated, as a host in <c>Development</c> does. Nothing starts, so
/// no broker or database has to exist. Each provider's test project derives one class that wires that provider.
/// </summary>
public abstract class MessagingHostValidationTestsBase : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_build_a_host_that_validates_every_registration(bool sendsRequests)
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        builder.ConfigureContainer(
            new DefaultServiceProviderFactory(
                new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
            )
        );
        RegisterDependencies(builder.Services);
        builder.Services.AddHeadlessMessaging(setup =>
        {
            Configure(setup);

            if (sendsRequests)
            {
                // A transport without request/reply is refused when messaging starts, with the provider's name, so the
                // container must not refuse the host first.
                setup.AddRequestReply();
            }
        });

        // when
        var act = () =>
        {
            using var host = builder.Build();
        };

        // then
        act.Should().NotThrow();
    }

    /// <summary>Chooses the transport and the storage.</summary>
    protected abstract void Configure(MessagingSetupBuilder setup);

    /// <summary>Registers what the chosen provider expects the application to register.</summary>
    protected virtual void RegisterDependencies(IServiceCollection services) { }
}
