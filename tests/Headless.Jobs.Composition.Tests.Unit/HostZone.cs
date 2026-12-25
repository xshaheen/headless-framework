// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostZoneCollection
{
    public const string Name = "Host time zone";
}

/// <summary>
/// Moves the process to another time zone until disposed, so a time read in the host's zone by mistake gives a wrong
/// instant on a machine that runs in UTC too. The zone is process-wide: a test that uses this joins
/// <see cref="HostZoneCollection"/>.
/// </summary>
internal sealed class HostZone : IDisposable
{
    public const string Cairo = "Africa/Cairo";
    public const string NewYork = "America/New_York";

    private const string _Variable = "TZ";

    private readonly string? _previous = Environment.GetEnvironmentVariable(_Variable);

    public HostZone(string id)
    {
        _Set(id);
        TimeZoneInfo.Local.BaseUtcOffset.Should().Be(TimeZoneInfo.FindSystemTimeZoneById(id).BaseUtcOffset);
    }

    public void Dispose() => _Set(_previous);

    private static void _Set(string? id)
    {
        Environment.SetEnvironmentVariable(_Variable, id);
        TimeZoneInfo.ClearCachedData();
    }
}
