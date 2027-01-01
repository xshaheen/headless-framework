// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging;
using Headless.Primitives;

namespace Headless.Settings;

/// <summary>
/// Reloads the settings snapshots a <see cref="SettingChangedMessage"/> concerns. One consumer serves every snapshot the
/// host registered with <c>AddSettingsSnapshot</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every-instance: each snapshot lives in one process, so every process must see every announcement instead of sharing
/// one copy with its replicas. The consumer never filters on <see cref="SettingChangedMessage.OriginHostName"/>: the
/// writing process holds snapshots too, and the manager that stored the value knows nothing about them.
/// </para>
/// <para>
/// Delivery is at most once, so each time the subscription is established, first or after a gap, every loaded snapshot
/// is reloaded. The first establishment counts too: a snapshot loaded before the subscription went live missed any
/// announcement published in between. A snapshot still loading is skipped, so host startup, which waits for this hook,
/// never waits on the settings store.
/// </para>
/// </remarks>
[BusConsumer(Identity, EveryInstance = true)]
internal sealed class SettingsSnapshotChangeConsumer(
    IEnumerable<ISettingsSnapshotEntry> snapshots,
    ISettingValueProviderManager? valueProviderManager = null
) : IConsume<SettingChangedMessage>, IOnSubscriptionEstablished
{
    /// <summary>The consumer identity that <c>Tune</c> refers to.</summary>
    public const string Identity = "headless.settings.snapshot";

    public async ValueTask<Result> ConsumeAsync(
        ConsumeContext<SettingChangedMessage> context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        var message = context.Message;

        // A tenant or user override never changes the Global value a snapshot is bound from, while a custom writable
        // provider placed below Global participates in Global fallback resolution.
        if (!_AffectsGlobalResolution(message.ProviderName))
        {
            return Result.Success;
        }

        foreach (var snapshot in snapshots)
        {
            string[] announced = [.. message.SettingNames.Where(snapshot.Names.Contains)];

            if (announced.Length != 0)
            {
                // Reload failures are logged inside the snapshot; one snapshot's failure does not skip the others.
                await snapshot
                    .ReloadAsync(SettingsSnapshotReloadReason.Message, announced, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return Result.Success;
    }

    private bool _AffectsGlobalResolution(string providerName)
    {
        if (string.Equals(providerName, SettingValueProviderNames.Global, StringComparison.Ordinal))
        {
            return true;
        }

        if (valueProviderManager is null)
        {
            return false;
        }

        var reachedGlobal = false;

        foreach (var provider in valueProviderManager.Providers)
        {
            if (string.Equals(provider.Name, SettingValueProviderNames.Global, StringComparison.Ordinal))
            {
                reachedGlobal = true;
                continue;
            }

            if (
                reachedGlobal
                && provider is ISettingValueProvider
                && string.Equals(provider.Name, providerName, StringComparison.Ordinal)
            )
            {
                return true;
            }
        }

        return false;
    }

    public async ValueTask OnSubscriptionEstablishedAsync(
        SubscriptionEstablishedContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        foreach (var snapshot in snapshots)
        {
            await snapshot
                .ReloadAsync(SettingsSnapshotReloadReason.Establishment, announcedNames: null, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
