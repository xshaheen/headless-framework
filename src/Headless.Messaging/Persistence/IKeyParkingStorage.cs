// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>
/// Optional storage capability for parking a sequential consumer's key: the store keeps the key of an inbox row admitted
/// with <see cref="MediumMessage.ParksKey"/> when it fails for good, and releases it only through
/// <see cref="IInboxOperationsApi"/>.
/// </summary>
/// <remarks>
/// Startup refuses a consumer tuned with <see cref="KeyFailure.Park"/> on a storage that does not implement this
/// interface, so a provider that cannot park never releases a key silently.
/// </remarks>
public interface IKeyParkingStorage
{
    /// <summary>
    /// Puts a received row off for <paramref name="recheck"/> when its key is parked, so retry pickup stops claiming a
    /// row that cannot run until an operator acts.
    /// </summary>
    /// <remarks>
    /// The store decides under the same lock a release of the key takes: when the key was released meanwhile, the row
    /// keeps the due time it has, and a release that comes later makes every waiting row of the key due again. So a row
    /// is never put off past its release. A leased or terminal row is left alone.
    /// </remarks>
    /// <param name="message">The waiting row, keyed by its <see cref="MediumMessage.StorageId"/>.</param>
    /// <param name="recheck">How long from the store's current time until retry pickup may take the row again.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the row was put off; <see langword="false"/> when its key is not parked, or the row is
    /// leased, terminal, or missing.
    /// </returns>
    ValueTask<bool> ParkReceivedMessageAsync(
        MediumMessage message,
        TimeSpan recheck,
        CancellationToken cancellationToken
    );
}
