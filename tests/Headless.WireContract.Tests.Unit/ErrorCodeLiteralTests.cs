// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Keeps every <c>g:</c> error code in a public <c>*ErrorCodes</c> class, where <see cref="Headless.Api.HeadlessWireContract"/>
/// reads it: a code written as a string literal anywhere else never reaches the OpenAPI document's
/// <c>x-headless-error-codes</c> table, so a client would copy it by hand again.
/// </summary>
public sealed partial class ErrorCodeLiteralTests : TestBase
{
    /// <summary>
    /// Files that may spell a code out, with the reason. A code they spell must still be one the framework declares, unless it is
    /// listed in <see cref="_NotOnTheWire"/>.
    /// </summary>
    private static readonly Dictionary<string, string> _Allowed = new(StringComparer.Ordinal)
    {
        ["src/Headless.Testing/Assertions/TenantIsolationHttpAssertions.cs"] =
            "the test kit asserts the wire value and references none of the packages that own the tenancy codes",
        ["src/Headless.Api/ApiExplorer/SwaggerInformation.cs"] =
            "a sample problem document inside an OpenAPI description string",
        ["src/Headless.Api.MinimalApi/Internal/MalformedRequestError.cs"] =
            "an internal result whose 400 response is written without an error code",
    };

    /// <summary>Codes an allowed file spells that no response carries, so no error-code table lists them.</summary>
    private static readonly HashSet<string> _NotOnTheWire = new(StringComparer.Ordinal) { "g:bad_request" };

    /// <summary>
    /// Files that construct an <c>ErrorDescriptor</c> from an inline string literal instead of a <c>*ErrorCodes</c>
    /// constant, with the reason.
    /// </summary>
    private static readonly Dictionary<string, string> _AllowedInlineDescriptors = new(StringComparer.Ordinal)
    {
        ["src/Headless.Payments.Paymob/Resources/PaymobMessageDescriptor.cs"] =
            "service-layer payment-gateway outcome codes on CashInResult/CashOutResult, not mapped to an HTTP status by the framework",
    };

    [Fact]
    public void should_keep_g_codes_inside_error_codes_classes()
    {
        var strays = _Literals()
            .Where(hit => !_Allowed.ContainsKey(hit.File))
            .Select(hit => $"{hit.File}:{hit.Line}: {hit.Code}")
            .ToList();

        strays
            .Should()
            .BeEmpty(
                "a g: code belongs in a public *ErrorCodes class or generated resource catalog, so the wire contract lists it"
            );
    }

    [Fact]
    public void should_spell_only_declared_codes_in_allowed_files()
    {
        var known = FrameworkErrorCodes.Read().Select(code => code.Code).ToHashSet(StringComparer.Ordinal);

        var unknown = _Literals()
            .Where(hit =>
                _Allowed.ContainsKey(hit.File) && !known.Contains(hit.Code) && !_NotOnTheWire.Contains(hit.Code)
            )
            .Select(hit => $"{hit.File}:{hit.Line}: {hit.Code}")
            .ToList();

        unknown.Should().BeEmpty("an allowed file still has to spell a code the framework declares");
    }

    [Fact]
    public void should_keep_error_descriptor_codes_in_error_codes_classes()
    {
        var strays = _InlineErrorDescriptors()
            .Where(hit => !_AllowedInlineDescriptors.ContainsKey(hit.File))
            .Select(hit => $"{hit.File}:{hit.Line}: {hit.Code}")
            .ToList();

        strays
            .Should()
            .BeEmpty(
                "every ErrorDescriptor code belongs in a public *ErrorCodes class or generated resource catalog, never as an inline string literal"
            );
    }

    private static IEnumerable<(string File, int Line, string Code)> _Literals()
    {
        foreach (var path in RepositoryFiles.SourceFiles())
        {
            if (Path.GetFileNameWithoutExtension(path).EndsWith("ErrorCodes", StringComparison.Ordinal))
            {
                continue;
            }

            var relative = RepositoryFiles.Relative(path);
            var lines = File.ReadAllLines(path);

            for (var index = 0; index < lines.Length; index++)
            {
                if (lines[index].TrimStart().StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (Match match in _CodeLiteral.Matches(lines[index]))
                {
                    yield return (relative, index + 1, match.Groups["code"].Value);
                }
            }
        }
    }

    private static IEnumerable<(string File, int Line, string Code)> _InlineErrorDescriptors()
    {
        foreach (var path in RepositoryFiles.SourceFiles())
        {
            if (Path.GetFileNameWithoutExtension(path).EndsWith("ErrorCodes", StringComparison.Ordinal))
            {
                continue;
            }

            var relative = RepositoryFiles.Relative(path);
            var lines = File.ReadAllLines(path);
            var codeOnly = string.Join(
                '\n',
                lines.Select(line => line.TrimStart().StartsWith("//", StringComparison.Ordinal) ? string.Empty : line)
            );

            foreach (Match match in _InlineDescriptorLiteral.Matches(codeOnly))
            {
                var lineNumber = 1 + codeOnly.AsSpan(0, match.Index).Count('\n');
                yield return (relative, lineNumber, match.Groups["code"].Value);
            }
        }
    }

    [GeneratedRegex("\"(?<code>g:[a-z0-9_]+)\"", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _CodeLiteral { get; }

    [GeneratedRegex(
        @"\bnew\s+ErrorDescriptor\s*\(\s*(?:code:\s*)?""(?<code>[^""]+)""|\bnew\s*\(\s*code:\s*""(?<code>[^""]+)""|\bnew\s*\(\s*""(?<code>[a-z][a-z0-9_]*:[a-z0-9_-]+)""",
        RegexOptions.None,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _InlineDescriptorLiteral { get; }
}
