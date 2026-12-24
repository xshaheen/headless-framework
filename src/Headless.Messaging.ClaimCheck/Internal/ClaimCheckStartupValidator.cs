// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.ClaimCheck.Internal;

/// <summary>
/// Fails the host at start when the blob storage the claim check names is not registered, or when the retention is
/// shorter than the replay window of the host's claimed messages.
/// </summary>
/// <remarks>It reads registrations and options only: no store is resolved and no I/O runs.</remarks>
internal sealed class ClaimCheckStartupValidator(
    IServiceProvider services,
    IOptions<ClaimCheckOptions> options,
    ClaimCheckReplayWindow replayWindow
) : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var errors = new List<string>();

        if (!_IsStorageRegistered(settings.StorageKey))
        {
            errors.Add(
                settings.StorageKey is { } key
                    ? $"The claim check stores bodies in the IBlobStorage keyed '{key}', but none is registered under that key. Register the keyed store, or clear ClaimCheckOptions.StorageKey."
                    : "The claim check stores bodies in IBlobStorage, but none is registered. Register a blob storage provider, such as AddHeadlessBlobs(...)."
            );
        }

        var window = replayWindow.Value;
        if (settings.Retention < window)
        {
            errors.Add(
                $"ClaimCheckOptions.Retention ({settings.Retention}) is shorter than the replay window of this host's claimed messages ({window}): the longest of MessagingOptions.FailedMessageExpiredAfter and the inbox retention of this host's consumers, plus the longest DeliverWithin of its claimed routes. A replayed message would find its body deleted. Raise the retention."
            );
        }

        return errors.Count == 0
            ? Task.CompletedTask
            : throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
    }

    private bool _IsStorageRegistered(string? key)
    {
        return key is null
            ? services.GetService<IServiceProviderIsService>()?.IsService(typeof(IBlobStorage)) == true
            : services.GetService<IServiceProviderIsKeyedService>()?.IsKeyedService(typeof(IBlobStorage), key) == true;
    }
}
