// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;

namespace Tests;

/// <summary>Endpoints of the host that change while it runs, which makes routing build every endpoint again.</summary>
internal sealed class ChangingEndpointDataSource : EndpointDataSource, IDisposable
{
    private CancellationTokenSource _change = new();

    /// <summary>How often routing read this source, once for each time it built the host's endpoints.</summary>
    public int Reads { get; private set; }

    public override IReadOnlyList<Endpoint> Endpoints
    {
        get
        {
            Reads++;

            return [];
        }
    }

    public override IChangeToken GetChangeToken() => new CancellationChangeToken(_change.Token);

    public void RaiseChanged()
    {
        using var raised = _change;
        _change = new CancellationTokenSource();
        raised.Cancel();
    }

    public void Dispose() => _change.Dispose();
}
