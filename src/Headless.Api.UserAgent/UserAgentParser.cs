// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using DeviceDetectorNET;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// <see cref="IUserAgentParser"/> backed by DeviceDetector.NET, memoizing results in a bounded in-process cache to
/// amortize the regex work each parse performs.
/// </summary>
/// <remarks>
/// The parser owns this cache rather than registering or consuming the host's shared <c>IMemoryCache</c>: entries are
/// derived from untrusted request headers, must not compete for the application's cache budget, and never need to
/// cross a process boundary. The singleton parser disposes the cache with its own lifetime.
/// </remarks>
internal sealed class UserAgentParser : IUserAgentParser, IDisposable
{
    internal const string CacheName = "Headless.Api.UserAgent";

    private readonly MemoryCache _memo;
    private readonly MemoryCacheEntryOptions _entryOptions;
    private readonly int _maxUserAgentLength;
    private readonly Func<string, UserAgentInfo?> _parser;

    public UserAgentParser(IOptions<UserAgentParserOptions> options, IMeterFactory? meterFactory = null)
        : this(options, _Parse, meterFactory) { }

    internal UserAgentParser(
        IOptions<UserAgentParserOptions> options,
        Func<string, UserAgentInfo?> parser,
        IMeterFactory? meterFactory = null
    )
    {
        var value = options.Value;

        _memo = new MemoryCache(
            new MemoryCacheOptions
            {
                Name = CacheName,
                SizeLimit = value.MaxEntries,
                TrackStatistics = true,
            },
            loggerFactory: null,
            meterFactory
        );
        _entryOptions = new MemoryCacheEntryOptions()
            .SetSize(1)
            .SetSlidingExpiration(value.SlidingExpiration)
            .SetAbsoluteExpiration(value.Duration);
        _maxUserAgentLength = value.MaxUserAgentLength;
        _parser = parser;
    }

    public UserAgentInfo? Parse(string? userAgent)
    {
        if (userAgent.IsNullOrWhiteSpace())
        {
            return null;
        }

        // Cap before parsing and before forming the key so both are bounded.
        var normalized = userAgent.Length > _maxUserAgentLength ? userAgent[.._maxUserAgentLength] : userAgent;

        // Not GetOrCreate: its factory lambda allocates a closure on every hit, the common case, and a second lookup
        // after this one would count each miss twice in the cache's metrics.
        if (_memo.TryGetValue<UserAgentInfo?>(normalized, out var cached))
        {
            return cached;
        }

        return _memo.Set(normalized, _parser(normalized), _entryOptions);
    }

    public void Dispose() => _memo.Dispose();

    private static UserAgentInfo? _Parse(string userAgent)
    {
        // A new detector per parse keeps mutable detector state isolated between concurrent callers. The
        // allocation is amortized by the memo above.
        var detector = new InterpretedDeviceDetector(userAgent);
        detector.Parse();

        if (!detector.IsParsed())
        {
            return null;
        }

        var isBot = detector.IsBot();
        var os = detector.GetOs();
        var client = detector.GetClient();
        var bot = isBot ? detector.GetBot() : null;
        var device = isBot ? DeviceType.Bot : MapDevice(detector.GetDeviceName());
        var brand = detector.GetBrandName().NullIfWhiteSpace();
        var model = detector.GetModel().NullIfWhiteSpace();

        // IsParsed only says the detector ran, not that it recognised anything: it is true for arbitrary junk,
        // which would otherwise yield a record whose every field is null. Report that as "not identified".
        if (!isBot && device is DeviceType.Unknown && !os.Success && !client.Success && brand is null && model is null)
        {
            return null;
        }

        return new UserAgentInfo
        {
            UserAgent = userAgent,
            IsBot = isBot,
            Device = device,
            DeviceBrand = brand,
            DeviceModel = model,
            OsName = os.Success ? os.Match?.Name.NullIfWhiteSpace() : null,
            OsVersion = os.Success ? os.Match?.Version.NullIfWhiteSpace() : null,
            OsPlatform = os.Success ? os.Match?.Platform.NullIfWhiteSpace() : null,
            ClientName = client.Success ? client.Match?.Name.NullIfWhiteSpace() : null,
            ClientVersion = client.Success ? client.Match?.Version.NullIfWhiteSpace() : null,
            ClientType = client.Success ? client.Match?.Type.NullIfWhiteSpace() : null,
            ClientEngine = client.Success
                ? (client.Match as DeviceDetectorNET.Results.Client.BrowserMatchResult)?.Engine.NullIfWhiteSpace()
                : null,
            BotName = bot?.Match?.Name.NullIfWhiteSpace(),
            BotCategory = bot?.Match?.Category.NullIfWhiteSpace(),
        };
    }

    // Internal for tests: the exotic device classes have no practical real-world User-Agent to drive through Parse.
    internal static DeviceType MapDevice(string? deviceName)
    {
        return deviceName?.ToLowerInvariant() switch
        {
            "desktop" => DeviceType.Desktop,
            "smartphone" or "feature phone" => DeviceType.Phone,
            "tablet" or "phablet" => DeviceType.Tablet,
            "console" => DeviceType.Console,
            "tv" => DeviceType.Tv,
            "car browser" => DeviceType.CarBrowser,
            "smart display" => DeviceType.SmartDisplay,
            "smart speaker" => DeviceType.SmartSpeaker,
            "wearable" => DeviceType.Wearable,
            "camera" => DeviceType.Camera,
            "portable media player" => DeviceType.PortableMediaPlayer,
            _ => DeviceType.Unknown,
        };
    }
}
