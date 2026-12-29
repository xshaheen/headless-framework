// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using Headless.Checks;
using Headless.Sms.Cequens.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Sms.Cequens;

/*
 * Docs: https://developer.cequens.com/reference/sending-sms
 */
internal sealed class CequensSmsSender(
    IHttpClientFactory httpClientFactory,
    string httpClientName,
    TimeProvider timeProvider,
    IOptionsMonitor<CequensSmsOptions> optionsMonitor,
    string? optionsName,
    ILogger<CequensSmsSender> logger
) : ISmsSender, IBulkSmsSender, IDisposable
{
    private static readonly JsonSerializerOptions _JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = CequensJsonSerializerContext.Default,
    };

    // Snapshot for this instance's options name — never CurrentValue, which binds the default options and
    // would bleed configuration across keyed instances.
    private readonly CequensSmsOptions _options = optionsMonitor.Get(optionsName);
#pragma warning disable CA2213 // Fix makes the code worse: disposing _tokenLock under a cancelled async waiter nulls m_asyncHead and hangs SemaphoreSlim.WaitUntilCountOrTimeoutAsync, and disposing _disposeCts races with callers linking its token; neither allocates a timer or WaitHandle.
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
#pragma warning restore CA2213
    private int _disposed;

    public async ValueTask<SendSingleSmsResponse> SendAsync(
        SendSingleSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Destination);
        Argument.IsNotEmpty(request.Text);

        return await _SendAsync(
                request.Destination.ToString(),
                request.MessageId,
                request.Text,
                destinationCount: 1,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask<SendBulkSmsResponse> SendBulkAsync(
        SendBulkSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Destinations);
        Argument.IsNotEmpty(request.Destinations);
        Argument.IsNotEmpty(request.Text);

        foreach (var destination in request.Destinations)
        {
            Argument.IsNotNull(destination, paramName: nameof(request));
        }

        // Cequens accepts a comma-separated recipient list and reports a single status, so the same outcome
        // applies to every recipient.
        var outcome = await _SendAsync(
                string.Join(',', request.Destinations),
                request.MessageId,
                request.Text,
                request.Destinations.Count,
                cancellationToken
            )
            .ConfigureAwait(false);

        return SendBulkSmsResponse.FromAggregate(request.Destinations, outcome);
    }

    private async ValueTask<SendSingleSmsResponse> _SendAsync(
        string recipients,
        string? messageId,
        string text,
        int destinationCount,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await _SendCoreAsync(recipients, messageId, text, destinationCount, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogSmsSendException(destinationCount, e.GetType().Name);

            return SendSingleSmsResponse.FromException(e, SmsFailureKinds.FromException(e));
        }
    }

    private async ValueTask<SendSingleSmsResponse> _SendCoreAsync(
        string recipients,
        string? messageId,
        string text,
        int destinationCount,
        CancellationToken cancellationToken
    )
    {
        using var httpClient = httpClientFactory.CreateClient(httpClientName);

        var apiRequest = new SendSmsRequest
        {
            ClientMessageId =
                messageId is not null && int.TryParse(messageId, CultureInfo.InvariantCulture, out var id) ? id : null,
            SenderName = _options.SenderName,
            MessageText = text,
            Recipients = recipients,
        };

        var hasStaticToken = !string.IsNullOrWhiteSpace(_options.Token);

        // At most two attempts for dynamic tokens: a 401 invalidates the stale cached token so the retry
        // re-authenticates. A configured static token skips sign-in and is not retried on 401.
        for (var attempt = 0; ; attempt++)
        {
            string jwtToken;
            CachedToken? usedCached = null;

            if (hasStaticToken)
            {
                jwtToken = _options.Token!;
            }
            else
            {
                var tokenResult = await _GetTokenRequestAsync(httpClient, cancellationToken).ConfigureAwait(false);
                if (tokenResult.Failure is { } failure)
                {
                    return failure;
                }

                jwtToken = tokenResult.Token!;
                usedCached = tokenResult.Cached;
            }

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _options.SingleSmsEndpoint);
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtToken);
            httpRequest.Content = JsonContent.Create(apiRequest, options: _JsonOptions);

            using var response = await httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                logger.LogSmsSentSuccessfully(destinationCount, response.StatusCode);

                return SendSingleSmsResponse.Succeeded();
            }

            if (!hasStaticToken && response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _InvalidateToken(usedCached);

                continue;
            }

            logger.LogFailedToSendSms(destinationCount, response.StatusCode);

            var rawContent = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var error = string.IsNullOrEmpty(rawContent) ? "Failed to send SMS using Cequens API" : rawContent;

            // Cequens publishes no machine-readable error contract for this endpoint; the only status with
            // unambiguous meaning is the 401 the re-auth path above already keys on (bearer token rejected).
            // Everything else surfaces the raw body without guessing a kind.
            var kind =
                response.StatusCode is HttpStatusCode.Unauthorized
                    ? SmsFailureKind.AuthFailure
                    : SmsFailureKind.Unknown;

            return SendSingleSmsResponse.Failed(error, kind);
        }
    }

    #region Helpers

    private static readonly TimeSpan _RefreshBuffer = TimeSpan.FromSeconds(30);

    // A single immutable holder swapped atomically with volatile visibility, so the fast-path read
    // outside the lock never observes a torn token/expiration pair or stale reference.
    private volatile CachedToken? _cached;

    private sealed record CachedToken(string Token, DateTime Expiration);

    private readonly record struct TokenAcquireResult(
        string? Token,
        CachedToken? Cached,
        SendSingleSmsResponse? Failure
    )
    {
        public static TokenAcquireResult Succeeded(string token, CachedToken? cached) =>
            new(token, cached, Failure: null);

        public static TokenAcquireResult Failed(SendSingleSmsResponse failure) =>
            new(Token: null, Cached: null, failure);
    }

    private async Task<TokenAcquireResult> _GetTokenRequestAsync(
        HttpClient httpClient,
        CancellationToken cancellationToken
    )
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        // Quick check before lock
        var cached = _cached;
        if (cached is not null && cached.Expiration > now)
        {
            return TokenAcquireResult.Succeeded(cached.Token, cached);
        }

        using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token))
        {
            try
            {
                await _tokenLock.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
                when (Volatile.Read(ref _disposed) != 0 && !cancellationToken.IsCancellationRequested)
            {
                Ensure.NotDisposed(disposed: true, this);
                throw;
            }
        }
        try
        {
            // Double-check after acquiring lock
            now = timeProvider.GetUtcNow().UtcDateTime;
            cached = _cached;
            if (cached is not null && cached.Expiration > now)
            {
                return TokenAcquireResult.Succeeded(cached.Token, cached);
            }

            try
            {
                var signInRequest = new SigningInRequest(_options.ApiKey, _options.UserName);
                using var signInContent = JsonContent.Create(signInRequest, options: _JsonOptions);
                using var response = await httpClient
                    .PostAsync(_options.TokenEndpoint, signInContent, cancellationToken)
                    .ConfigureAwait(false);

                // Only the status code is reported on failure, so skip buffering the body to a string and
                // deserialize the success payload straight off the response stream.
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogFailedToGetTokenWithStatusCode(response.StatusCode);
                    var failureKind = response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => SmsFailureKind.AuthFailure,
                        HttpStatusCode.TooManyRequests => SmsFailureKind.RateLimited,
                        _ => SmsFailureKind.Unknown,
                    };

                    return TokenAcquireResult.Failed(
                        SendSingleSmsResponse.Failed("Failed to get token from Cequens API", failureKind)
                    );
                }

                var signInResponse = await response
                    .Content.ReadFromJsonAsync<SigningInResponse>(_JsonOptions, cancellationToken)
                    .ConfigureAwait(false);

                var token = signInResponse?.Data?.AccessToken;

                if (string.IsNullOrWhiteSpace(token))
                {
                    logger.LogFailedToGetToken();

                    return TokenAcquireResult.Failed(
                        SendSingleSmsResponse.Failed("Failed to get token from Cequens API", SmsFailureKind.AuthFailure)
                    );
                }

                CachedToken? newCached = null;
                var expiration = _ComputeTokenExpiration(token, now);
                if (expiration > now)
                {
                    newCached = new CachedToken(token, expiration);
                    _cached = newCached;
                }

                return TokenAcquireResult.Succeeded(token, newCached);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                logger.LogFailedToGetTokenException(e.GetType().Name);

                return TokenAcquireResult.Failed(
                    SendSingleSmsResponse.FromException(e, SmsFailureKinds.FromException(e))
                );
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void _InvalidateToken(CachedToken? failedToken)
    {
        if (failedToken is not null)
        {
            Interlocked.CompareExchange(ref _cached, value: null, failedToken);
        }
    }

    /// <summary>
    /// Caches the token until shortly before the JWT's <c>exp</c> claim, falling back to a conservative
    /// 10-minute window when the token is not a parseable JWT or carries no usable expiry. A parseable
    /// <c>exp</c> that is already expired or within the refresh buffer returns <see cref="DateTime.MinValue"/>
    /// so the token is not cached.
    /// </summary>
    private static DateTime _ComputeTokenExpiration(string token, DateTime now)
    {
        var fallback = now.AddMinutes(10);
        var parts = token.Split('.');

        if (parts.Length < 2)
        {
            return fallback;
        }

        try
        {
            using var document = JsonDocument.Parse(_Base64UrlDecode(parts[1]));

            if (
                document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("exp", out var expElement)
            )
            {
                return fallback;
            }

            if (!_TryReadUnixSeconds(expElement, out var exp))
            {
                return fallback;
            }

            if (exp < DateTimeOffset.MinValue.ToUnixTimeSeconds() || exp > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            {
                return fallback;
            }

            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime;

            return expiresAt > now + _RefreshBuffer ? expiresAt - _RefreshBuffer : DateTime.MinValue;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            // Malformed token payload — fall back to the conservative window.
        }

        return fallback;
    }

    private static bool _TryReadUnixSeconds(JsonElement expElement, out long exp)
    {
        if (expElement.ValueKind == JsonValueKind.Number)
        {
            return expElement.TryGetInt64(out exp);
        }

        if (expElement.ValueKind == JsonValueKind.String)
        {
            return long.TryParse(expElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out exp);
        }

        exp = 0;
        return false;
    }

    private static string _Base64UrlDecode(string value)
    {
        return Encoding.UTF8.GetString(Base64Url.DecodeFromChars(value));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
    }

    #endregion
}
