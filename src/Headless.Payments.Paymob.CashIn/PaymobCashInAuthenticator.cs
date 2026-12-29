// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Payments.Paymob.CashIn.Internal;
using Headless.Urls;
using Microsoft.Extensions.Options;

namespace Headless.Payments.Paymob.CashIn;

internal sealed class PaymobCashInAuthenticator : IPaymobCashInAuthenticator, IDisposable
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly IOptionsMonitor<PaymobCashInOptions> _options;
    private readonly IDisposable? _optionsChangeSubscription;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly Lock _cacheSync = new();

    // Generation fence paired with _cachedToken under _cacheSync so an in-flight fetch started before
    // an options rotation or disposal can never repopulate the cache with a superseded token.
    private long _optionsGeneration;
    private CachedToken? _cachedToken;
    private int _disposed;

    private sealed record CachedToken(string Token, long CachedAtTimestamp, TimeSpan Lifetime);

    public PaymobCashInAuthenticator(
        IHttpClientFactory httpClientFactory,
        TimeProvider timeProvider,
        IOptionsMonitor<PaymobCashInOptions> options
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

    public async Task<PaymobCashInResult<CashInAuthenticationTokenResponse>> RequestAuthenticationTokenAsync(
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _RequestAuthenticationTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ReleaseTokenLock();
        }
    }

    private async Task<PaymobCashInResult<CashInAuthenticationTokenResponse>> _RequestAuthenticationTokenAsync(
        CancellationToken cancellationToken
    )
    {
        long generation;
        lock (_cacheSync)
        {
            generation = _optionsGeneration;
        }

        var config = _options.CurrentValue;
        var requestUrl = Url.Combine(config.ApiBaseUrl, "auth/tokens");
        var request = new CashInAuthenticationTokenRequest { ApiKey = config.ApiKey };
        var json = JsonSerializer.Serialize(request, CashInJsonOptions.JsonOptions);

        var httpClient = _httpClientFactory.CreateClient(SetupPaymobCashIn.HttpClientName);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, requestUrl);
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");

        var fetchedAt = _timeProvider.GetTimestamp();
        var result = await PaymobCashInHttp
            .SendAsync<CashInAuthenticationTokenResponse>(
                httpClient,
                httpRequest,
                static response =>
                    string.IsNullOrWhiteSpace(response.Token)
                        ? PaymobCashInOutcome.Unknown
                        : PaymobCashInOutcome.Succeeded,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result.IsSucceeded)
        {
            lock (_cacheSync)
            {
                if (_optionsGeneration == generation)
                {
                    _cachedToken = new CachedToken(result.Value.Token, fetchedAt, config.TokenRefreshBuffer);
                }
            }
        }

        return result;
    }

    public async ValueTask<PaymobCashInResult<string>> GetAuthenticationTokenAsync(
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        // Fast path - no lock needed for cached valid token
        var cached = Volatile.Read(ref _cachedToken);

        if (_IsValid(cached))
        {
            return PaymobCashInResult.Succeeded(cached.Token);
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring lock
            cached = Volatile.Read(ref _cachedToken);

            if (_IsValid(cached))
            {
                return PaymobCashInResult.Succeeded(cached.Token);
            }

            var response = await _RequestAuthenticationTokenAsync(cancellationToken).ConfigureAwait(false);

            return response.Map(static content => content.Token);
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

    private bool _IsValid([NotNullWhen(true)] CachedToken? cached)
    {
        return cached is not null && _timeProvider.GetElapsedTime(cached.CachedAtTimestamp) < cached.Lifetime;
    }
}
