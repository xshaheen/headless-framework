// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Headless.Idempotency;

/// <summary>
/// Describes what the idempotency middleware adds to an endpoint's HTTP contract, as <see cref="HttpContractMetadata"/>
/// that API documentation renders without knowing about idempotency.
/// </summary>
/// <remarks>
/// It mirrors the middleware: the key header named by the application-level <see cref="HttpIdempotencyOptions.HeaderName"/>
/// (the middleware ignores a per-endpoint one), the 400 for a missing or malformed key, the 409 for a key another
/// attempt still holds (with <c>Retry-After</c>), the reused-key 409 or 422 of
/// <see cref="HttpIdempotencyOptions.MismatchStatusCode"/>, the 413 of <see cref="OversizeBehavior.Reject"/>, and
/// <c>Idempotent-Replayed</c> on replayed success responses. The options are read once, when the endpoint's conventions
/// run.
/// </remarks>
internal static class HttpIdempotencyContract
{
    /// <summary>Attaches, or refreshes, the contract of an endpoint that declared idempotency overrides.</summary>
    /// <param name="endpoint">The endpoint being built.</param>
    /// <remarks>
    /// <c>RequireIdempotencyKey()</c>, <c>WithIdempotency(...)</c>, and <c>DisableResponseReplay()</c> each run it right
    /// after adding their metadata, so the last run sees every override of the endpoint, its route group's included,
    /// and replaces the contract the earlier runs attached. An endpoint carrying
    /// <see cref="DisableResponseReplayAttribute"/> ends with no contract, whichever ran last. It is a plain convention
    /// rather than a <c>Finally</c> one because a convention builder need not implement <c>Finally</c>.
    /// </remarks>
    public static void Attach(EndpointBuilder endpoint)
    {
        if (endpoint.Metadata.OfType<AttachedContract>().FirstOrDefault() is { } previous)
        {
            endpoint.Metadata.Remove(previous.Contract);
            endpoint.Metadata.Remove(previous);
        }

        // The middleware passes an opted-out endpoint's requests straight through, so it has no contract to describe.
        if (endpoint.Metadata.OfType<DisableResponseReplayAttribute>().Any())
        {
            return;
        }

        var appOptions = endpoint
            .ApplicationServices.GetService<IOptionsMonitor<HttpIdempotencyOptions>>()
            ?.CurrentValue
            ?? new HttpIdempotencyOptions();
        var options = appOptions.WithEndpointMetadata([.. endpoint.Metadata]);

        // The middleware passes a request whose method is not an idempotency method straight through.
        var methods = endpoint.Metadata.OfType<IHttpMethodMetadata>().LastOrDefault()?.HttpMethods;

        if (methods is { Count: > 0 } && !methods.Any(options.Methods.Contains))
        {
            return;
        }

        var contract = Create(appOptions.HeaderName, options);
        AttachToMetadata(endpoint.Metadata, contract);
    }

    /// <summary>Attaches <paramref name="contract"/> and its tracking marker to <paramref name="metadata"/>.</summary>
    internal static void AttachToMetadata(IList<object> metadata, HttpContractMetadata contract)
    {
        metadata.Add(contract);
        metadata.Add(new AttachedContract(contract));
    }

    /// <summary>Describes the contract of an endpoint running with <paramref name="options"/>.</summary>
    /// <param name="headerName">The idempotency-key header the middleware reads.</param>
    /// <param name="options">The endpoint's options, with its overrides applied.</param>
    /// <returns>The contract.</returns>
    public static HttpContractMetadata Create(string headerName, HttpIdempotencyOptions options)
    {
        var keyRequired = options.KeyRequired
            ? $"The request carried no {headerName} header ({HttpIdempotencyErrors.Codes.IdempotencyKeyRequired}), or its value was malformed ({HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed})."
            : $"The {headerName} header was malformed ({HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed}).";

        var inFlight =
            options.InFlightStrategy == InFlightStrategy.WaitAndReplay
                ? $"Another request with the same {headerName} is still being processed ({HttpIdempotencyErrors.Codes.IdempotencyInFlight}), or did not finish in time ({HttpIdempotencyErrors.Codes.IdempotencyInFlightTimeout})."
                : $"Another request with the same {headerName} is still being processed ({HttpIdempotencyErrors.Codes.IdempotencyInFlight}).";

        var reused =
            $"The {headerName} was reused with a different request body ({HttpIdempotencyErrors.Codes.IdempotencyKeyReused}).";
        var mismatchIsConflict = options.MismatchStatusCode == StatusCodes.Status409Conflict;

        // The 409 answers an in-flight key under either strategy: a handler whose fence finds another attempt owns the
        // key answers it even while waiting is on. It also answers a key whose first request succeeded with a response
        // too large to replay.
        List<string> conflictCodes =
        [
            HttpIdempotencyErrors.Codes.IdempotencyInFlight,
            HttpIdempotencyErrors.Codes.IdempotencyResponseTooLarge,
        ];

        if (options.InFlightStrategy == InFlightStrategy.WaitAndReplay)
        {
            conflictCodes.Add(HttpIdempotencyErrors.Codes.IdempotencyInFlightTimeout);
        }

        if (mismatchIsConflict)
        {
            conflictCodes.Add(HttpIdempotencyErrors.Codes.IdempotencyKeyReused);
        }

        List<HttpResponseDescription> responses =
        [
            new(StatusCodes.Status400BadRequest, keyRequired)
            {
                ErrorCodes = options.KeyRequired
                    ?
                    [
                        HttpIdempotencyErrors.Codes.IdempotencyKeyRequired,
                        HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed,
                    ]
                    : [HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed],
            },
            new(StatusCodes.Status409Conflict, mismatchIsConflict ? $"{inFlight} {reused}" : inFlight)
            {
                ErrorCodes = conflictCodes,
            },
        ];

        if (!mismatchIsConflict)
        {
            responses.Add(
                new(options.MismatchStatusCode, reused)
                {
                    ErrorCodes = [HttpIdempotencyErrors.Codes.IdempotencyKeyReused],
                }
            );
        }

        if (options.OversizeBehavior == OversizeBehavior.Reject)
        {
            responses.Add(
                new(
                    StatusCodes.Status413PayloadTooLarge,
                    $"The request body is larger than the {options.MaxBodySizeForHashing.ToString(CultureInfo.InvariantCulture)} bytes an idempotent request may carry ({HttpIdempotencyErrors.Codes.IdempotencyBodyTooLarge})."
                )
                {
                    ErrorCodes = [HttpIdempotencyErrors.Codes.IdempotencyBodyTooLarge],
                }
            );
        }

        return new HttpContractMetadata
        {
            IdempotencyKey = new(
                headerName,
                options.KeyRequired,
                "A client-generated key, unique per operation and at most 255 characters, that makes retrying the "
                    + "request safe: a retry with the same key and body replays the first response instead of "
                    + "running the operation again."
            ),
            Responses = responses,
            ResponseHeaders =
            [
                new(
                    HeaderNames.RetryAfter,
                    StatusCodes.Status409Conflict,
                    "On an in-flight conflict, the number of seconds until the attempt holding the key loses its "
                        + "lease, the earliest moment a retry can take the key over."
                ),
                new(
                    HttpHeaderNames.IdempotentReplayed,
                    StatusCodes.Status200OK,
                    299,
                    "true when the response is the stored response of an earlier request with the same key, replayed "
                        + "instead of running the operation again."
                ),
            ],
        };
    }

    // Tells the contract this feature attached apart from any other HttpContractMetadata on the endpoint.
    private sealed record AttachedContract(HttpContractMetadata Contract);
}

/// <summary>
/// Registers <see cref="RequireIdempotencyKeyContractConvention"/> on MVC options so actions decorated with
/// <see cref="RequireIdempotencyKeyAttribute"/> get their OpenAPI <see cref="HttpContractMetadata"/> automatically.
/// </summary>
internal sealed class ConfigureHttpIdempotencyMvcOptions(IOptionsMonitor<HttpIdempotencyOptions> optionsMonitor)
    : IConfigureOptions<MvcOptions>
{
    public void Configure(MvcOptions options)
    {
        options.Conventions.Add(new RequireIdempotencyKeyContractConvention(optionsMonitor));
    }
}

/// <summary>
/// Attaches idempotency <see cref="HttpContractMetadata"/> to MVC controller actions carrying
/// <see cref="RequireIdempotencyKeyAttribute"/> (unless opted out with <see cref="DisableResponseReplayAttribute"/>
/// or restricted to HTTP methods outside <see cref="HttpIdempotencyOptions.Methods"/>).
/// </summary>
internal sealed class RequireIdempotencyKeyContractConvention(IOptionsMonitor<HttpIdempotencyOptions> optionsMonitor)
    : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        var appOptions = optionsMonitor.CurrentValue;

        foreach (var controller in application.Controllers)
        {
            if (controller.Attributes.OfType<DisableResponseReplayAttribute>().Any())
            {
                continue;
            }

            var controllerRequiresKey = controller.Attributes.OfType<RequireIdempotencyKeyAttribute>().Any();

            foreach (var action in controller.Actions)
            {
                if (action.Attributes.OfType<DisableResponseReplayAttribute>().Any())
                {
                    continue;
                }

                if (!controllerRequiresKey && !action.Attributes.OfType<RequireIdempotencyKeyAttribute>().Any())
                {
                    continue;
                }

                var options = appOptions.WithEndpointMetadata([.. controller.Attributes, .. action.Attributes]);
                var contract = HttpIdempotencyContract.Create(appOptions.HeaderName, options);

                foreach (var selector in action.Selectors)
                {
                    if (!_MatchesIdempotencyMethods(selector, options.Methods))
                    {
                        continue;
                    }

                    HttpIdempotencyContract.AttachToMetadata(selector.EndpointMetadata, contract);
                }
            }
        }
    }

    private static bool _MatchesIdempotencyMethods(SelectorModel selector, ISet<string> allowedMethods)
    {
        var sawMethods = false;

        foreach (var constraint in selector.ActionConstraints)
        {
            if (constraint is not HttpMethodActionConstraint httpMethodConstraint)
            {
                continue;
            }

            foreach (var method in httpMethodConstraint.HttpMethods)
            {
                sawMethods = true;

                if (allowedMethods.Contains(method))
                {
                    return true;
                }
            }
        }

        foreach (var metadata in selector.EndpointMetadata)
        {
            if (metadata is not IHttpMethodMetadata httpMethodMetadata)
            {
                continue;
            }

            foreach (var method in httpMethodMetadata.HttpMethods)
            {
                sawMethods = true;

                if (allowedMethods.Contains(method))
                {
                    return true;
                }
            }
        }

        return !sawMethods;
    }
}
