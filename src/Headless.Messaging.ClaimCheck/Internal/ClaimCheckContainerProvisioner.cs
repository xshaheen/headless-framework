// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.ClaimCheck.Internal;

/// <summary>
/// Offers the claim-check container as a provisioned resource, so a deploy step creates it with
/// <c>resources provision -k MessagingClaimCheck</c> and a starting host only checks that it exists.
/// </summary>
/// <remarks>
/// The container is created only where the store registers an <see cref="IBlobContainerManager"/>; a store without
/// one (a container provisioned out of band, or a provider with no manager) is reported as pre-provisioned. Purge and
/// delete are refused: the container may hold other data, and deleting claimed bodies loses every message that still
/// refers to one.
/// </remarks>
internal sealed class ClaimCheckContainerProvisioner(IServiceProvider services, IOptions<ClaimCheckOptions> options)
    : IResourceProvisioner
{
    public string Kind => SetupMessagingClaimCheck.ContainerResourceKind;

    public string Name => options.Value.Container;

    public bool CanPurge => false;

    public bool CanDelete => false;

    public async Task ProvisionAsync(CancellationToken cancellationToken)
    {
        if (_ContainerManager() is { } manager)
        {
            await manager.EnsureContainerAsync(Name, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        if (
            _ContainerManager() is { } manager
            && !await manager.ContainerExistsAsync(Name, cancellationToken).ConfigureAwait(false)
        )
        {
            throw new ResourceProvisioningException(
                $"The claim-check container '{Name}' does not exist. Run 'resources provision -k {Kind}' to create it."
            );
        }
    }

    public Task PurgeAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "The claim-check container is never purged: every message that refers to a claimed body would be lost."
        );

    public Task DeleteAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "The claim-check container is never deleted: it may hold other data, and every message that refers to a claimed body would be lost."
        );

    public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (_ContainerManager() is not { } manager)
        {
            return [new("container", "pre-provisioned")];
        }

        var exists = await manager.ContainerExistsAsync(Name, cancellationToken).ConfigureAwait(false);
        return [new("container", exists ? "exists" : "missing")];
    }

    private IBlobContainerManager? _ContainerManager()
    {
        return options.Value.StorageKey is { } key
            ? services.GetKeyedService<IBlobContainerManager>(key)
            : services.GetService<IBlobContainerManager>();
    }
}
