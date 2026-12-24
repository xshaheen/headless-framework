// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Security.Cryptography;
using BenchmarkDotNet.Attributes;
using Headless.IO;
using Microsoft.AspNetCore.Http;

namespace Headless.Idempotency.ResponseReplay.Benchmarks;

#pragma warning disable BDN1605 // A cancellable token would take another path than the one measured here.
/// <summary>
/// Measures the memory-versus-temporary-file trade-off for request buffering at the candidate
/// thresholds from the performance plan. Compare baseline and candidate commits in separate
/// process launches; do not infer a production default from a single run.
/// </summary>
[MemoryDiagnoser]
public class RequestBufferingBenchmarks
{
    private const int _PreviousCompatibilityThreshold = (1024 * 1024) + 1;
    private byte[] _payload = null!;

    [Params(4 * 1024, 1024 * 1024)]
    public int BodySize { get; set; }

    [Params(30 * 1024, 64 * 1024, 128 * 1024, _PreviousCompatibilityThreshold)]
    public int BufferThreshold { get; set; }

    [Params(1, 32, 128)]
    public int Concurrency { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _payload = GC.AllocateUninitializedArray<byte>(BodySize);
        new Random(42).NextBytes(_payload);
    }

    [Benchmark]
    public async Task<int> BufferAndFingerprintAsync()
    {
        if (Concurrency == 1)
        {
            return await _BufferAndFingerprintOneAsync().ConfigureAwait(false);
        }

        var tasks = new Task<int>[Concurrency];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = _BufferAndFingerprintOneAsync();
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        var checksum = 0;
        for (var i = 0; i < results.Length; i++)
        {
            checksum ^= results[i];
        }

        return checksum;
    }

    private async Task<int> _BufferAndFingerprintOneAsync()
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new NonSeekableStream(new MemoryStream(_payload, writable: false));
        context.Request.EnableBuffering(BufferThreshold);

        if (!context.Request.Body.CanSeek)
        {
            throw new InvalidOperationException("EnableBuffering did not install a rewindable request stream.");
        }

        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (true)
            {
                var read = await context.Request.Body.ReadAsync(buffer).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
            }

            context.Request.Body.Position = 0;
            return hash.GetCurrentHash()[0];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            await context.Request.Body.DisposeAsync().ConfigureAwait(false);
        }
    }
}
