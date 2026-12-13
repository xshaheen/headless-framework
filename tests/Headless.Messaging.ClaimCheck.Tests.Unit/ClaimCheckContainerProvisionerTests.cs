// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Hosting;
using Headless.Messaging.ClaimCheck.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>The claim-check container as a deploy resource: created by provision, checked by verify, never purged.</summary>
public sealed class ClaimCheckContainerProvisionerTests : TestBase
{
    private readonly ClaimCheckTestKit _kit = new();

    [Fact]
    public async Task should_create_the_container_on_provision_and_then_verify_it()
    {
        // given
        _kit.Services.AddSingleton<IBlobContainerManager>(_kit.Storage);
        var provisioner = _Provisioner();
        var verifyBefore = () => provisioner.VerifyAsync(AbortToken);
        (await verifyBefore.Should().ThrowAsync<ResourceProvisioningException>())
            .Which.Message.Should()
            .Contain("resources provision -k MessagingClaimCheck");

        // when
        await provisioner.ProvisionAsync(AbortToken);

        // then
        (await _kit.Storage.ContainerExistsAsync(ClaimCheckTestKit.Container, AbortToken))
            .Should()
            .BeTrue();
        await provisioner.VerifyAsync(AbortToken);
        (await provisioner.GetStatusAsync(AbortToken)).Should().ContainSingle().Which.Value.Should().Be("exists");
    }

    [Fact]
    public async Task should_use_the_keyed_container_manager_when_the_options_name_a_store()
    {
        // given
        _kit.Options.StorageKey = "claims-store";
        _kit.Services.AddKeyedSingleton<IBlobContainerManager>("claims-store", _kit.Storage);

        // when
        await _Provisioner().ProvisionAsync(AbortToken);

        // then
        (await _kit.Storage.ContainerExistsAsync(ClaimCheckTestKit.Container, AbortToken))
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_treat_a_store_without_a_container_manager_as_pre_provisioned()
    {
        // given
        var provisioner = _Provisioner();

        // when
        await provisioner.ProvisionAsync(AbortToken);
        await provisioner.VerifyAsync(AbortToken);
        var status = await provisioner.GetStatusAsync(AbortToken);

        // then
        status.Should().ContainSingle().Which.Value.Should().Be("pre-provisioned");
        provisioner.Name.Should().Be(ClaimCheckTestKit.Container);
    }

    [Fact]
    public async Task should_refuse_to_purge_or_delete_the_container()
    {
        // given
        var provisioner = _Provisioner();

        // when
        var purge = () => provisioner.PurgeAsync(AbortToken);
        var delete = () => provisioner.DeleteAsync(AbortToken);

        // then
        provisioner.CanPurge.Should().BeFalse();
        provisioner.CanDelete.Should().BeFalse();
        await purge.Should().ThrowAsync<NotSupportedException>();
        await delete.Should().ThrowAsync<NotSupportedException>();
    }

    private ClaimCheckContainerProvisioner _Provisioner() =>
        new(_kit.Services.BuildServiceProvider(), Options.Create(_kit.Options));
}
