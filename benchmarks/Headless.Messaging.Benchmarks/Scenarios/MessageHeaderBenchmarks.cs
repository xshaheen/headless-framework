// Copyright (c) Mahmoud Shaheen. All rights reserved.

using BenchmarkDotNet.Attributes;

namespace Headless.Messaging.Benchmarks.Scenarios;

/// <summary>
/// Isolates the header copy of a publish that sets headers. <see cref="MessageHeader"/> wraps a fresh
/// <see cref="Dictionary{TKey,TValue}"/> copied from the caller's headers at construction, so allocation scales with
/// <see cref="HeaderCount"/>. A consume dispatch does not copy.
/// </summary>
[MemoryDiagnoser]
public class MessageHeaderBenchmarks
{
    private Dictionary<string, string?> _headers = null!;

    [Params(4, 8, 16)]
    public int HeaderCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _headers = [with(StringComparer.Ordinal)];

        for (var i = 0; i < HeaderCount; i++)
        {
            _headers[string.Create(CultureInfo.InvariantCulture, $"header-{i}")] = string.Create(
                CultureInfo.InvariantCulture,
                $"value-{i}"
            );
        }
    }

    [Benchmark]
    public MessageHeader Construct()
    {
        return new(_headers);
    }
}
