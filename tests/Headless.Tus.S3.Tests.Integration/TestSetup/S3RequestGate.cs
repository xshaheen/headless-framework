// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;

namespace Tests.TestSetup;

/// <summary>
/// An HTTP handler in the S3 client's pipeline that counts every request by S3 operation and can hold back one kind of
/// request for one key until the test releases it. Counting proves how many storage round trips a store operation
/// costs; holding lines up two writers racing on the same upload deterministically, as the Azure suite's blob write
/// gate does.
/// </summary>
internal sealed class S3RequestGate : DelegatingHandler
{
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _release = new(0);
    private readonly Channel<string> _arrivals = Channel.CreateUnbounded<string>();
    private volatile Func<HttpRequestMessage, bool>? _armed;
    private volatile Func<HttpRequestMessage, bool>? _fail;
    private volatile Func<HttpRequestMessage, bool>? _landThenReject;
    private volatile Func<HttpRequestMessage, bool>? _loseAnswer;
    private Action? _onAnswerLost;
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? _answer;
    private int _total;

    public S3RequestGate()
        : base(new SocketsHttpHandler()) { }

    /// <summary>The number of requests sent through this gate since the last <see cref="Reset" />.</summary>
    public int TotalRequests => Volatile.Read(ref _total);

    /// <summary>The number of requests of one <see cref="S3Operation" /> since the last <see cref="Reset" />.</summary>
    public int Count(string operation)
    {
        return _counts.GetValueOrDefault(operation);
    }

    /// <summary>A snapshot of the per-operation counts, for failure messages.</summary>
    public IReadOnlyDictionary<string, int> Counts => new Dictionary<string, int>(_counts, StringComparer.Ordinal);

    public void Reset()
    {
        _counts.Clear();
        Interlocked.Exchange(ref _total, 0);
    }

    /// <summary>
    /// Holds every request of <paramref name="operation" /> whose object key ends with <paramref name="keySuffix" />
    /// until <see cref="Disarm" />.
    /// </summary>
    public void Arm(string operation, string keySuffix)
    {
        Arm(request =>
            string.Equals(S3Operation.Of(request), operation, StringComparison.Ordinal)
            && (request.RequestUri?.AbsolutePath ?? "").EndsWith(keySuffix, StringComparison.Ordinal)
        );
    }

    /// <summary>Holds every request <paramref name="predicate" /> matches until <see cref="Disarm" />.</summary>
    public void Arm(Func<HttpRequestMessage, bool> predicate)
    {
        _armed = predicate;
    }

    public void Disarm()
    {
        _armed = null;
    }

    /// <summary>
    /// Answers every request <paramref name="predicate" /> matches with an S3 error the SDK does not retry, instead of
    /// sending it, so a test can make one storage call fail; <see langword="null" /> stops the failures.
    /// </summary>
    public void FailWhen(Func<HttpRequestMessage, bool>? predicate)
    {
        _fail = predicate;
    }

    /// <summary>
    /// Refuses every request after the first one <paramref name="isLast" /> matches, which goes through, so storage
    /// keeps what a process that stopped at that point leaves. <see cref="FailWhen" /> with <see langword="null" />
    /// lets requests through again.
    /// </summary>
    public void StopAfter(Func<HttpRequestMessage, bool> isLast)
    {
        var stopped = false;
        FailWhen(request =>
        {
            if (Volatile.Read(ref stopped))
            {
                return true;
            }

            if (isLast(request))
            {
                Volatile.Write(ref stopped, true);
            }

            return false;
        });
    }

    /// <summary>
    /// Lets the first request <paramref name="predicate" /> matches land, then runs <paramref name="cancel" /> before
    /// its answer reaches the client, as a caller that gives up at that point does.
    /// </summary>
    public void CancelBeforeAnswer(Func<HttpRequestMessage, bool> predicate, Action cancel)
    {
        _onAnswerLost = cancel;
        _loseAnswer = predicate;
    }

    /// <summary>
    /// Sends every request <paramref name="predicate" /> matches to the server, then answers it with a 412 instead of
    /// the server's response, as an SDK retry of a write whose response was lost would be answered;
    /// <see langword="null" /> stops it.
    /// </summary>
    public void LandThenRejectWhen(Func<HttpRequestMessage, bool>? predicate)
    {
        _landThenReject = predicate;
    }

    /// <summary>
    /// Refuses the first delete of <paramref name="key" />, on its own or in a batch. Storage deletes the other keys
    /// of a batch all the same and names the refused one in its answer; <paramref name="deleteAsync" /> deletes them.
    /// </summary>
    public void RefuseDeleteOnce(string key, Func<string, CancellationToken, Task> deleteAsync)
    {
        _answer = async (request, cancellationToken) =>
        {
            if (S3Operation.Of(request) is S3Operation.DeleteObject)
            {
                if (!(request.RequestUri?.AbsolutePath ?? "").EndsWith("/" + key, StringComparison.Ordinal))
                {
                    return null;
                }

                _answer = null;

                return _Error(request, HttpStatusCode.Forbidden, "AccessDenied", "Refused by the test gate");
            }

            if (S3Operation.Of(request) is not S3Operation.DeleteObjects)
            {
                return null;
            }

            var body = XDocument.Parse(
                await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            );
            var keys = body.Descendants().Where(e => e.Name.LocalName is "Key").Select(e => e.Value).ToList();

            if (!keys.Contains(key, StringComparer.Ordinal))
            {
                return null;
            }

            _answer = null;

            foreach (var other in keys.Where(other => !string.Equals(other, key, StringComparison.Ordinal)))
            {
                await deleteAsync(other, cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(
                    $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><DeleteResult><Error><Key>{key}</Key><Code>AccessDenied</Code><Message>Refused by the test gate</Message></Error></DeleteResult>",
                    Encoding.UTF8,
                    "application/xml"
                ),
            };
        };
    }

    /// <summary>Completes with the held request's key when one more matching request is waiting for release.</summary>
    public ValueTask<string> WaitForArrivalAsync(CancellationToken cancellationToken)
    {
        return _arrivals.Reader.ReadAsync(cancellationToken);
    }

    /// <summary>Lets exactly one held request proceed to the server.</summary>
    public void ReleaseOne()
    {
        _release.Release();
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        var operation = S3Operation.Of(request);
        _counts.AddOrUpdate(operation, 1, static (_, count) => count + 1);
        Interlocked.Increment(ref _total);

        if (_fail?.Invoke(request) == true)
        {
            return _Error(request, HttpStatusCode.BadRequest, "InvalidRequest", "Failed by the test gate");
        }

        if (_answer is { } answer && await answer(request, cancellationToken).ConfigureAwait(false) is { } answered)
        {
            return answered;
        }

        if (_landThenReject?.Invoke(request) == true)
        {
            using var landed = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            landed.EnsureSuccessStatusCode();

            return _Error(
                request,
                HttpStatusCode.PreconditionFailed,
                "PreconditionFailed",
                "At least one of the pre-conditions you specified did not hold"
            );
        }

        var armed = _armed;
        var key = request.RequestUri?.AbsolutePath ?? "";

        if (armed is not null && armed(request))
        {
            await _arrivals.Writer.WriteAsync(key, cancellationToken).ConfigureAwait(false);
            await _release.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (_loseAnswer?.Invoke(request) == true)
        {
            _loseAnswer = null;
            _onAnswerLost?.Invoke();

            if (cancellationToken.IsCancellationRequested)
            {
                response.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return response;
    }

    private static HttpResponseMessage _Error(
        HttpRequestMessage request,
        HttpStatusCode status,
        string code,
        string message
    )
    {
        return new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = new StringContent(
                $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>{code}</Code><Message>{message}</Message></Error>",
                Encoding.UTF8,
                "application/xml"
            ),
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _release.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Names the S3 operation an HTTP request performs, from its method, query, and headers.</summary>
internal static class S3Operation
{
    public const string PutObject = nameof(PutObject);
    public const string CopyObject = nameof(CopyObject);
    public const string GetObject = nameof(GetObject);
    public const string HeadObject = nameof(HeadObject);
    public const string DeleteObject = nameof(DeleteObject);
    public const string DeleteObjects = nameof(DeleteObjects);
    public const string ListObjectsV2 = nameof(ListObjectsV2);
    public const string CreateMultipartUpload = nameof(CreateMultipartUpload);
    public const string UploadPart = nameof(UploadPart);
    public const string UploadPartCopy = nameof(UploadPartCopy);
    public const string CompleteMultipartUpload = nameof(CompleteMultipartUpload);
    public const string AbortMultipartUpload = nameof(AbortMultipartUpload);
    public const string ListParts = nameof(ListParts);
    public const string ListMultipartUploads = nameof(ListMultipartUploads);
    public const string CreateBucket = nameof(CreateBucket);
    public const string DeleteBucket = nameof(DeleteBucket);
    public const string Other = nameof(Other);

    /// <summary>The part number an <see cref="UploadPart" /> request carries, or <see langword="null" />.</summary>
    public static int? PartNumber(HttpRequestMessage request)
    {
        foreach (var pair in (request.RequestUri?.Query ?? "").TrimStart('?').Split('&'))
        {
            if (pair.StartsWith("partNumber=", StringComparison.Ordinal))
            {
                return int.Parse(pair["partNumber=".Length..], CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    public static string Of(HttpRequestMessage request)
    {
        var query = _QueryKeys(request.RequestUri?.Query);
        var method = request.Method.Method;
        var copy = request.Headers.Contains("x-amz-copy-source");
        // The fixtures use path-style addressing, so a path with one segment addresses the bucket itself.
        var bucketLevel =
            (request.RequestUri?.AbsolutePath ?? "/").Trim('/').IndexOf('/', StringComparison.Ordinal) < 0;

        return method switch
        {
            "PUT" when bucketLevel && query.Count == 0 => CreateBucket,
            "DELETE" when bucketLevel && query.Count == 0 => DeleteBucket,
            "PUT" when query.Contains("partNumber") && copy => UploadPartCopy,
            "PUT" when query.Contains("partNumber") => UploadPart,
            "PUT" when query.Count == 0 && copy => CopyObject,
            "PUT" when query.Count == 0 => PutObject,
            "POST" when query.Contains("uploads") => CreateMultipartUpload,
            "POST" when query.Contains("uploadId") => CompleteMultipartUpload,
            "POST" when query.Contains("delete") => DeleteObjects,
            "DELETE" when query.Contains("uploadId") => AbortMultipartUpload,
            "DELETE" when query.Count == 0 => DeleteObject,
            "GET" when query.Contains("list-type") => ListObjectsV2,
            "GET" when query.Contains("uploadId") => ListParts,
            "GET" when query.Contains("uploads") => ListMultipartUploads,
            "GET" when query.Count == 0 => GetObject,
            "HEAD" => HeadObject,
            _ => Other,
        };
    }

    private static HashSet<string> _QueryKeys(string? query)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);

        if (string.IsNullOrEmpty(query))
        {
            return keys;
        }

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var key = separator < 0 ? pair : pair[..separator];

            // AWSSDK.S3 4.1.4 tags requests with an "x-id" operation hint (PutObject?x-id=PutObject). It names the
            // operation but is not one of S3's sub-resource keys, so counting it would read every object write as
            // a query-carrying request and classify it as Other.
            if (!string.Equals(key, "x-id", StringComparison.Ordinal))
            {
                keys.Add(key);
            }
        }

        return keys;
    }
}
