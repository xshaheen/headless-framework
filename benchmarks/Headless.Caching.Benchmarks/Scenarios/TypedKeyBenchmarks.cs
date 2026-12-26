// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using BenchmarkDotNet.Attributes;
using Headless.Primitives;

namespace Headless.Caching.Benchmarks.Scenarios;

/// <summary>The cost of a typed key beside the interpolated string it replaces. Both should allocate one string.</summary>
[MemoryDiagnoser]
public class TypedKeyBenchmarks
{
    private static readonly CacheEntry<string, string> _ByText = new("orders:by-id");
    private static readonly CacheEntry<int, string> _ByNumber = new("orders:by-id");
    private static readonly CacheEntry<Guid, string> _ByGuid = new("orders:by-id");
    private static readonly CacheEntry<UserId, string> _ByTextId = new("orders:by-id");
    private static readonly CacheEntry<Month, string> _ByNumberId = new("orders:by-id");

    private readonly string _text = "abc-123456";
    private readonly int _number = 1_234_567;
    private readonly Guid _guid = new(0x8f14e45f, 0xceea, 0x467a, 0x95, 0x75, 0x3a, 0x3a, 0x0c, 0x1b, 0x0f, 0x2b);
    private readonly UserId _textId = new("abc-123456");
    private readonly Month _numberId = new(12);

    [Benchmark(Baseline = true)]
    public string InterpolatedNumber() => string.Create(CultureInfo.InvariantCulture, $"orders:by-id:{_number}");

    [Benchmark]
    public string InterpolatedGuid() => $"orders:by-id:{_guid}";

    [Benchmark]
    public string TypedText() => _ByText.GetKey(_text);

    [Benchmark]
    public string TypedNumber() => _ByNumber.GetKey(_number);

    [Benchmark]
    public string TypedGuid() => _ByGuid.GetKey(_guid);

    [Benchmark]
    public string TypedTextId() => _ByTextId.GetKey(_textId);

    [Benchmark]
    public string TypedNumberId() => _ByNumberId.GetKey(_numberId);
}
