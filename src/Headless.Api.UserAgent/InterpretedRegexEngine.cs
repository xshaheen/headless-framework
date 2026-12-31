// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using DeviceDetectorNET.RegexEngine;

namespace Headless.Api;

/// <summary>A DeviceDetector.NET regex engine that parses each pattern once and interprets it from then on.</summary>
/// <remarks>
/// One User-Agent runs hundreds to thousands of patterns. The library's own engine compiles most of them to machine
/// code on first use, so the first agents of each kind cost a process seconds of CPU time inside a request. It parses
/// the others again on every call, because the static <see cref="Regex"/> methods remember only 15 patterns.
/// Interpreting costs some milliseconds more per agent, and <see cref="UserAgentParser"/> remembers each agent.
/// </remarks>
internal sealed class InterpretedRegexEngine : IRegexEngine
{
    // The patterns come from the library's database, never from a request, so the cache is bounded.
    private readonly ConcurrentDictionary<string, Regex> _regexes = new(StringComparer.Ordinal);

    private InterpretedRegexEngine() { }

    public static InterpretedRegexEngine Instance { get; } = new();

    public bool Match(string input, string pattern)
    {
        return !string.IsNullOrEmpty(input) && _GetRegex(pattern).IsMatch(input);
    }

    public IEnumerable<string> Matches(string input, string pattern)
    {
        foreach (Match match in _GetRegex(pattern).Matches(input))
        {
            foreach (var group in match.Groups.Values)
            {
                yield return group.Value;
            }
        }
    }

    public IEnumerable<string> MatchesUniq(string input, string pattern)
    {
        foreach (Match match in _GetRegex(pattern).Matches(input))
        {
            foreach (var group in match.Groups.Values)
            {
                if (!string.Equals(match.Value, group.Value, StringComparison.Ordinal))
                {
                    yield return group.Value;
                }
            }
        }
    }

    public string Replace(string input, string pattern, string replacement)
    {
        return _GetRegex(pattern).Replace(input, replacement);
    }

    private Regex _GetRegex(string pattern)
    {
        // CultureInvariant: a cached pattern must not keep the casing rules of the request that parsed it first.
        // No timeout: it would fail a request the library answers. MaxUserAgentLength caps the input. The value is explicit
        // because an omitted one takes the process default, REGEX_DEFAULT_MATCH_TIMEOUT.
        return _regexes.GetOrAdd(pattern, static x => new Regex(
            x,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            Regex.InfiniteMatchTimeout
        ));
    }
}
