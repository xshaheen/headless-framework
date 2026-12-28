// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Adds the responses the server writes before the handler runs, when it cannot read the request: 400 for an operation
/// that binds a body or a route, query, header, or form value; 413 for an operation with a request body; and for an
/// endpoint that requires antiforgery validation, the token header and its 400, or the 400 of the cross-site check.
/// </summary>
/// <remarks>
/// <para>
/// A value that fails to bind raises <c>BadHttpRequestException</c>, which the Headless exception handler writes as a
/// 400 problem; a body over the server's size limit raises it with 413. An endpoint with
/// <see cref="IRequestSizeLimitMetadata"/> that lifts the limit gets no 413, and one that sets a limit names it. An
/// invalid antiforgery token ends the request with 400, which the status-codes rewriter turns into a problem. The token
/// header is optional: the form field <see cref="AntiforgeryOptions.FormFieldName"/> may carry the token instead. An
/// app that registers no antiforgery services still refuses a form that a browser sends from another site, because
/// <c>WebApplication</c> adds <see cref="ICsrfProtection"/> by itself.
/// </para>
/// <para>
/// Every response starts without content; <see cref="ProblemDetailsTransformer"/> types it later. A status the
/// operation already documents keeps its own description.
/// </para>
/// </remarks>
internal sealed class RequestReadingResponseTransformer : IOpenApiOperationTransformer
{
    private static readonly BindingSource[] _BoundSources =
    [
        BindingSource.Path,
        BindingSource.Query,
        BindingSource.Header,
        BindingSource.Body,
        BindingSource.Form,
        BindingSource.FormFile,
        BindingSource.ModelBinding,
    ];

    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var description = context.Description;
        var reasons = new List<string>(2);

        if (_BindsRequest(description))
        {
            reasons.Add("a parameter or the body is missing, malformed, or of the wrong type");
        }

        var requiresAntiforgery = _RequiresAntiforgery(description);

        if (requiresAntiforgery && _GetAntiforgeryOptions(context.ApplicationServices) is { } antiforgery)
        {
            reasons.Add("the antiforgery token is missing or invalid");

            if (!string.IsNullOrWhiteSpace(antiforgery.HeaderName))
            {
                HttpContractTransformer.Apply(
                    operation,
                    new HttpContractMetadata
                    {
                        RequestHeaders =
                        [
                            new HttpRequestHeaderDescription(
                                antiforgery.HeaderName,
                                required: false,
                                $"The antiforgery request token. Send it in this header or in the {antiforgery.FormFieldName} form field."
                            ),
                        ],
                    }
                );
            }
        }
        else if (requiresAntiforgery && _HasCrossSiteCheck(context.ApplicationServices))
        {
            reasons.Add("a browser sent it from another site");
        }

        if (reasons.Count > 0)
        {
            (operation.Responses ??= []).TryAdd(
                OpenApiStatusCodes.BadRequest,
                new OpenApiResponse
                {
                    Description = $"Bad Request - The request could not be read: {string.Join("; or ", reasons)}.",
                }
            );
        }

        if (operation.RequestBody is not null && _HasBodySizeLimit(description, out var limit))
        {
            (operation.Responses ??= []).TryAdd(
                OpenApiStatusCodes.PayloadTooLarge,
                new OpenApiResponse
                {
                    Description = limit is { } bytes
                        ? $"Payload Too Large - The request body is larger than {bytes.ToString(CultureInfo.InvariantCulture)} bytes."
                        : "Payload Too Large - The request body is larger than the server accepts.",
                }
            );
        }

        return Task.CompletedTask;
    }

    private static bool _BindsRequest(ApiDescription description)
    {
        return description.ParameterDescriptions.Any(parameter =>
            parameter.Source is { } source && Array.Exists(_BoundSources, bound => bound == source)
        );
    }

    // The innermost metadata wins, as it does for the antiforgery middleware: DisableAntiforgery() after a form
    // parameter turns validation off. MVC [ValidateAntiForgeryToken] and [AutoValidateAntiforgeryToken] register as
    // filter factories rather than IAntiforgeryMetadata, with the most effective IAntiforgeryPolicy filter winning.
    private static bool _RequiresAntiforgery(ApiDescription description)
    {
        var metadata = description.GetEndpointMetadata().OfType<IAntiforgeryMetadata>().LastOrDefault();

        // MVC antiforgery filters evaluate IAntiforgeryPolicy independently of AntiforgeryMiddleware's
        // IAntiforgeryMetadata, so only a positive metadata match short-circuits; a false metadata still checks filters.
        if (metadata is { RequiresValidation: true })
        {
            return true;
        }

        var filters = description.ActionDescriptor.FilterDescriptors;

        if (filters is not { Count: > 0 })
        {
            return false;
        }

        FilterDescriptor? effective = null;

        foreach (var descriptor in filters)
        {
            if (
                descriptor.Filter
                is not (
                    ValidateAntiForgeryTokenAttribute
                    or AutoValidateAntiforgeryTokenAttribute
                    or IgnoreAntiforgeryTokenAttribute
                    or IAntiforgeryPolicy
                )
            )
            {
                continue;
            }

            if (
                effective is null
                || descriptor.Order > effective.Order
                || (descriptor.Order == effective.Order && descriptor.Scope >= effective.Scope)
            )
            {
                effective = descriptor;
            }
        }

        return effective?.Filter switch
        {
            IgnoreAntiforgeryTokenAttribute => false,
            ValidateAntiForgeryTokenAttribute => true,
            AutoValidateAntiforgeryTokenAttribute => !_IsSafeHttpMethod(description.HttpMethod),
            _ => false,
        };
    }

    private static bool _IsSafeHttpMethod(string? method)
    {
        return string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, HttpMethods.Head, StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, HttpMethods.Options, StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, HttpMethods.Trace, StringComparison.OrdinalIgnoreCase);
    }

    private static AntiforgeryOptions? _GetAntiforgeryOptions(IServiceProvider services)
    {
        return services.GetService<IAntiforgery>() is null
            ? null
            : services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;
    }

    // WebApplication leaves its cross-site check out when this setting is "true" or "1".
    private static bool _HasCrossSiteCheck(IServiceProvider services)
    {
        var disabled = services.GetService<IConfiguration>()?["DisableCsrfProtection"];

        return services.GetService<ICsrfProtection>() is not null
            && !string.Equals(disabled, "true", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(disabled, "1", StringComparison.Ordinal);
    }

    // False when the endpoint lifts the limit; otherwise the endpoint's own limit, or null when the server's applies.
    private static bool _HasBodySizeLimit(ApiDescription description, out long? limit)
    {
        var metadata = description.GetEndpointMetadata().OfType<IRequestSizeLimitMetadata>().LastOrDefault();
        limit = metadata?.MaxRequestBodySize;

        return metadata is null || limit is not null;
    }
}
