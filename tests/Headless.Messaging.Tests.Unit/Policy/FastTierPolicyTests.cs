// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using System.Xml.Linq;
using Headless.Testing.Tests;

namespace Tests.Policy;

/// <summary>
/// Keeps the messaging fast tier in-process: a unit project starts no container and opens no socket. Real-time
/// waits are held by the repository-wide ratchet (<c>scripts/test-discipline.py</c>), which allows no opt-out in
/// these projects because they run on simulated time.
/// </summary>
public sealed partial class FastTierPolicyTests : TestBase
{
    private const string _SelfFileName = $"{nameof(FastTierPolicyTests)}.cs";

    [Fact]
    public void should_keep_testcontainers_and_sockets_out_of_messaging_unit_projects()
    {
        // when
        var projectViolations = RepositoryFiles
            .Scan("tests/Headless.Messaging*.Tests.Unit/*.csproj")
            .SelectMany(file => _FindProjectViolations(file, _Read(file)));

        // This file holds sample socket calls as test inputs; scanning it would count them.
        var sourceViolations = RepositoryFiles
            .Scan("tests/Headless.Messaging*.Tests.Unit/**/*.cs")
            .Where(file => !file.EndsWith($"/{_SelfFileName}", StringComparison.Ordinal))
            .SelectMany(file => _FindSourceViolations(file, _Read(file)));

        // then
        projectViolations
            .Concat(sourceViolations)
            .Should()
            .BeEmpty("a unit project runs in the fast tier, which starts no container and opens no socket");
    }

    [Theory]
    [InlineData("""<PackageReference Include="Testcontainers.Kafka" />""")]
    [InlineData("""<PackageReference Include="Testcontainers" />""")]
    [InlineData(
        """<ProjectReference Include="..\..\src\Headless.Testing.Testcontainers\Headless.Testing.Testcontainers.csproj" />"""
    )]
    public void should_flag_a_unit_project_that_references_testcontainers(string reference)
    {
        var project = $"<Project><ItemGroup>{reference}</ItemGroup></Project>";

        _FindProjectViolations("Sample.Tests.Unit.csproj", project).Should().ContainSingle();
    }

    [Theory]
    [InlineData("using var listener = new TcpListener(IPAddress.Loopback, 0);")]
    [InlineData("using var client = new System.Net.Sockets.TcpClient();")]
    [InlineData("var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);")]
    [InlineData("using DotNet.Testcontainers.Builders;")]
    [InlineData("using Testcontainers.Kafka;")]
    [InlineData("using Headless.Testing.Testcontainers;")]
    public void should_flag_a_unit_test_that_opens_a_socket_or_starts_a_container(string line)
    {
        _FindSourceViolations("SampleTests.cs", line).Should().ContainSingle();
    }

    [Fact]
    public void should_allow_a_unit_test_that_only_simulates_a_socket_failure()
    {
        const string source = """
            using System.Net.Sockets;
            throw new SocketException((int)SocketError.ConnectionRefused);
            """;

        _FindSourceViolations("SampleTests.cs", source).Should().BeEmpty();
    }

    private static string _Read(string file) => File.ReadAllText(RepositoryFiles.FullPath(file));

    private static IEnumerable<string> _FindProjectViolations(string path, string projectXml)
    {
        return XDocument
            .Parse(projectXml)
            .Descendants()
            .Where(element => element.Name.LocalName is "PackageReference" or "ProjectReference")
            .Select(element => element.Attribute("Include")?.Value ?? string.Empty)
            .Where(include => include.Contains("Testcontainers", StringComparison.OrdinalIgnoreCase))
            .Select(include => $"{path} references {include}");
    }

    private static IEnumerable<string> _FindSourceViolations(string path, string source)
    {
        return _SocketOrContainer
            .Matches(_LineComment.Replace(source, string.Empty))
            .Select(match => $"{path} uses {match.Value.Trim()}");
    }

    // The look-behind keeps a URL scheme such as http:// from reading as the start of a comment.
    [GeneratedRegex(@"(?<!:)//[^\r\n]*", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _LineComment { get; }

    [GeneratedRegex(
        @"\bnew\s+(?:System\.Net\.Sockets\.)?(?:TcpListener|TcpClient|UdpClient|Socket)\s*\(|\busing\s+[\w.]*Testcontainers[\w.]*\s*;",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _SocketOrContainer { get; }
}
