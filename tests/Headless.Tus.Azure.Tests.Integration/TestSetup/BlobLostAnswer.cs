// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Core;
using Azure.Core.Pipeline;

namespace Tests.TestSetup;

/// <summary>
/// An Azure SDK pipeline policy that lets one request reach Azure and then drops its answer, as a connection that
/// broke after the write landed does. Added at <see cref="HttpPipelinePosition.PerRetry" />, it sits inside the SDK's
/// retry policy, so the SDK sends the same request again.
/// </summary>
internal sealed class BlobLostAnswer : HttpPipelinePolicy
{
    private RequestMethod? _method;

    /// <summary>Whether an answer was dropped.</summary>
    public bool WasLost { get; private set; }

    /// <summary>Drops the answer to the next request with <paramref name="method"/>.</summary>
    public void LoseNext(RequestMethod method)
    {
        _method = method;
    }

    public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        await ProcessNextAsync(message, pipeline).ConfigureAwait(false);
        _LoseAnswer(message);
    }

    public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        ProcessNext(message, pipeline);
        _LoseAnswer(message);
    }

    private void _LoseAnswer(HttpMessage message)
    {
        if (_method != message.Request.Method)
        {
            return;
        }

        _method = null;
        WasLost = true;

        throw new IOException("The connection broke before the answer arrived");
    }
}
