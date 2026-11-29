// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// The emulator image has no shell, so its port check names it by a queue only its own <c>Config.json</c> declares.
/// Another emulator on the port is one that does not declare that queue, which a probe for a queue this emulator lacks
/// stands in for without starting a second emulator and its SQL Server.
/// </summary>
[Collection("AzureServiceBusEmulator")]
public sealed class AzureServiceBusEmulatorPortCheckTests(AzureServiceBusEmulatorFixture fixture) : TestBase
{
    [Theory]
    [InlineData(AzureServiceBusEmulatorContainer.ManagementPort)]
    [InlineData(AzureServiceBusEmulatorContainer.AmqpPort)]
    public async Task should_accept_the_emulator_that_declares_the_identity_queue(int containerPort)
    {
        var emulator = fixture.Emulator;
        var check = new PublishedPortCheck(
            containerPort,
            AzureServiceBusEmulatorContainer.IdentityProbe(emulator.IdentityQueue)
        );

        await check.VerifyAsync(emulator.Emulator, allowRestart: false, AbortToken);
    }

    [Theory]
    [InlineData(AzureServiceBusEmulatorContainer.ManagementPort)]
    [InlineData(AzureServiceBusEmulatorContainer.AmqpPort)]
    public async Task should_refuse_an_emulator_that_does_not_declare_the_identity_queue(int containerPort)
    {
        var emulator = fixture.Emulator;
        var check = new PublishedPortCheck(
            containerPort,
            AzureServiceBusEmulatorContainer.IdentityProbe($"headless-identity-{Guid.NewGuid():N}")
        );

        var verify = () => check.VerifyAsync(emulator.Emulator, allowRestart: false, AbortToken);

        await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another listener answered*");
    }
}
