// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Text;
using Headless.Checks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Headless.Notifications.Internal;

/// <summary>
/// Shared HTTP callback intake logic used by both Minimal API (<c>MapNotificationCallback</c>) and MVC
/// (<c>ProcessNotificationCallbackAsync</c>): enforces a bounded raw body read, preserves raw bytes for provider
/// signature verification, parses form fields without mutating the payload, and maps processor outcomes to HTTP
/// status codes.
/// </summary>
internal static class NotificationCallbackHttpExecutor
{
    public static readonly object RawBodyMaxBytesItemKey = new();

    public readonly record struct ExecutionOutcome(int StatusCode, NotificationCallbackResult? Result);

    public static async Task<ExecutionOutcome> ExecuteAsync(
        HttpContext httpContext,
        string? fixedChannel,
        string? fixedProvider,
        string? explicitCallbackToken,
        NotificationCallbackEndpointOptions options,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(httpContext);
        Argument.IsNotNull(options);
        Argument.IsPositive(options.MaxBodyBytes, paramName: nameof(options));

        var effectiveMaxBodyBytes =
            httpContext.Items.TryGetValue(RawBodyMaxBytesItemKey, out var attrMaxObj) && attrMaxObj is int attrMaxBytes
                ? Math.Min(options.MaxBodyBytes, attrMaxBytes)
                : options.MaxBodyBytes;

        var channel = fixedChannel ?? _ReadRouteString(httpContext, options.ChannelRouteParameter);
        var provider = fixedProvider ?? _ReadRouteString(httpContext, options.ProviderRouteParameter);

        if (string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(provider))
        {
            return new ExecutionOutcome(
                StatusCodes.Status400BadRequest,
                new NotificationCallbackResult
                {
                    Outcome = NotificationCallbackOutcome.MalformedPayload,
                    FailureReason = "Channel and provider route parameters are required.",
                }
            );
        }

        if (httpContext.Request.ContentLength is { } declaredLength && declaredLength > effectiveMaxBodyBytes)
        {
            return new ExecutionOutcome(StatusCodes.Status413PayloadTooLarge, Result: null);
        }

        if (httpContext.Request.Body.CanSeek && httpContext.Request.Body.Position > 0)
        {
            httpContext.Request.Body.Position = 0;
        }

        var (tooLarge, rawBody) = await _ReadBoundedBodyAsync(
                httpContext.Request.Body,
                effectiveMaxBodyBytes,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (tooLarge)
        {
            return new ExecutionOutcome(StatusCodes.Status413PayloadTooLarge, Result: null);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var header in httpContext.Request.Headers)
        {
            headers[header.Key] = header.Value.ToString();
        }

        Dictionary<string, string>? queryParameters = null;

        if (httpContext.Request.Query.Count > 0)
        {
            queryParameters = [with(StringComparer.Ordinal)];

            foreach (var pair in httpContext.Request.Query)
            {
                queryParameters[pair.Key] = pair.Value.ToString();
            }
        }

        Dictionary<string, string>? formParameters = null;

        if (
            rawBody.Length > 0
            && httpContext.Request.ContentType is { } contentType
            && contentType.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
        )
        {
            var formText = Encoding.UTF8.GetString(rawBody);
            var parsed = QueryHelpers.ParseQuery(formText);
            formParameters = [with(StringComparer.Ordinal)];

            foreach (var pair in parsed)
            {
                formParameters[pair.Key] = pair.Value.ToString();
            }
        }
        else if (
            rawBody.Length > 0
            && httpContext.Request.HasFormContentType
            && MediaTypeHeaderValue.TryParse(httpContext.Request.ContentType, out var mediaType)
            && HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is { Length: > 0 } boundary
        )
        {
            formParameters = await _ParseMultipartFormFieldsAsync(rawBody, boundary, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (rawBody.Length == 0 && httpContext.Request.HasFormContentType)
        {
            // MVC's FormValueProviderFactory consumes unbuffered form bodies into Request.Form before the action
            // executes unless [NotificationCallbackRawBody] is applied. Fall back to Request.Form while still
            // enforcing effectiveMaxBodyBytes against the parsed form fields. Malformed or empty multipart bodies
            // leave formParameters null so the verifier can return 401/400 instead of 500.
            IFormCollection? form;

            try
            {
                form = await httpContext.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return new ExecutionOutcome(StatusCodes.Status413PayloadTooLarge, Result: null);
            }
            catch (Exception ex)
                when (ex is InvalidDataException or IOException && !cancellationToken.IsCancellationRequested)
            {
                form = null;
            }

            if (form is { Count: > 0 })
            {
                long estimatedBytes = 0;
                formParameters = [with(StringComparer.Ordinal)];

                foreach (var pair in form)
                {
                    var val = pair.Value.ToString();
                    estimatedBytes += Encoding.UTF8.GetByteCount(pair.Key) + Encoding.UTF8.GetByteCount(val) + 2;

                    if (estimatedBytes > effectiveMaxBodyBytes)
                    {
                        return new ExecutionOutcome(StatusCodes.Status413PayloadTooLarge, Result: null);
                    }

                    formParameters[pair.Key] = val;
                }
            }
        }

        // The processor reads a query token itself, under the same option the sender writes the link with.
        var callbackToken = explicitCallbackToken;

        if (string.IsNullOrWhiteSpace(callbackToken) && !string.IsNullOrWhiteSpace(options.TokenRouteParameter))
        {
            callbackToken = _ReadRouteString(httpContext, options.TokenRouteParameter);
        }

        string? tenantId = null;

        if (
            !string.IsNullOrWhiteSpace(options.TenantHeaderName)
            && httpContext.Request.Headers.TryGetValue(options.TenantHeaderName, out var tenantValues)
        )
        {
            var headerTenant = tenantValues.ToString();

            if (!string.IsNullOrWhiteSpace(headerTenant))
            {
                tenantId = headerTenant;
            }
        }

        var callbackRequest = new NotificationCallbackRequest
        {
            Provider = provider,
            Channel = channel,
            RawBody = rawBody,
            ContentType = httpContext.Request.ContentType,
            RawQueryString = httpContext.Request.QueryString.HasValue ? httpContext.Request.QueryString.Value : null,
            RequestPath = httpContext.Request.Path.Value,
            Headers = headers,
            QueryParameters = queryParameters,
            FormParameters = formParameters,
            CallbackToken = string.IsNullOrWhiteSpace(callbackToken) ? null : callbackToken,
            TenantId = tenantId,
        };

        var processor = httpContext.RequestServices.GetRequiredService<INotificationCallbackProcessor>();
        var result = await processor.ProcessAsync(callbackRequest, cancellationToken).ConfigureAwait(false);

        var statusCode = result.Outcome switch
        {
            NotificationCallbackOutcome.Applied or NotificationCallbackOutcome.AlreadyAtOrBeyond =>
                StatusCodes.Status200OK,
            NotificationCallbackOutcome.NotFound => options.NotFoundStatusCode,
            NotificationCallbackOutcome.InvalidSignature => StatusCodes.Status401Unauthorized,
            NotificationCallbackOutcome.MalformedPayload => StatusCodes.Status400BadRequest,
            NotificationCallbackOutcome.UnknownProvider => StatusCodes.Status404NotFound,
            NotificationCallbackOutcome.Unavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status400BadRequest,
        };

        return new ExecutionOutcome(statusCode, result);
    }

    private static string? _ReadRouteString(HttpContext context, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(parameterName))
        {
            return null;
        }

        return context.Request.RouteValues.TryGetValue(parameterName, out var value) ? value?.ToString() : null;
    }

    private static async Task<Dictionary<string, string>?> _ParseMultipartFormFieldsAsync(
        byte[] rawBody,
        string boundary,
        CancellationToken cancellationToken
    )
    {
        if (boundary.Length > FormOptions.DefaultMultipartBoundaryLengthLimit)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(rawBody, writable: false);
            var reader = new MultipartReader(boundary, stream);
            Dictionary<string, string>? fields = null;

            while (await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false) is { } section)
            {
                if (
                    !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || !disposition.IsFormDisposition()
                )
                {
                    continue;
                }

                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;

                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                using var valueReader = new StreamReader(
                    section.Body,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true
                );
                var value = await valueReader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                fields ??= [with(StringComparer.Ordinal)];
                fields[name] = value;
            }

            return fields;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static async Task<(bool TooLarge, byte[] Body)> _ReadBoundedBodyAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken
    )
    {
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent((int)Math.Min(8192L, (long)maxBytes + 1));

        try
        {
            var total = 0;

            while (true)
            {
                // Cap each read to one byte past maxBytes so FileBufferingReadStream never reads past its
                // MaxBodyBytes + 1 bufferLimit when detecting an oversized body.
                var maxRead = (int)Math.Min(chunk.Length, (long)maxBytes - total + 1);
                var read = await stream.ReadAsync(chunk.AsMemory(0, maxRead), cancellationToken).ConfigureAwait(false);

                if (read == 0)
                {
                    break;
                }

                total += read;

                if (total > maxBytes)
                {
                    return (TooLarge: true, []);
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return (TooLarge: false, buffer.ToArray());
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (TooLarge: true, []);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }
}
