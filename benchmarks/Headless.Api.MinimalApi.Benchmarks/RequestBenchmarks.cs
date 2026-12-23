// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Attributes;
using Microsoft.AspNetCore.Builder;

namespace Headless.Api.MinimalApi.Benchmarks;

/// <summary>
/// Measures one request over loopback Kestrel. Read the allocated bytes: the elapsed time includes the socket round
/// trip and follows the machine's load. BenchmarkDotNet runs each setup in its own process, which matters here because
/// one host's telemetry listeners would keep adding cost to the next host in the same process.
/// </summary>
[MemoryDiagnoser]
public class RequestBenchmarks
{
    private const string _OrderPath = "/orders/0197f0a4-7b9a-7c39-8f0e-3a6d5f1c2b4e?page=2&search=lamp";

    private static readonly byte[] _GetRequest = LoopbackClient.Get(_OrderPath, acceptEncoding: "identity");

    private static readonly byte[] _CompressedGetRequest = LoopbackClient.Get(_OrderPath, acceptEncoding: "gzip, br");

    private static readonly byte[] _PostRequest = LoopbackClient.Post(
        "/orders",
        """{"customer":"Contoso","quantity":3}"""
    );

    // Enough calls for the JIT to optimize the whole request path. The first few
    // thousand calls also allocate more, so a run that starts cold overstates the host's cost.
    private const int _WarmupRequests = 20_000;

    private WebApplication _app = null!;
    private LoopbackClient _client = null!;

    [ParamsAllValues]
    public HostSetup Setup { get; set; }

    [GlobalSetup]
    public async Task StartAsync()
    {
        _app = await BenchmarkHost
            .StartAsync(Setup, endpoints =>
            {
                if (Setup is HostSetup.Native or HostSetup.NativeTracing)
                {
                    BenchmarkHost.MapNative(endpoints, "/orders");
                }
                else
                {
                    BenchmarkHost.MapHelpers(endpoints, "/orders");
                }
            })
            .ConfigureAwait(false);

        _client = BenchmarkHost.Connect(_app);

        for (var request = 0; request < _WarmupRequests; request++)
        {
            _client.Send(_GetRequest);
            _client.Send(_CompressedGetRequest);
            _client.Send(_PostRequest);
        }
    }

    [GlobalCleanup]
    public async Task StopAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public int Get()
    {
        return _client.Send(_GetRequest);
    }

    [Benchmark]
    public int GetCompressed()
    {
        return _client.Send(_CompressedGetRequest);
    }

    [Benchmark]
    public int PostJson()
    {
        return _client.Send(_PostRequest);
    }
}
