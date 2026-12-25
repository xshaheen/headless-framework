// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;

namespace Tests;

/// <summary>
/// The connection a storage SDK sends its requests over, which a test can break at one request. The SDK takes it for a
/// network failure and sends that request again, so storage can get the same write twice.
/// </summary>
public sealed class BreakableConnection() : DelegatingHandler(new SocketsHttpHandler())
{
    private Func<HttpRequestMessage, bool>? _losesAnswer;
    private Func<HttpRequestMessage, bool>? _isLate;
    private HttpRequestMessage? _late;

    /// <summary>Whether the connection broke at a request a test named.</summary>
    public bool HasBroken { get; private set; }

    /// <summary>
    /// Breaks the connection at the next request <paramref name="isNext"/> accepts, after storage carried it out and
    /// before the answer arrives.
    /// </summary>
    public void LoseNextAnswer(Func<HttpRequestMessage, bool> isNext)
    {
        _losesAnswer = isNext;
    }

    /// <summary>
    /// Breaks the connection at the next request <paramref name="isNext"/> accepts, while the request is still on its
    /// way. Storage gets it when the test calls <see cref="DeliverLateAsync"/>.
    /// </summary>
    public void DelayNext(Func<HttpRequestMessage, bool> isNext)
    {
        _isLate = isNext;
    }

    /// <summary>Lets the delayed request arrive, and returns the status storage answers it with.</summary>
    public async Task<HttpStatusCode> DeliverLateAsync(CancellationToken cancellationToken)
    {
        var request = _late ?? throw new InvalidOperationException("No request is on its way.");
        using var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        return response.StatusCode;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        if (_isLate?.Invoke(request) == true)
        {
            _isLate = null;
            _late = await _CopyAsync(request, cancellationToken).ConfigureAwait(false);

            throw _Break();
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (_losesAnswer?.Invoke(request) == true)
        {
            _losesAnswer = null;
            response.Dispose();

            throw _Break();
        }

        return response;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _late?.Dispose();
        }

        base.Dispose(disposing);
    }

    // What HttpClient throws when a socket closes, which every storage SDK retries.
    private HttpRequestException _Break()
    {
        HasBroken = true;

        return new HttpRequestException(
            "An error occurred while sending the request.",
            new IOException("The connection broke before the answer arrived.")
        );
    }

    // The SDK disposes the request it sent, so the one still on its way is a copy, signature included.
    private static async Task<HttpRequestMessage> _CopyAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        var copy = new HttpRequestMessage(request.Method, request.RequestUri);

        foreach (var (name, values) in request.Headers.NonValidated)
        {
            copy.Headers.TryAddWithoutValidation(name, values);
        }

        if (request.Content is { } content)
        {
            copy.Content = new ByteArrayContent(
                await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
            );

            foreach (var (name, values) in content.Headers.NonValidated)
            {
                copy.Content.Headers.TryAddWithoutValidation(name, values);
            }
        }

        return copy;
    }
}
