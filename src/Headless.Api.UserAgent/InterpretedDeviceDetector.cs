// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DeviceDetectorNET;
using DeviceDetectorNET.Class;
using DeviceDetectorNET.Class.Device;
using DeviceDetectorNET.Parser;
using DeviceDetectorNET.Parser.Client;
using DeviceDetectorNET.Parser.Device;

namespace Headless.Api;

/// <summary>A <see cref="DeviceDetector"/> whose parsers share <see cref="InterpretedRegexEngine"/>.</summary>
/// <remarks>
/// The library sets an engine per parser and has no common type that exposes the setter, so each client parser is
/// named here. One that a library update adds keeps the library's engine: its answers are right, only slower to start.
/// </remarks>
internal sealed class InterpretedDeviceDetector : DeviceDetector
{
    public InterpretedDeviceDetector(string userAgent)
        : base(userAgent)
    {
        var engine = InterpretedRegexEngine.Instance;

        SetRegexEngine(engine);

        foreach (var parser in botParsers.OfType<AbstractBotParser<List<Bot>>>())
        {
            parser.SetRegexEngine(engine);
        }

        foreach (var parser in deviceParsers.OfType<AbstractDeviceParser<IDictionary<string, DeviceModel>>>())
        {
            parser.SetRegexEngine(engine);
        }

        foreach (var parser in clientParsers)
        {
            switch (parser)
            {
                case FeedReaderParser feedReader:
                    feedReader.SetRegexEngine(engine);
                    break;
                case MobileAppParser mobileApp:
                    mobileApp.SetRegexEngine(engine);
                    break;
                case MediaPlayerParser mediaPlayer:
                    mediaPlayer.SetRegexEngine(engine);
                    break;
                case PimParser pim:
                    pim.SetRegexEngine(engine);
                    break;
                case BrowserParser browser:
                    browser.SetRegexEngine(engine);
                    break;
                case LibraryParser library:
                    library.SetRegexEngine(engine);
                    break;
            }
        }
    }
}
