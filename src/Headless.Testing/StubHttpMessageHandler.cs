// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Headless.Checks;

namespace Headless.Testing;

/// <summary>
/// Thread-safe <see cref="HttpMessageHandler"/> for unit and integration tests that eagerly captures every outgoing
/// request (including headers and buffered body before disposal) and responds through a caller-supplied delegate,
/// canned response, exception factory, or scripted response sequence.
/// </summary>
public sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private static readonly object _ConsumedSentinel = new();

    private readonly Func<
        HttpRequestMessage,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>
    > _selectHandler;
    private readonly Lock _lock = new();
    private readonly List<RecordedHttpRequest> _requests = [];
    private readonly ConditionalWeakTable<HttpContent, object> _consumedOneTimeContents = [];

    /// <summary>Creates a handler backed by an async response delegate.</summary>
    /// <param name="handler">Produces the <see cref="HttpResponseMessage"/> for each request.</param>
    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        Argument.IsNotNull(handler);
        _selectHandler = _ => handler;
    }

    /// <summary>Creates a handler backed by a synchronous response delegate.</summary>
    /// <param name="handler">Produces the <see cref="HttpResponseMessage"/> for each request.</param>
    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        Argument.IsNotNull(handler);
        _selectHandler = _ => asyncHandler;

        Task<HttpResponseMessage> asyncHandler(HttpRequestMessage request, CancellationToken _) =>
            Task.FromResult(handler(request));
    }

    /// <summary>Creates a handler that answers every request with a fresh response holding the given status and optional body.</summary>
    /// <param name="statusCode">HTTP status code to return. Defaults to <see cref="HttpStatusCode.OK"/>.</param>
    /// <param name="content">Optional response body text. When <see langword="null"/>, no content is attached.</param>
    /// <param name="mediaType">Media type used when <paramref name="content"/> is provided. Defaults to <c>application/json</c>.</param>
    public StubHttpMessageHandler(
        HttpStatusCode statusCode = HttpStatusCode.OK,
        string? content = null,
        string mediaType = "application/json"
    )
    {
        Argument.IsNotNullOrWhiteSpace(mediaType);
        _selectHandler = _ => asyncHandler;

        Task<HttpResponseMessage> asyncHandler(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(statusCode);

            if (content is not null)
            {
                response.Content = new StringContent(content, Encoding.UTF8, mediaType);
            }

            return Task.FromResult(response);
        }
    }

    private StubHttpMessageHandler(
        Func<HttpRequestMessage, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> selectHandler
    )
    {
        _selectHandler = selectHandler;
    }

    /// <summary>Creates a handler that throws <paramref name="exception"/> for every request.</summary>
    public static StubHttpMessageHandler FromException(Exception exception)
    {
        Argument.IsNotNull(exception);
        return new StubHttpMessageHandler((_, _) => Task.FromException<HttpResponseMessage>(exception));
    }

    /// <summary>Creates a handler that invokes <paramref name="exceptionFactory"/> and throws its result for every request.</summary>
    public static StubHttpMessageHandler FromException(Func<HttpRequestMessage, Exception> exceptionFactory)
    {
        Argument.IsNotNull(exceptionFactory);
        return new StubHttpMessageHandler(
            (request, _) => Task.FromException<HttpResponseMessage>(exceptionFactory(request))
        );
    }

    /// <summary>
    /// Creates a handler that replays <paramref name="handlers"/> in order, throwing <see cref="InvalidOperationException"/>
    /// if more requests arrive than handlers supplied.
    /// </summary>
    public static StubHttpMessageHandler FromSequence(
        IEnumerable<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> handlers
    )
    {
        Argument.IsNotNull(handlers);
        var queue = new Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>();

        foreach (var item in handlers)
        {
            Argument.IsNotNull(item, nameof(handlers));
            queue.Enqueue(item);
        }

        // Dequeue runs inside SendAsync's _lock alongside _requests.Add so scripted responses match Requests order.
        return new StubHttpMessageHandler(request =>
        {
            if (!queue.TryDequeue(out var next))
            {
                throw new InvalidOperationException(
                    $"StubHttpMessageHandler received an unexpected request ({request.Method} {request.RequestUri}) after all scripted responses were consumed."
                );
            }

            return next;
        });
    }

    /// <summary>
    /// Creates a handler that replays <paramref name="responses"/> in order, throwing <see cref="InvalidOperationException"/>
    /// if more requests arrive than responses supplied.
    /// </summary>
    public static StubHttpMessageHandler FromSequence(params HttpResponseMessage[] responses)
    {
        Argument.IsNotNull(responses);
        return FromSequence(
            responses.Select<
                HttpResponseMessage,
                Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>
            >(response =>
            {
                Argument.IsNotNull(response, nameof(responses));
                return (_, _) => Task.FromResult(response);
            })
        );
    }

    /// <summary>Gets the number of requests received since creation or the last <see cref="Clear"/>.</summary>
    public int CallCount
    {
        get
        {
            lock (_lock)
            {
                return _requests.Count;
            }
        }
    }

    /// <summary>Gets a snapshot of all requests received since creation or the last <see cref="Clear"/>, in arrival order.</summary>
    public IReadOnlyList<RecordedHttpRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Clears all recorded requests and resets <see cref="CallCount"/> to zero.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _requests.Clear();
        }
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var recorded = await _CaptureAsync(request, cancellationToken).ConfigureAwait(false);
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> selected;

        lock (_lock)
        {
            _requests.Add(recorded);
            selected = _selectHandler(request);
        }

        var response = await selected(request, cancellationToken).ConfigureAwait(false);
        response.RequestMessage ??= request;
        return response;
    }

    private async Task<RecordedHttpRequest> _CaptureAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var header in request.Headers)
        {
            headers[header.Key] = [.. header.Value];
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = [.. header.Value];
            }
        }

        byte[]? bodyBytes = null;
        string? body = null;

        if (request.Content is not null)
        {
            // Reading ContentLength calls HttpContent.TryComputeLength without opening or caching a content stream.
            // For StreamContent, TryComputeLength succeeds only when the underlying stream is seekable.
            var originalContentLength = request.Content.Headers.ContentLength;

            if (request.Content is StreamContent)
            {
                if (_consumedOneTimeContents.TryGetValue(request.Content, out _))
                {
                    throw new InvalidOperationException("The stream was already consumed. It cannot be read again.");
                }

                if (originalContentLength is null)
                {
                    _consumedOneTimeContents.AddOrUpdate(request.Content, _ConsumedSentinel);
                }
            }

            await request.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
            bodyBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);

            if (originalContentLength is null)
            {
                request.Content.Headers.ContentLength = null;
            }

            body = _DecodeBody(bodyBytes, request.Content.Headers.ContentType?.CharSet);
        }

        return new RecordedHttpRequest(request.Method, request.RequestUri, headers, body) { BodyBytes = bodyBytes };
    }

    private static string _DecodeBody(byte[] bytes, string? charSet)
    {
        var encoding = Encoding.UTF8;

        if (!string.IsNullOrWhiteSpace(charSet))
        {
            try
            {
                encoding = Encoding.GetEncoding(charSet.Trim().Trim('"'));
            }
            catch (ArgumentException)
            {
                encoding = Encoding.UTF8;
            }
        }

        return encoding.GetString(bytes);
    }
}
