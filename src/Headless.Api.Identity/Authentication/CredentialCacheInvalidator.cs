// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Checks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace Headless.Api.Identity;

/// <summary>Invalidates one user's cached Basic and API-key authentications across hosts sharing the same store.</summary>
[PublicAPI]
public sealed partial class CredentialCacheInvalidator
{
    // A version must outlive every entry filled before it, with room for clock drift between a host and the store.
    internal static readonly TimeSpan VersionLifetime = CredentialAuthenticationCache.MaxDuration * 2;

    private readonly IDistributedCache? _store;
    private readonly string _keyPrefix;
    private readonly ILogger<CredentialCacheInvalidator> _logger;
    private int _reportedReadFailure;

    internal CredentialCacheInvalidator(
        IDistributedCache? store,
        string keyPrefix,
        ILogger<CredentialCacheInvalidator> logger
    )
    {
        _store = store;
        _keyPrefix = keyPrefix;
        _logger = logger;
    }

    /// <summary>Publishes a fresh version for one user after a change to that user or their credentials has committed.</summary>
    /// <param name="userId">
    /// The user's identifier, exactly as <c>UserManager.GetUserIdAsync</c> returns it. It is compared ordinally, so
    /// a different casing or format invalidates nothing.
    /// </param>
    /// <param name="cancellationToken">The token that cancels the shared version write.</param>
    /// <remarks>
    /// Await this call before reporting revocation complete. A store write failure propagates to the caller.
    /// Requests already authenticating may finish using the version they read before this call. Other users' cached
    /// authentications stay usable. The version expires from the store after two hours, once no host can still hold
    /// an entry filled before it.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="userId"/> is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">No distributed cache is registered.</exception>
    /// <exception cref="OperationCanceledException">The write was canceled.</exception>
    public Task InvalidateAsync(string userId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrWhiteSpace(userId);

        var store =
            _store
            ?? throw new InvalidOperationException("Register IDistributedCache for credential cache invalidation.");

        return store.SetAsync(
            _Key(userId),
            // Random rather than a replaceable generator: a repeated value would make an old entry match again.
            RandomNumberGenerator.GetBytes(16),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = VersionLifetime },
            cancellationToken
        );
    }

    internal async ValueTask<VersionRead> ReadVersionAsync(string userId, CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            _ReportReadFailure();
            return default;
        }

        try
        {
            var bytes = await _store.GetAsync(_Key(userId), cancellationToken).ConfigureAwait(false);

            // A value of another shape is not one this package wrote.
            if (bytes is not (null or { Length: 16 }))
            {
                _ReportReadFailure();
                return default;
            }

            Volatile.Write(ref _reportedReadFailure, 0);

            // A user nobody invalidated recently has no version.
            return new VersionRead(IsReadable: true, bytes is null ? null : new Guid(bytes));
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            _ReportReadFailure(e);
            return default;
        }
    }

    private string _Key(string userId)
    {
        return $"{_keyPrefix}:{userId}";
    }

    private void _ReportReadFailure(Exception? exception = null)
    {
        // An outage sends every credentialed request down this path until a read succeeds.
        if (Interlocked.Exchange(ref _reportedReadFailure, 1) == 0)
        {
            LogVersionReadFailed(_logger, exception);
        }
    }

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "Could not read a credential cache version. Running the full authentication check."
    )]
    internal static partial void LogVersionReadFailed(ILogger logger, Exception? exception);

    internal readonly record struct VersionRead(bool IsReadable, Guid? Version);
}
