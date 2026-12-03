// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace Headless.Api.Identity;

/// <summary>Invalidates cached Basic and API-key authentications across hosts sharing the same version key.</summary>
[PublicAPI]
public sealed partial class CredentialCacheInvalidator
{
    private readonly IDistributedCache? _store;
    private readonly string _versionKey;
    private readonly IGuidGenerator _guidGenerator;
    private readonly ILogger<CredentialCacheInvalidator> _logger;
    private int _reportedReadFailure;

    internal CredentialCacheInvalidator(
        IDistributedCache? store,
        string versionKey,
        IGuidGenerator guidGenerator,
        ILogger<CredentialCacheInvalidator> logger
    )
    {
        _store = store;
        _versionKey = versionKey;
        _guidGenerator = guidGenerator;
        _logger = logger;
    }

    /// <summary>Publishes a fresh version after a credential or user change has committed.</summary>
    /// <param name="cancellationToken">The token that cancels the shared version write.</param>
    /// <remarks>
    /// Await this call before reporting revocation complete. A store write failure propagates to the caller.
    /// Requests already authenticating may finish using the version they read before this call.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No distributed cache is registered.</exception>
    /// <exception cref="OperationCanceledException">The write was canceled.</exception>
    public Task InvalidateAsync(CancellationToken cancellationToken = default)
    {
        var store =
            _store
            ?? throw new InvalidOperationException("Register IDistributedCache for credential cache invalidation.");

        // A fresh value prevents a deleted version key from resurrecting entries when the key is recreated.
        return store.SetAsync(
            _versionKey,
            _guidGenerator.Create().ToByteArray(),
            new DistributedCacheEntryOptions(),
            cancellationToken
        );
    }

    internal async ValueTask<Guid?> ReadVersionAsync(CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            _ReportReadFailure();
            return null;
        }

        try
        {
            var bytes = await _store.GetAsync(_versionKey, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _reportedReadFailure, 0);
            return bytes is { Length: 16 } ? new Guid(bytes) : null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            _ReportReadFailure();
            return null;
        }
    }

    private void _ReportReadFailure()
    {
        // An outage sends every credentialed request down this path until a read succeeds.
        if (Interlocked.Exchange(ref _reportedReadFailure, 1) == 0)
        {
            LogVersionReadFailed(_logger);
        }
    }

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "Could not read the credential cache version. Running the full authentication check."
    )]
    internal static partial void LogVersionReadFailed(ILogger logger);
}
