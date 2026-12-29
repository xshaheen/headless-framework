// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Headless.Checks;

namespace Headless.Testing;

/// <summary>
/// Asserts the "cross-tenant answers like a missing id" convention: a request for another tenant's resource must be
/// indistinguishable from a request for an id that does not exist.
/// </summary>
/// <remarks>
/// <para>
/// This is an application convention, not a framework invariant. The framework collapses only tenant-resolution
/// rejections to 404 (<c>g:tenant_resolution_failed</c>). It answers a tenant write-guard refusal with 409
/// <c>g:cross_tenant_write</c> and a request with no tenant context with 403 <c>g:tenant_required</c>. An
/// application that adopts the convention makes each endpoint answer 404 for another tenant's id, typically because
/// the tenant query filter hides the row before any authorization check can confirm it exists.
/// </para>
/// <para>
/// Send both requests from one client authenticated as the probing tenant (tenant B): the cross-tenant request
/// targets an id tenant A owns, the missing-id request targets an id no tenant owns.
/// </para>
/// </remarks>
public static class TenantIsolationHttpAssertions
{
    // ProblemDetails members the framework fills per request; they differ between any two responses.
    private static readonly string[] _DefaultIgnoredMembers = ["traceId", "timestamp", "instance"];

    // Codes are literals so this package does not reference Headless.Api or Headless.MultiTenancy.
    private const string _TenantRequiredCode = "g:tenant_required";
    private const string _CrossTenantWriteCode = "g:cross_tenant_write";

    private static readonly string[] _TenantResolutionRejectionCodes =
    [
        "g:tenant_resolution_failed",
        "g:tenant_unknown",
        "g:tenant_disabled",
        "g:tenant_identifier_mismatch",
        "g:tenant_identifier_invalid",
    ];

    // Stands in for each response's own request path, which framework 404 details quote.
    private const string _PathPlaceholder = "{path}";

    /// <summary>Top-level JSON members removed from both bodies before they are compared.</summary>
    public static IReadOnlyList<string> DefaultIgnoredMembers => _DefaultIgnoredMembers;

    /// <summary>
    /// Sends a GET for <paramref name="crossTenantUri"/> and one for <paramref name="missingUri"/>, and asserts both
    /// answer 404 with the same content type, entity-metadata headers (<c>ETag</c>, <c>Last-Modified</c>,
    /// <c>Location</c>), and body once per-request members are removed.
    /// </summary>
    /// <param name="client">A client authenticated as the probing tenant.</param>
    /// <param name="crossTenantUri">A URI naming a resource another tenant owns.</param>
    /// <param name="missingUri">A URI naming a resource that does not exist.</param>
    /// <param name="ignoredMembers">
    /// Top-level JSON members to ignore in addition to <see cref="DefaultIgnoredMembers"/>, such as an application's
    /// own correlation id.
    /// </param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>A task that faults with an assertion failure when the convention does not hold.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="crossTenantUri"/> and <paramref name="missingUri"/> are equal.
    /// </exception>
    public static Task ShouldAnswerNotFoundAcrossTenantsAsync(
        HttpClient client,
        string crossTenantUri,
        string missingUri,
        IEnumerable<string>? ignoredMembers = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(crossTenantUri);
        Argument.IsNotNullOrWhiteSpace(missingUri);

        if (string.Equals(crossTenantUri, missingUri, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"crossTenantUri and missingUri must refer to different resources (both were \"{crossTenantUri}\").",
                nameof(missingUri)
            );
        }

        return ShouldAnswerNotFoundAcrossTenantsAsync(
            client,
            () => new HttpRequestMessage(HttpMethod.Get, crossTenantUri),
            () => new HttpRequestMessage(HttpMethod.Get, missingUri),
            ignoredMembers,
            cancellationToken
        );
    }

    /// <summary>
    /// Sends the request <paramref name="crossTenantRequest"/> builds and the one <paramref name="missingRequest"/>
    /// builds, and asserts both answer 404 with the same content type, entity-metadata headers (<c>ETag</c>,
    /// <c>Last-Modified</c>, <c>Location</c>), and body once per-request members are removed. Use this overload for
    /// verbs other than GET or requests with a body.
    /// </summary>
    /// <param name="client">A client authenticated as the probing tenant.</param>
    /// <param name="crossTenantRequest">Builds a request for a resource another tenant owns.</param>
    /// <param name="missingRequest">Builds the same request for a resource that does not exist.</param>
    /// <param name="ignoredMembers">
    /// Top-level JSON members to ignore in addition to <see cref="DefaultIgnoredMembers"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>A task that faults with an assertion failure when the convention does not hold.</returns>
    /// <exception cref="ArgumentException">
    /// Both factories build identical contentless requests with the same method, URI, and headers.
    /// </exception>
    public static async Task ShouldAnswerNotFoundAcrossTenantsAsync(
        HttpClient client,
        Func<HttpRequestMessage> crossTenantRequest,
        Func<HttpRequestMessage> missingRequest,
        IEnumerable<string>? ignoredMembers = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(client);
        Argument.IsNotNull(crossTenantRequest);
        Argument.IsNotNull(missingRequest);

        string[] ignored = [.. _DefaultIgnoredMembers, .. ignoredMembers ?? []];

        // The control runs first: when a missing id is not a 404, an equal cross-tenant answer proves nothing.
        var missing = await _SendAsync(
                client,
                missingRequest,
                previous: null,
                previousParamName: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (_DescribeTenantContext(missing) is { } missingContext)
        {
            HttpAssertionSupport.Fail(missingContext);
        }

        if (missing.Status != HttpStatusCode.NotFound)
        {
            HttpAssertionSupport.Fail(
                $"Expected the missing-id control {missing.Target} to answer 404, but it answered "
                    + $"{HttpAssertionSupport.Format(missing.Status)}. The route does not answer 404 for an id that does not exist, so "
                    + "comparing the cross-tenant answer with it proves nothing."
            );
        }

        var cross = await _SendAsync(
                client,
                crossTenantRequest,
                missing.Shape,
                nameof(missingRequest),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (_DescribeTenantContext(cross) is { } crossContext)
        {
            HttpAssertionSupport.Fail(crossContext);
        }

        if (cross.Status != HttpStatusCode.NotFound)
        {
            HttpAssertionSupport.Fail(_DescribeStatus(cross));
        }

        if (!string.Equals(cross.MediaType, missing.MediaType, StringComparison.OrdinalIgnoreCase))
        {
            HttpAssertionSupport.Fail(
                $"Expected {cross.Target} to answer like the missing id {missing.Target}, but the content types "
                    + $"differ: \"{cross.MediaType}\" versus \"{missing.MediaType}\". A difference lets a caller tell "
                    + "another tenant's id from a missing one."
            );
        }

        _AssertEntityMetadataHeadersEqual(cross, missing);

        var crossBody = _Normalize(cross, ignored);
        var missingBody = _Normalize(missing, ignored);

        if (!_BodiesEqual(crossBody, missingBody))
        {
            HttpAssertionSupport.Fail(
                $"Expected {cross.Target} to answer like the missing id {missing.Target}, but the 404 bodies differ "
                    + $"after removing [{string.Join(", ", ignored)}] and replacing each request's path with "
                    + $"{_PathPlaceholder}. A difference lets a caller tell another "
                    + $"tenant's id from a missing one.{Environment.NewLine}Cross-tenant: {_Display(crossBody)}"
                    + $"{Environment.NewLine}Missing id:   {_Display(missingBody)}"
            );
        }
    }

    private static string _DescribeStatus(Answer cross)
    {
        var code = HttpAssertionSupport.ReadErrorCodes(cross.Body);
        var status = HttpAssertionSupport.Format(cross.Status);
        var prefix = $"Expected {cross.Target} to answer 404 like a missing id, but it answered {status}";

        if (cross.Status.IsSuccessStatusCode())
        {
            return $"{prefix}: it returned another tenant's resource.";
        }

        if (cross.Status == HttpStatusCode.Conflict && code.Contains(_CrossTenantWriteCode, StringComparer.Ordinal))
        {
            return $"{prefix} {_CrossTenantWriteCode}. That is the framework's tenant write guard refusing the "
                + "write, not the 404 convention: the endpoint reached another tenant's row before the guard stopped "
                + "it. Load the row through the tenant query filter so the endpoint answers 404 first.";
        }

        if (cross.Status == HttpStatusCode.Forbidden)
        {
            return $"{prefix}. A 403 confirms the resource exists in another tenant: an existence leak under the "
                + "404 convention.";
        }

        return $"{prefix}.";
    }

    // Framework answers that mean the request never reached the endpoint in the probing tenant's context. They are
    // test-setup problems, not leaks, and a 404 one would otherwise match the other request and pass.
    private static string? _DescribeTenantContext(Answer answer)
    {
        var codes = HttpAssertionSupport.ReadErrorCodes(answer.Body);
        var status = HttpAssertionSupport.Format(answer.Status);

        if (codes.Contains(_TenantRequiredCode, StringComparer.Ordinal))
        {
            return $"Expected {answer.Target} to reach the endpoint as the probing tenant, but it answered {status} "
                + $"{_TenantRequiredCode}. That is the framework's answer to a request with no tenant context, not a "
                + "cross-tenant leak. Authenticate the client as the probing tenant so the request carries a tenant.";
        }

        if (
            _TenantResolutionRejectionCodes.FirstOrDefault(code => codes.Contains(code, StringComparer.Ordinal)) is
            { } resolutionCode
        )
        {
            return $"Expected {answer.Target} to reach the endpoint as the probing tenant, but it answered {status} "
                + $"{resolutionCode}. Tenant resolution rejected the request before the endpoint ran, so "
                + "matching 404s would prove nothing. Seed the probing tenant in the tenant catalog, or send the "
                + "request under an identifier that matches the client's tenant claim.";
        }

        return null;
    }

    private static void _AssertEntityMetadataHeadersEqual(Answer cross, Answer missing)
    {
        _AssertHeaderEqual("ETag", cross.ETag, missing.ETag, cross.Target, missing.Target);
        _AssertHeaderEqual("Last-Modified", cross.LastModified, missing.LastModified, cross.Target, missing.Target);
        _AssertHeaderEqual(
            "Location",
            _NormalizePath(cross.Location, cross.Path),
            _NormalizePath(missing.Location, missing.Path),
            cross.Target,
            missing.Target
        );
    }

    private static void _AssertHeaderEqual(
        string headerName,
        string? crossValue,
        string? missingValue,
        string crossTarget,
        string missingTarget
    )
    {
        if (string.Equals(crossValue, missingValue, StringComparison.Ordinal))
        {
            return;
        }

        HttpAssertionSupport.Fail(
            $"Expected {crossTarget} to answer like the missing id {missingTarget}, but the {headerName} headers "
                + $"differ: {_FormatHeader(crossValue)} versus {_FormatHeader(missingValue)}. A difference in entity "
                + "metadata lets a caller tell another tenant's id from a missing one."
        );
    }

    private static string _FormatHeader(string? value) => value is null ? "<none>" : $"\"{value}\"";

    private static string? _NormalizePath(string? value, string path)
    {
        if (value is null || path.Length <= 1)
        {
            return value;
        }

        var unescaped = Uri.UnescapeDataString(path);
        return value
            .Replace(path, _PathPlaceholder, StringComparison.Ordinal)
            .Replace(unescaped, _PathPlaceholder, StringComparison.Ordinal);
    }

    private static async Task<Answer> _SendAsync(
        HttpClient client,
        Func<HttpRequestMessage> createRequest,
        RequestShape? previous,
        string? previousParamName,
        CancellationToken cancellationToken
    )
    {
        using var request = createRequest();
        var target = $"{request.Method} {request.RequestUri}";
        var shape = RequestShape.From(request, client.BaseAddress);

        if (previous is not null && shape.IsIdenticalContentlessRequest(previous))
        {
            throw new ArgumentException(
                $"crossTenantRequest and missingRequest must target different resources (both built identical contentless request \"{target}\").",
                previousParamName
            );
        }

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        // HttpClient resolves a relative URI against its base address while sending, so the URI is absolute here.
        var uri = request.RequestUri;
        var path =
            uri is null ? ""
            : uri.IsAbsoluteUri ? uri.AbsolutePath
            : uri.OriginalString.Split('?')[0];

        var etag = response.Headers.TryGetValues("ETag", out var etagValues) ? string.Join(", ", etagValues) : null;
        var lastModified = response.Content.Headers.TryGetValues("Last-Modified", out var lastModifiedValues)
            ? string.Join(", ", lastModifiedValues)
            : null;
        var location = response.Headers.TryGetValues("Location", out var locationValues)
            ? string.Join(", ", locationValues)
            : null;

        return new Answer(
            target,
            path,
            response.StatusCode,
            response.Content.Headers.ContentType?.MediaType,
            body,
            etag,
            lastModified,
            location,
            shape
        );
    }

    private static object _Normalize(Answer answer, string[] ignored)
    {
        // The two requests name different ids, so a detail that quotes the request path (the framework's
        // endpoint-not-found text does) differs for that reason alone. A root path is too short to replace safely.
        string[] paths = answer.Path.Length > 1 ? [answer.Path, Uri.UnescapeDataString(answer.Path)] : [];
        JsonNode? node;

        try
        {
            node = JsonNode.Parse(answer.Body);
        }
        catch (JsonException)
        {
            return paths.Aggregate(answer.Body, (text, path) =>
                text.Replace(path, _PathPlaceholder, StringComparison.Ordinal)
            );
        }

        if (node is JsonObject json)
        {
            foreach (var member in ignored)
            {
                json.Remove(member);
            }
        }

        foreach (var path in paths)
        {
            _ReplacePath(node, path);
        }

        return (object?)node ?? answer.Body;
    }

    private static void _ReplacePath(JsonNode? node, string path)
    {
        if (node is JsonObject json)
        {
            foreach (var name in json.Select(member => member.Key).ToArray())
            {
                if (_WithoutPath(json[name], path) is { } replaced)
                {
                    json[name] = replaced;
                }
                else
                {
                    _ReplacePath(json[name], path);
                }
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (_WithoutPath(array[i], path) is { } replaced)
                {
                    array[i] = replaced;
                }
                else
                {
                    _ReplacePath(array[i], path);
                }
            }
        }
    }

    private static JsonValue? _WithoutPath(JsonNode? node, string path)
    {
        return
            node is JsonValue value
            && value.TryGetValue<string>(out var text)
            && text.Contains(path, StringComparison.Ordinal)
            ? JsonValue.Create(text.Replace(path, _PathPlaceholder, StringComparison.Ordinal))
            : null;
    }

    private static bool _BodiesEqual(object cross, object missing)
    {
        return (cross, missing) switch
        {
            (JsonNode a, JsonNode b) => JsonNode.DeepEquals(a, b),
            (string a, string b) => string.Equals(a, b, StringComparison.Ordinal),
            _ => false,
        };
    }

    private static string _Display(object body) => body is JsonNode node ? node.ToJsonString() : $"\"{body}\"";

    private sealed record Answer(
        string Target,
        string Path,
        HttpStatusCode Status,
        string? MediaType,
        string Body,
        string? ETag,
        string? LastModified,
        string? Location,
        RequestShape Shape
    );

    private sealed record RequestShape(
        HttpMethod Method,
        string Uri,
        bool HasContent,
        (string Name, string Value)[] Headers
    )
    {
        public static RequestShape From(HttpRequestMessage request, Uri? baseAddress)
        {
            var resolved =
                request.RequestUri is null ? string.Empty
                : request.RequestUri.IsAbsoluteUri ? request.RequestUri.OriginalString
                : baseAddress is not null ? new Uri(baseAddress, request.RequestUri).OriginalString
                : request.RequestUri.OriginalString;

            var headers = request
                .Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
                .Select(h => (h.Key.ToLowerInvariant(), string.Join(',', h.Value)))
                .ToArray();

            return new RequestShape(request.Method, resolved, request.Content is not null, headers);
        }

        public bool IsIdenticalContentlessRequest(RequestShape other)
        {
            return !HasContent
                && !other.HasContent
                && Method == other.Method
                && string.Equals(Uri, other.Uri, StringComparison.Ordinal)
                && Headers.AsSpan().SequenceEqual(other.Headers);
        }
    }
}
