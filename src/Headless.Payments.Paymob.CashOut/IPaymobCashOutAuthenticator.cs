// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Http;
using Headless.Payments.Paymob.CashOut.Internal;
using Headless.Urls;
using Microsoft.Extensions.Options;

namespace Headless.Payments.Paymob.CashOut;

/// <summary>
/// Handles OAuth 2.0 password-grant authentication against the Paymob CashOut API.
/// </summary>
/// <remarks>
/// <para>
/// The implementation obtains an access token by posting the configured username and password
/// with a Basic-auth header (client ID/secret). The token is cached in memory and renewed
/// proactively before expiry using <c>PaymobCashOutOptions.TokenRefreshBuffer</c> (default 10
/// minutes). Concurrent callers during a refresh are serialised through a semaphore.
/// </para>
/// <para>
/// Option changes (via <c>IOptionsMonitor</c>) automatically invalidate the cached token, so the
/// next call fetches a fresh one with the updated credentials.
/// </para>
/// <para>Register with <c>SetupPaymobCashOut.AddPaymobCashOut</c>, which registers this as a singleton.</para>
/// </remarks>
public interface IPaymobCashOutAuthenticator
{
    /// <summary>
    /// Returns a valid OAuth access token, using a cached value when it has not yet expired.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the network call if a refresh is needed.</param>
    /// <returns>
    /// The bearer access token on <c>Succeeded</c>. <c>Rejected</c> means Paymob refused the credentials
    /// (4xx); <c>Unknown</c> means the token endpoint gave no usable answer. A token request moves no money,
    /// so either is safe to retry.
    /// </returns>
    /// <remarks>
    /// The fast path (valid cached token) avoids all locking overhead. When the cached token is
    /// expired or absent, a double-checked lock ensures only one refresh call is made. A failed
    /// request caches nothing.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the request was sent.</exception>
    ValueTask<PaymobCashOutResult<string>> GetAccessTokenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Exchanges a refresh token for a new access token using the OAuth refresh_token grant.
    /// </summary>
    /// <param name="refreshToken">The refresh token received from a previous authentication response.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>
    /// On <c>Succeeded</c>, a new authentication response containing a fresh access token, refresh token,
    /// and expiry; the new access token is also stored in the internal cache. <c>Rejected</c> or
    /// <c>Unknown</c> leaves the cache unchanged.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="refreshToken"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the request was sent.</exception>
    Task<PaymobCashOutResult<CashOutAuthenticationResponse>> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default
    );
}

internal sealed class PaymobCashOutAuthenticator : IPaymobCashOutAuthenticator, IDisposable
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly IOptionsMonitor<PaymobCashOutOptions> _options;
    private readonly IDisposable? _optionsChangeSubscription;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly Lock _cacheSync = new();

    // Generation fence paired with _cachedToken under _cacheSync so an in-flight fetch started before
    // an options rotation or disposal can never repopulate the cache with a superseded token.
    private long _optionsGeneration;
    private CachedToken? _cachedToken;
    private int _disposed;

    private sealed record CachedToken(string Token, long CachedAtTimestamp, TimeSpan Lifetime);

    public PaymobCashOutAuthenticator(
        IHttpClientFactory httpClientFactory,
        TimeProvider timeProvider,
        IOptionsMonitor<PaymobCashOutOptions> options
    )
    {
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider;
        _options = options;

        _optionsChangeSubscription = options.OnChange(_ =>
        {
            lock (_cacheSync)
            {
                _optionsGeneration++;
                _cachedToken = null;
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_cacheSync)
        {
            _optionsGeneration++;
            _cachedToken = null;
        }

        _optionsChangeSubscription?.Dispose();
        _tokenLock.Dispose();
    }

    internal void InvalidateToken(string token)
    {
        lock (_cacheSync)
        {
            if (_cachedToken is { } current && string.Equals(current.Token, token, StringComparison.Ordinal))
            {
                _cachedToken = null;
            }
        }
    }

    public async ValueTask<PaymobCashOutResult<string>> GetAccessTokenAsync(
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        // Fast path - no lock needed for cached valid token
        var cached = Volatile.Read(ref _cachedToken);

        if (_IsValid(cached))
        {
            return PaymobCashOutResult.Succeeded(cached.Token);
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring lock
            cached = Volatile.Read(ref _cachedToken);

            if (_IsValid(cached))
            {
                return PaymobCashOutResult.Succeeded(cached.Token);
            }

            long generation;
            lock (_cacheSync)
            {
                generation = _optionsGeneration;
            }

            var options = _options.CurrentValue;

            var response = await _SendTokenRequestAsync(
                    options,
                    generation,
                    "o/token/",
                    [
                        new("grant_type", "password"),
                        new("username", options.UserName),
                        new("password", options.Password),
                    ],
                    cancellationToken
                )
                .ConfigureAwait(false);

            return response.Map(static content => content.AccessToken);
        }
        finally
        {
            _ReleaseTokenLock();
        }
    }

    public async Task<PaymobCashOutResult<CashOutAuthenticationResponse>> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);
        Argument.IsNotNullOrEmpty(refreshToken);

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long generation;
            lock (_cacheSync)
            {
                generation = _optionsGeneration;
            }

            var options = _options.CurrentValue;

            return await _SendTokenRequestAsync(
                    options,
                    generation,
                    "o/token",
                    [new("grant_type", "refresh_token"), new("refresh_token", refreshToken)],
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            _ReleaseTokenLock();
        }
    }

    private void _ReleaseTokenLock()
    {
        try
        {
            _tokenLock.Release();
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Shutdown disposed the semaphore while a caller held it; do not mask the caller's outcome.
        }
    }

    private async Task<PaymobCashOutResult<CashOutAuthenticationResponse>> _SendTokenRequestAsync(
        PaymobCashOutOptions options,
        long generation,
        string path,
        KeyValuePair<string, string>[] form,
        CancellationToken cancellationToken
    )
    {
        var httpClient = _httpClientFactory.CreateClient(SetupPaymobCashOut.HttpClientName);

        using var request = new HttpRequestMessage();

        request.Method = HttpMethod.Post;
        request.RequestUri = new Uri(Url.Combine(options.ApiBaseUrl, path), UriKind.Absolute);
        request.Content = new FormUrlEncodedContent(form);
        request.Headers.Authorization = AuthenticationHeaderFactory.CreateBasic(options.ClientId, options.ClientSecret);

        var fetchedAt = _timeProvider.GetTimestamp();
        var result = await PaymobCashOutHttp
            .SendAsync<CashOutAuthenticationResponse>(
                httpClient,
                request,
                static response =>
                    string.IsNullOrWhiteSpace(response.AccessToken)
                        ? PaymobCashOutOutcome.Unknown
                        : PaymobCashOutOutcome.Succeeded,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result.IsSucceeded && result.Value.ExpiresIn > 0)
        {
            var serverLifetime = TimeSpan.FromSeconds(result.Value.ExpiresIn);
            var cacheLifetime =
                serverLifetime < options.TokenRefreshBuffer ? serverLifetime : options.TokenRefreshBuffer;

            lock (_cacheSync)
            {
                if (_optionsGeneration == generation)
                {
                    _cachedToken = new CachedToken(result.Value.AccessToken, fetchedAt, cacheLifetime);
                }
            }
        }

        return result;
    }

    private bool _IsValid([NotNullWhen(true)] CachedToken? cached)
    {
        return cached is not null && _timeProvider.GetElapsedTime(cached.CachedAtTimestamp) < cached.Lifetime;
    }
}
