// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;
using Microsoft.Extensions.Logging;

namespace Headless.Tus.Internal;

/// <summary>
/// One consumer's claim on a finished upload: takes it, renews it while the consumer's callback runs, and ends it by
/// removing or releasing the upload.
/// </summary>
/// <remarks>
/// Every call names the upload's own tenant to the store, because the renewals and the callback run in flows where
/// another tenant, or none, may be ambient.
/// </remarks>
internal sealed partial class TusUploadClaim(
    ITusUploadClaimStore store,
    TusTenantScope tenantScope,
    string? tenantId,
    string fileId,
    Guid token,
    TimeSpan duration,
    TimeProvider timeProvider,
    ILogger logger
) : IAsyncDisposable
{
    private LeaseRenewalLoop? _loop;
    private bool _takeStarted;
    private bool _isReleased;
    private int _lostLogged;

    /// <summary>The callback's token: it fires with the caller's token, and when the claim is lost.</summary>
    public CancellationToken WorkToken { get; private set; }

    /// <summary>Whether the upload was removed under this claim, so nothing is left to settle.</summary>
    public bool IsRemoved { get; private set; }

    /// <summary>
    /// Whether the callback asked for the removal, which then decides over what the callback returns.
    /// </summary>
    public bool IsRemovalRequested { get; private set; }

    /// <summary>Takes the claim and starts renewing it. <see langword="false"/> when the store refuses it.</summary>
    public async Task<bool> TryTakeAsync(CancellationToken cancellationToken)
    {
        _takeStarted = true;

        using (tenantScope.Bind(tenantId))
        {
            if (!await store.TryClaimAsync(fileId, token, duration, cancellationToken).ConfigureAwait(false))
            {
                _takeStarted = false;

                return false;
            }
        }

        _loop = LeaseRenewalLoop.Start(
            duration,
            duration / 3,
            async renewalToken =>
                await _TryRenewAsync(renewalToken).ConfigureAwait(false)
                    ? LeaseRenewalOutcome.Renewed
                    : LeaseRenewalOutcome.Lost,
            exception => LogRenewalFailed(logger, exception, fileId),
            _LogLost,
            timeProvider,
            // The bound on a renewal call is real I/O, so it does not follow a clock a test drives.
            timeoutClock: TimeProvider.System,
            cancellationToken
        );
        WorkToken = _loop.WorkToken;

        return true;
    }

    /// <summary>
    /// Confirms the claim in the store before the callback changes the upload, so a holder that slept past its claim
    /// changes nothing.
    /// </summary>
    /// <exception cref="TusUploadClaimLostException">The claim was lost.</exception>
    public async Task ConfirmAsync(CancellationToken cancellationToken)
    {
        // A claim that ended with the consumption no longer guards the upload the application kept a reference to.
        if (_isReleased || IsRemoved)
        {
            return;
        }

        _ThrowIfLost(failure: null);

        if (!await _TryRenewAsync(cancellationToken).ConfigureAwait(false))
        {
            throw _Lost(failure: null);
        }
    }

    /// <summary>
    /// Removes the upload. <see langword="false"/> when the claim already ended by a release, so it cannot remove it.
    /// </summary>
    /// <exception cref="TusUploadClaimLostException">The claim was lost, so the upload was left alone.</exception>
    public async Task<bool> TryRemoveAsync(CancellationToken cancellationToken)
    {
        if (_isReleased || IsRemoved)
        {
            return IsRemoved;
        }

        cancellationToken.ThrowIfCancellationRequested();
        IsRemovalRequested = true;
        await _StopRenewingAsync(failure: null).ConfigureAwait(false);

        using (tenantScope.Bind(tenantId))
        {
            if (!await store.TryRemoveClaimedAsync(fileId, token, cancellationToken).ConfigureAwait(false))
            {
                throw _Lost(failure: null);
            }
        }

        IsRemoved = true;

        return true;
    }

    /// <summary>Gives the upload back with the removal deadline it has.</summary>
    /// <remarks>
    /// A release the store did not answer is only logged: the callback's decision stands, and the claim ends by itself.
    /// </remarks>
    /// <exception cref="TusUploadClaimLostException">The claim was lost.</exception>
    public async Task ReleaseAsync()
    {
        await _StopRenewingAsync(failure: null).ConfigureAwait(false);

        if (await _TryReleaseAsync().ConfigureAwait(false) is false)
        {
            throw _Lost(failure: null);
        }

        _isReleased = true;
    }

    /// <summary>Gives the upload back after <paramref name="failure"/>, which the caller then rethrows.</summary>
    /// <exception cref="TusUploadClaimLostException">
    /// The claim was lost, with <paramref name="failure"/> as its inner exception.
    /// </exception>
    public async Task AbandonAsync(Exception failure)
    {
        if (!_takeStarted || IsRemoved || _isReleased)
        {
            return;
        }

        // Already the exception for this loss: a call the callback made on the upload threw it.
        if (failure is TusUploadClaimLostException lost && string.Equals(lost.FileId, fileId, StringComparison.Ordinal))
        {
            return;
        }

        await _StopRenewingAsync(failure).ConfigureAwait(false);
        var released = await _TryReleaseAsync().ConfigureAwait(false);

        // A refused release proves a loss only for a claim that was held. A take that threw may have written nothing,
        // and a removal that threw may have been committed.
        if (released is false && _loop is not null && !IsRemovalRequested)
        {
            throw _Lost(failure);
        }

        _isReleased = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_loop is null)
        {
            return;
        }

        try
        {
            await _loop.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable ERP022 // The stop that found the claim lost already reported it; see _StopRenewingAsync.
        catch when (_loop.IsLost)
        {
            // What the application's own callback on the token threw.
        }
#pragma warning restore ERP022
    }

    /// <summary>
    /// Stops renewing and waits for a renewal in flight, so no renewal meets the settling write, then throws when the
    /// claim was lost.
    /// </summary>
    private async Task _StopRenewingAsync(Exception? failure)
    {
        if (_loop is null)
        {
            return;
        }

        try
        {
            await _loop.StopAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (_loop.IsLost)
        {
            // The loss cancelled the token, and a callback the application registered on it threw. The loss is what the
            // caller must learn of.
            failure ??= e;
        }

        _ThrowIfLost(failure);
    }

    private async Task<bool> _TryRenewAsync(CancellationToken cancellationToken)
    {
        using (tenantScope.Bind(tenantId))
        {
            return await store.TryRenewClaimAsync(fileId, token, duration, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary><see langword="null"/> when the store failed, so whether the claim was still held is unknown.</summary>
    private async Task<bool?> _TryReleaseAsync()
    {
        try
        {
            using (tenantScope.Bind(tenantId))
            {
                // The caller's token may be what ended the callback.
                return await store.TryReleaseClaimAsync(fileId, token, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            LogReleaseFailed(logger, e, fileId);

            return null;
        }
    }

    private void _ThrowIfLost(Exception? failure)
    {
        if (_loop is { IsLost: true })
        {
            throw new TusUploadClaimLostException(fileId, failure);
        }
    }

    private TusUploadClaimLostException _Lost(Exception? failure)
    {
        _LogLost(exception: null);

        return new TusUploadClaimLostException(fileId, failure);
    }

    private void _LogLost(Exception? exception)
    {
        // A renewal and a settling call can both find the same loss.
        if (Interlocked.Exchange(ref _lostLogged, 1) == 0)
        {
            LogClaimLost(logger, exception, fileId);
        }
    }

    [LoggerMessage(
        EventId = 3335,
        Level = LogLevel.Warning,
        Message = "The claim on upload {FileId} was lost while its consumer ran; the upload may be consumed again"
    )]
    private static partial void LogClaimLost(ILogger logger, Exception? exception, string fileId);

    [LoggerMessage(
        EventId = 3336,
        Level = LogLevel.Warning,
        Message = "Could not renew the claim on upload {FileId}; it is tried again before the claim can expire"
    )]
    private static partial void LogRenewalFailed(ILogger logger, Exception exception, string fileId);

    [LoggerMessage(
        EventId = 3337,
        Level = LogLevel.Warning,
        Message = "Could not release the claim on upload {FileId}; no consumer can take the upload until the claim expires"
    )]
    private static partial void LogReleaseFailed(ILogger logger, Exception exception, string fileId);
}
