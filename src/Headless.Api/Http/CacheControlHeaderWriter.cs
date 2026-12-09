// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>
/// Writes one CDN cache-control response header, such as <c>CDN-Cache-Control</c>, from the value a request set
/// through <see cref="Set"/>, else from the endpoint's innermost <typeparamref name="TMetadata"/>.
/// </summary>
/// <typeparam name="TMetadata">The endpoint metadata that carries the header's directives.</typeparam>
internal sealed class CacheControlHeaderWriter<TMetadata>(
    string headerName,
    Func<TMetadata, CdnCacheControlOptions> selectOptions
)
    where TMetadata : class
{
    private readonly string _headerName = headerName;
    private readonly Func<TMetadata, CdnCacheControlOptions> _selectOptions = selectOptions;

    /// <summary>Marks an endpoint whose request delegate already registers this header.</summary>
    public object EndpointMarker { get; } = new();

    /// <summary>Makes sure the header is written when the response starts; safe to call more than once.</summary>
    public void Register(HttpContext context) => _GetOrAddState(context);

    /// <summary>Makes <paramref name="options"/> the request's directives, over any endpoint setting.</summary>
    /// <exception cref="InvalidOperationException">The response has already started.</exception>
    public void Set(HttpContext context, CdnCacheControlOptions options)
    {
        if (context.Response.HasStarted)
        {
            throw new InvalidOperationException(
                $"The {_headerName} header cannot be set after the response has started."
            );
        }

        _GetOrAddState(context).Options = options;
    }

    private State _GetOrAddState(HttpContext context)
    {
        if (context.Features.Get<State>() is { } existing)
        {
            return existing;
        }

        var state = new State(this, context);
        context.Features.Set(state);
        // State-passing overload: the state object already holds what the callback needs, so no closure is allocated.
        context.Response.OnStarting(static state => ((State)state).Apply(), state);

        return state;
    }

    private sealed class State(CacheControlHeaderWriter<TMetadata> writer, HttpContext context)
    {
        public CdnCacheControlOptions? Options { get; set; }

        public Task Apply()
        {
            var options = Options;

            if (options is null && EdgeCacheDirectives.ResolveInnermost<TMetadata>(context) is { } metadata)
            {
                options = writer._selectOptions(metadata);
            }

            if (options?.ToHeaderValue() is not { } value)
            {
                return Task.CompletedTask;
            }

            var headers = context.Response.Headers;

            if (options.IsRestrictive)
            {
                headers[writer._headerName] = value;

                return Task.CompletedTask;
            }

            switch (EdgeCacheDirectives.Evaluate(context, options.AllowAuthenticated))
            {
                case EdgeCacheability.Shareable:
                    headers[writer._headerName] = value;

                    break;
                case EdgeCacheability.Personal:
                    // Writing nothing would let a CDN rule that caches everything fall back to its own lifetime.
                    headers[writer._headerName] = EdgeCacheDirectives.NoStore;

                    break;
            }

            return Task.CompletedTask;
        }
    }
}
