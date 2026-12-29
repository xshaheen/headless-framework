// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using MaxMind.Db;
using MaxMind.GeoIP2;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.IpGeolocation.Internal;

/// <summary>The databases the provider reads, keyed by edition, and replaced in place when an update lands.</summary>
/// <remarks>
/// Readers load the whole file into memory, so the file can be replaced while a reader is in use, and a replaced
/// reader is left to the garbage collector instead of disposed: a lookup that already holds it finishes safely.
/// </remarks>
internal sealed partial class MaxMindDatabases
{
    private readonly MaxMindOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MaxMindDatabases> _logger;

    // Every lookup reads this, often twice, on request threads; a concurrent dictionary keeps those reads lock-free
    // while the updater swaps an edition in place.
    private readonly ConcurrentDictionary<string, MaxMindDatabase> _databases = new(StringComparer.Ordinal);

    public MaxMindDatabases(
        IOptions<MaxMindOptions> options,
        TimeProvider timeProvider,
        ILogger<MaxMindDatabases> logger
    )
    {
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;

        foreach (var editionId in Editions)
        {
            _LoadExisting(editionId);
        }
    }

    public IEnumerable<string> Editions
    {
        get
        {
            if (_options.LocationEditionId is { Length: > 0 } location)
            {
                yield return location;
            }

            if (_options.AsnEditionId is { Length: > 0 } asn)
            {
                yield return asn;
            }
        }
    }

    public MaxMindDatabase? Location => _options.LocationEditionId is { Length: > 0 } id ? Get(id) : null;

    public MaxMindDatabase? Asn => _options.AsnEditionId is { Length: > 0 } id ? Get(id) : null;

    public MaxMindDatabase? Get(string editionId)
    {
        return _databases.GetValueOrDefault(editionId);
    }

    public string PathOf(string editionId) => Path.Combine(_options.DatabaseDirectory, editionId + ".mmdb");

    public MaxMindDatabaseRole RoleOf(string editionId) =>
        string.Equals(editionId, _options.LocationEditionId, StringComparison.Ordinal)
            ? MaxMindDatabaseRole.Location
            : MaxMindDatabaseRole.Asn;

    /// <summary>Loads <paramref name="path" /> into memory, proving the file is a valid database for <paramref name="role" />.</summary>
    /// <exception cref="InvalidDatabaseException">The file is not a valid MaxMind database for <paramref name="role" />.</exception>
    public MaxMindDatabase Open(string path, MaxMindDatabaseRole role, DateTime? fileWriteTimeUtc = null)
    {
        var writeTime = fileWriteTimeUtc ?? File.GetLastWriteTimeUtc(path);
        DatabaseReader reader;

        try
        {
#pragma warning disable CA2000 // False positive: MaxMindDatabase owns the reader (or it is disposed on role mismatch below), and a replaced one is left to the GC because a running lookup may still hold it (an in-memory reader holds no file handle).
            reader = new DatabaseReader(path, _options.Locales, FileAccessMode.Memory);
#pragma warning restore CA2000
        }
        catch (Exception e)
            when (e
                    is DeserializationException
                        or ArgumentException
                        or IndexOutOfRangeException
                        or KeyNotFoundException
                        or InvalidCastException
                        or OverflowException
                        or EndOfStreamException
            )
        {
            throw new InvalidDatabaseException($"The MaxMind database at '{path}' has corrupt metadata.", e);
        }

        var kind = _ResolveKind(reader.Metadata.DatabaseType, role);

        if (kind is null)
        {
            var databaseType = reader.Metadata.DatabaseType;
            reader.Dispose();

            throw new InvalidDatabaseException(
                $"The MaxMind database at '{path}' has type '{databaseType}', which does not match the {role} role."
            );
        }

        return new MaxMindDatabase(reader, kind.Value, writeTime);
    }

    public void Replace(string editionId, MaxMindDatabase database)
    {
        _databases[editionId] = database;
    }

    public void Remove(string editionId)
    {
        _databases.TryRemove(editionId, out _);
    }

    private void _LoadExisting(string editionId)
    {
        var path = PathOf(editionId);

        if (!File.Exists(path))
        {
            LogDatabaseMissing(_logger, editionId, path, _options.HasCredentials);

            return;
        }

        try
        {
            Replace(editionId, Open(path, RoleOf(editionId)));
        }
        catch (Exception e) when (e is InvalidDatabaseException or IOException or UnauthorizedAccessException)
        {
            // A corrupt or unreadable file must not stop the host; the updater replaces it when it can.
            LogDatabaseUnreadable(_logger, e, editionId, path);

            return;
        }

        // Without a license key nothing refreshes the file, so its age is reported once here.
        var database = Get(editionId)!;

        if (!_options.HasCredentials && IsStale(database))
        {
            LogDatabaseStale(_logger, editionId, database.BuildDate);
        }
    }

    private static MaxMindDatabaseKind? _ResolveKind(string? databaseType, MaxMindDatabaseRole role)
    {
        if (string.IsNullOrEmpty(databaseType))
        {
            return null;
        }

        if (role == MaxMindDatabaseRole.Asn)
        {
            return databaseType.Contains("GeoLite2-ASN", StringComparison.Ordinal) ? MaxMindDatabaseKind.Asn : null;
        }

        if (databaseType.Contains("Enterprise", StringComparison.Ordinal))
        {
            return MaxMindDatabaseKind.Enterprise;
        }

        if (databaseType.Contains("City", StringComparison.Ordinal))
        {
            return MaxMindDatabaseKind.City;
        }

        if (databaseType.Contains("Country", StringComparison.Ordinal))
        {
            return MaxMindDatabaseKind.Country;
        }

        return null;
    }

    /// <summary>The GeoLite EULA requires using a new release within 30 days of it.</summary>
    public bool IsStale(MaxMindDatabase database) =>
        _timeProvider.GetUtcNow().UtcDateTime - database.BuildDate > TimeSpan.FromDays(30);

    [LoggerMessage(
        EventId = 1,
        EventName = "MaxMindDatabaseMissing",
        Level = LogLevel.Warning,
        Message = "The MaxMind {EditionId} database is missing at {Path}; lookups leave its fields empty until it "
            + "exists (downloading: {DownloadsEnabled})"
    )]
    private static partial void LogDatabaseMissing(
        ILogger logger,
        string editionId,
        string path,
        bool downloadsEnabled
    );

    [LoggerMessage(
        EventId = 2,
        EventName = "MaxMindDatabaseUnreadable",
        Level = LogLevel.Error,
        Message = "The MaxMind {EditionId} database at {Path} could not be read; lookups leave its fields empty"
    )]
    private static partial void LogDatabaseUnreadable(
        ILogger logger,
        Exception exception,
        string editionId,
        string path
    );

    [LoggerMessage(
        EventId = 3,
        EventName = "MaxMindDatabaseStale",
        Level = LogLevel.Warning,
        Message = "The MaxMind {EditionId} database was built {BuildDate:yyyy-MM-dd}, more than 30 days ago; the "
            + "GeoLite license requires using a newer release within 30 days of it"
    )]
    internal static partial void LogDatabaseStale(ILogger logger, string editionId, DateTime buildDate);
}

internal enum MaxMindDatabaseRole
{
    Location,
    Asn,
}

internal enum MaxMindDatabaseKind
{
    City,
    Enterprise,
    Country,
    Asn,
}

/// <summary>One loaded database and what lookups need to know about it.</summary>
internal sealed class MaxMindDatabase(DatabaseReader reader, MaxMindDatabaseKind kind, DateTime fileWriteTimeUtc)
{
    public DatabaseReader Reader { get; } = reader;

    public MaxMindDatabaseKind Kind { get; } = kind;

    public DateTime BuildDate { get; } = reader.Metadata.BuildDate;

    public DateTime FileWriteTimeUtc { get; } = fileWriteTimeUtc;
}
