// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Azure.Core;
using Azure.Core.Pipeline;

namespace Tests.TestSetup;

/// <summary>
/// An Azure SDK pipeline policy that lets one request through and refuses every request after it, so storage keeps
/// exactly what a process that stopped at that point leaves. Added at <see cref="HttpPipelinePosition.PerCall" />, it
/// sits outside the SDK's retry policy, so a refused call fails at once.
/// </summary>
internal sealed class BlobProcessStop : HttpPipelinePolicy
{
    private Func<Request, bool>? _isLast;

    /// <summary>Whether the request the process stops after was sent and answered.</summary>
    public bool HasStopped { get; private set; }

    /// <summary>Lets requests through up to and including the first one <paramref name="isLast"/> accepts.</summary>
    public void StopAfter(Func<Request, bool> isLast)
    {
        _isLast = isLast;
    }

    /// <summary>A blob written whole (Put Blob), which creates an upload.</summary>
    public static bool IsUpload(Request request)
    {
        return request.Method == RequestMethod.Put && !_HasComp(request, "");
    }

    /// <summary>A block-list commit (Put Block List).</summary>
    public static bool IsBlockListCommit(Request request)
    {
        return request.Method == RequestMethod.Put && _HasComp(request, "blocklist");
    }

    /// <summary>A metadata write (Set Blob Metadata).</summary>
    public static bool IsMetadataWrite(Request request)
    {
        return request.Method == RequestMethod.Put && _HasComp(request, "metadata");
    }

    /// <summary>A blob's removal (Delete Blob).</summary>
    public static bool IsDelete(Request request)
    {
        return request.Method == RequestMethod.Delete;
    }

    public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        _ThrowIfStopped();
        await ProcessNextAsync(message, pipeline).ConfigureAwait(false);
        _StopIfLast(message);
    }

    public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        _ThrowIfStopped();
        ProcessNext(message, pipeline);
        _StopIfLast(message);
    }

    private void _ThrowIfStopped()
    {
        if (HasStopped)
        {
            throw new RequestFailedException(500, "The process stopped");
        }
    }

    private void _StopIfLast(HttpMessage message)
    {
        HasStopped = HasStopped || _isLast?.Invoke(message.Request) == true;
    }

    private static bool _HasComp(Request request, string value)
    {
        return request.Uri.Query.Contains("comp=" + value, StringComparison.Ordinal);
    }
}
