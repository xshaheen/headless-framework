// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

internal sealed record MemoryCacheRequests(long Hits, long Misses);

/// <summary>Reads the request counts the memory caches of one service provider publish, by cache name.</summary>
internal sealed class MemoryCacheRequestReader : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly Dictionary<(string? Cache, string? Result), long> _requests = [];

    public MemoryCacheRequestReader(IServiceProvider services)
    {
        var meterFactory = services.GetRequiredService<IMeterFactory>();

        // A listener hears every meter in the process, so it listens only to this provider's factory.
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (
                ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && string.Equals(instrument.Name, "dotnet.cache.requests", StringComparison.Ordinal)
            )
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>(
            (_, value, tags, _) =>
                _requests[(_Tag(tags, "dotnet.cache.name"), _Tag(tags, "dotnet.cache.request.result"))] = value
        );
        _listener.Start();
    }

    public MemoryCacheRequests Read(string cacheName)
    {
        _requests.Clear();
        _listener.RecordObservableInstruments();

        return new(_requests[(cacheName, "hit")], _requests[(cacheName, "miss")]);
    }

    public void Dispose() => _listener.Dispose();

    private static string? _Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (var tag in tags)
        {
            if (string.Equals(tag.Key, key, StringComparison.Ordinal))
            {
                return tag.Value as string;
            }
        }

        return null;
    }
}
