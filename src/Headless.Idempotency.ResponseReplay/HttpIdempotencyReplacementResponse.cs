// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Checks;
using Headless.Serializer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Headless.Idempotency;

/// <summary>
/// A replacement HTTP response written into settled response-replay records when their original payload is scrubbed
/// (for example after subject erasure), encoded through the package's own response-replay binary frame so later
/// retries replay it verbatim without re-executing the endpoint handler.
/// </summary>
[PublicAPI]
public sealed class HttpIdempotencyReplacementResponse
{
    private static readonly JsonSerializerOptions _DefaultProblemDetailsJsonOptions =
        new Microsoft.AspNetCore.Http.Json.JsonOptions().SerializerOptions;

    /// <summary>Gets the HTTP status code to replay (for example <c>410</c> Gone). Must be between 100 and 599.</summary>
    public required int StatusCode { get; init; }

    /// <summary>Gets the response body bytes to replay. Defaults to an empty body.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>
    /// Gets the response headers to store and replay (for example <c>Content-Type: application/problem+json</c>).
    /// Replay still filters stored headers through <see cref="HttpIdempotencyOptions.ReplayHeaderAllowlist" />.
    /// </summary>
    public IReadOnlyDictionary<string, string[]>? Headers { get; init; }

    /// <summary>
    /// Creates a replacement response carrying a JSON-serialized <see cref="ProblemDetails" /> body with
    /// <c>Content-Type: application/problem+json</c>.
    /// </summary>
    /// <param name="problemDetails">
    /// The problem details to serialize. Its <see cref="ProblemDetails.Status" /> must be set to a valid HTTP status
    /// code (100–599).
    /// </param>
    /// <param name="serializerOptions">
    /// Optional serializer options; defaults to ASP.NET Core's <see cref="Microsoft.AspNetCore.Http.Json.JsonOptions" />
    /// serializer defaults.
    /// </param>
    /// <returns>The replacement response.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="problemDetails" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><see cref="ProblemDetails.Status" /> is missing or outside 100–599.</exception>
    public static HttpIdempotencyReplacementResponse FromProblemDetails(
        ProblemDetails problemDetails,
        JsonSerializerOptions? serializerOptions = null
    )
    {
        Argument.IsNotNull(problemDetails);

        if (problemDetails.Status is not { } statusCode || statusCode is < 100 or > 599)
        {
            throw new ArgumentException(
                "ProblemDetails.Status must be a valid HTTP status code between 100 and 599.",
                nameof(problemDetails)
            );
        }

        var options = serializerOptions ?? _DefaultProblemDetailsJsonOptions;
        var body = JsonSerializer.SerializeToUtf8Bytes(problemDetails, options.GetTypeInfo(typeof(ProblemDetails)));

        return new HttpIdempotencyReplacementResponse
        {
            StatusCode = statusCode,
            Body = body,
            Headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                [HeaderNames.ContentType] = ["application/problem+json"],
            },
        };
    }

    /// <summary>
    /// Encodes this replacement response into the response-replay binary frame (<c>headless.idempotency.response/v2</c>)
    /// as an <see cref="IdempotentResult" />.
    /// </summary>
    /// <returns>The encoded result ready to store in an idempotency record.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="StatusCode" /> is outside 100–599.</exception>
    /// <exception cref="ArgumentException">A header name is blank or its value array is <see langword="null" />.</exception>
    public IdempotentResult Encode()
    {
        Argument.IsInclusiveBetween(StatusCode, 100, 599);

        var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        if (Headers is not null)
        {
            foreach (var (name, values) in Headers)
            {
                Argument.IsNotNullOrWhiteSpace(name, paramName: nameof(Headers));
                Argument.IsNotNull(values, paramName: nameof(Headers));
                headers[name] = [.. values];
            }
        }

        using var frame = new PooledByteBufferWriter(Body.Length + 256);
        IdempotencyResponseSnapshot.WriteTo(frame, StatusCode, headers, Body.Span);

        return new IdempotentResult(frame.WrittenSpan.ToArray(), IdempotencyResponseSnapshot.Contract);
    }
}
