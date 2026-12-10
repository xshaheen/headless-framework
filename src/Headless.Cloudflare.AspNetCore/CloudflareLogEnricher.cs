// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Logging.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.Enrichment;
using Microsoft.Extensions.Options;

namespace Headless.Cloudflare;

/// <summary>
/// Adds the Cloudflare Ray ID and data center of a verified request to every entry written inside it, and, when
/// <see cref="CloudflareProxyOptions.UseRayIdAsCorrelationId"/> is on, the Ray ID as the correlation ID of a request
/// that carries none.
/// </summary>
/// <remarks>
/// An entry whose own state already has one of these keys keeps its value and gets no second key, because a repeated
/// key is invalid OTLP.
/// </remarks>
internal sealed class CloudflareLogEnricher(
    IHttpContextAccessor contextAccessor,
    IOptions<CloudflareProxyOptions> options
) : ILogEnricher
{
    internal const string CfRay = "CfRay";
    internal const string CfColo = "CfColo";
    internal const string CorrelationId = "CorrelationId";

    // A Ray ID is 16 hex digits and a data center 3 letters; the limit only caps what a bad value could cost.
    private const int _MaxValueLength = 64;

    public void Enrich(IEnrichmentTagCollector collector)
    {
        if (
            contextAccessor.HttpContext is not { } context
            || context.Features.Get<ICloudflareRequestFeature>() is not { IsFromCloudflare: true } request
        )
        {
            return;
        }

        var current = options.Value;

        if (!current.EnableLogEnrichment)
        {
            return;
        }

        if (request.RayId is { Length: > 0 } rayId)
        {
            var sanitizedRayId = LogSanitizer.Sanitize(rayId, _MaxValueLength);

            if (!LoggedEntry.HasProperty(CfRay))
            {
                collector.Add(CfRay, sanitizedRayId);
            }

            // The request-log enricher writes CorrelationId only when the request carries one, so the two never
            // write the same key for one entry.
            if (
                current.UseRayIdAsCorrelationId
                && string.IsNullOrEmpty(context.GetCorrelationId())
                && !LoggedEntry.HasProperty(CorrelationId)
            )
            {
                collector.Add(CorrelationId, sanitizedRayId);
            }
        }

        if (request.Colo is { Length: > 0 } colo && !LoggedEntry.HasProperty(CfColo))
        {
            collector.Add(CfColo, LogSanitizer.Sanitize(colo, _MaxValueLength));
        }
    }
}
