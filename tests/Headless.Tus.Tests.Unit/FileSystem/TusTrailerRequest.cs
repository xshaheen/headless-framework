// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Tests.FileSystem;

/// <summary>A request that declares an <c>Upload-Checksum</c> trailer, as a chunked HTTP/1.1 or HTTP/2 tus client sends it.</summary>
internal static class TusTrailerRequest
{
    /// <param name="checksum">What the trailer carries after the body, or <see langword="null"/> when it never arrives.</param>
    public static HttpContext Create(string? checksum)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Trailer = "Upload-Checksum";
        var trailers = new HeaderDictionary();

        if (checksum is not null)
        {
            trailers["Upload-Checksum"] = checksum;
        }

        context.Features.Set<IHttpRequestTrailersFeature>(new ArrivedTrailers(trailers));

        return context;
    }

    private sealed class ArrivedTrailers(IHeaderDictionary trailers) : IHttpRequestTrailersFeature
    {
        public bool Available => true;

        public IHeaderDictionary Trailers => trailers;
    }
}
