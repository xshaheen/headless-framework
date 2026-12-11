// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Headless;
using Headless.Api;
using Headless.Api.Identity.Resources;
using Headless.Api.Resources;
using Headless.Testing.Tests;
using ErrorCodeStatusAttribute = Headless.Primitives.ErrorCodeStatusAttribute;

namespace Tests;

public sealed partial class WireContractManifestTests : TestBase
{
    // Set by `make wire-contract`: the test then writes the generated manifest instead of comparing it.
    private const string _UpdateVariable = "WIRE_CONTRACT_UPDATE";

    [Fact]
    public void should_match_the_committed_manifest()
    {
        var reading = _ReadRepositoryCodes();
        var generated = WireContractManifest.Render(reading.Codes, WireContractManifest.ReadHeaders());
        var path = Path.Combine(RepositoryFiles.Root, WireContractManifest.RelativePath);

        if (string.Equals(Environment.GetEnvironmentVariable(_UpdateVariable), "true", StringComparison.Ordinal))
        {
            File.WriteAllText(path, generated);

            return;
        }

        var committed = File.Exists(path) ? File.ReadAllText(path).ReplaceLineEndings("\n") : "";

        committed
            .Should()
            .Be(
                generated,
                "{0} is generated from the constants; run `make wire-contract` after adding, renaming, or re-statusing an error code or header",
                WireContractManifest.RelativePath
            );
    }

    [Fact]
    public void should_give_every_error_code_constant_a_status()
    {
        _ReadRepositoryCodes().Problems.Should().BeEmpty();
    }

    [Fact]
    public void should_report_a_constant_without_a_status()
    {
        var reading = WireContractManifest.ReadErrorCodes([typeof(UnannotatedErrorCodes)]);

        reading.Problems.Should().ContainSingle().Which.Should().Contain("UnannotatedErrorCodes.Missing");
        reading.Codes.Select(code => code.Code).Should().Equal("g:annotated");
    }

    [Fact]
    public void should_report_one_code_declared_with_two_statuses()
    {
        var reading = WireContractManifest.ReadErrorCodes([typeof(ConflictingErrorCodes)]);

        reading.Problems.Should().ContainSingle().Which.Should().Contain("g:shared");
        // The entry still lists every status either constant declares, so a client handles both.
        reading.Codes.Should().ContainSingle().Which.Statuses.Should().Equal(400, 409);
    }

    [Fact]
    public void should_read_a_repeated_assembly_once()
    {
        var once = HeadlessWireContract.FindErrorCodeClasses([typeof(GeneralErrorCodes).Assembly]);
        var twice = HeadlessWireContract.FindErrorCodeClasses([
            typeof(GeneralErrorCodes).Assembly,
            typeof(GeneralErrorCodes).Assembly,
        ]);

        once.Should().Contain(typeof(GeneralErrorCodes));
        twice.Should().Equal(once);
    }

    [Fact]
    public void should_change_the_manifest_when_a_constant_is_added()
    {
        var codes = _ReadRepositoryCodes().Codes;
        var headers = WireContractManifest.ReadHeaders();
        var withExtra = WireContractManifest.ReadErrorCodes([
            .. WireContractManifest
                .FindErrorCodeClasses(WireContractManifest.AssemblyAnchors)
                .Where(type => !WireContractManifest.NonWireClasses.ContainsKey(type.FullName!)),
            typeof(ExtraErrorCodes),
        ]);

        WireContractManifest
            .Render(withExtra.Codes, headers)
            .Should()
            .NotBe(WireContractManifest.Render(codes, headers))
            .And.Contain("\"g:extra_code\"");
    }

    [Fact]
    public void should_read_every_public_error_codes_class_in_src()
    {
        var discovered = WireContractManifest
            .FindErrorCodeClasses(WireContractManifest.AssemblyAnchors)
            .Select(type => type.FullName!)
            .ToHashSet(StringComparer.Ordinal);

        var declared = RepositoryFiles
            .SourceFiles()
            .SelectMany(file =>
            {
                var text = File.ReadAllText(file);
                var ns = _Namespace.Match(text);

                return _PublicErrorCodesClass
                    .Matches(text)
                    .Select(match => $"{(ns.Success ? ns.Groups["ns"].Value + "." : "")}{match.Groups["name"].Value}");
            })
            .ToList();

        declared.Should().NotBeEmpty();
        declared
            .Should()
            .OnlyContain(
                name => discovered.Contains(name),
                "every public *ErrorCodes class must be read: reference its package from this project and add an anchor"
            );
    }

    [Fact]
    public void should_list_not_authorized_as_401_and_403()
    {
        var entry = _CommittedCodes()
            .Single(node => string.Equals((string?)node!["code"], "g:not_authorized", StringComparison.Ordinal))!;

        entry["statuses"]!.AsArray().Select(status => (int)status!).Should().Equal(401, 403);
    }

    [Theory]
    [InlineData(typeof(UnauthorizedException), 401)]
    [InlineData(typeof(ForbiddenException), 403)]
    [InlineData(typeof(ConflictException), 409)]
    public void should_give_each_exception_default_code_only_its_own_status(Type exception, int status)
    {
        // Each exception created from a message alone answers with its default code, and that code belongs to the one
        // status the exception maps to, so a client tells a 401, a 403, and a 409 apart by code alone.
        var code = (string)exception.GetField("DefaultErrorCode")!.GetRawConstantValue()!;
        var entry = _ReadRepositoryCodes()
            .Codes.Single(entry => string.Equals(entry.Code, code, StringComparison.Ordinal));

        entry.Statuses.Should().Equal(status);
    }

    [Theory]
    [InlineData(IdentityErrorCodes.Passwords.RequestForgetPasswordAttemptsExceeded)]
    [InlineData(IdentityErrorCodes.Passwords.RequestForgetPasswordCooldown)]
    [InlineData(IdentityErrorCodes.Emails.RequestVerifyEmailAttemptsExceeded)]
    [InlineData(IdentityErrorCodes.Emails.RequestVerifyEmailCooldown)]
    public void should_list_identity_request_limit_codes_as_429_only(string code)
    {
        // These codes travel in a TooManyRequestsException, which the exception handler answers with 429; listing 409
        // too would make a generated client expect a conflict the framework never writes for them.
        var entry = _ReadRepositoryCodes()
            .Codes.Single(entry => string.Equals(entry.Code, code, StringComparison.Ordinal));

        entry.Statuses.Should().Equal(429);
    }

    [Fact]
    public void should_mark_validation_rule_codes_as_422_field_errors()
    {
        var entry = _CommittedCodes()
            .Single(node => string.Equals((string?)node!["code"], "g:minimum_length", StringComparison.Ordinal))!;

        entry["statuses"]!.AsArray().Select(status => (int)status!).Should().Equal(422);
        ((bool)entry["fieldError"]!).Should().BeTrue();
    }

    [Fact]
    public void should_list_the_precondition_and_challenge_headers()
    {
        var names = WireContractManifest.ReadHeaders().Select(header => header.Name).ToList();

        names.Should().Contain(["If-Match", "If-None-Match", "Retry-After", "WWW-Authenticate", "Idempotent-Replayed"]);
    }

    private static WireErrorCodeReading _ReadRepositoryCodes()
    {
        return WireContractManifest.ReadErrorCodes(
            WireContractManifest
                .FindErrorCodeClasses(WireContractManifest.AssemblyAnchors)
                .Where(type => !WireContractManifest.NonWireClasses.ContainsKey(type.FullName!))
        );
    }

    private static JsonArray _CommittedCodes()
    {
        var text = File.ReadAllText(Path.Combine(RepositoryFiles.Root, WireContractManifest.RelativePath));

        return JsonNode.Parse(text)!["errorCodes"]!.AsArray();
    }

    [GeneratedRegex(@"^namespace\s+(?<ns>[\w.]+)\s*;", RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _Namespace { get; }

    [GeneratedRegex(
        @"^public\s+static\s+(?:partial\s+)?class\s+(?<name>\w+ErrorCodes)\b",
        RegexOptions.Multiline,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _PublicErrorCodesClass { get; }

    private static class UnannotatedErrorCodes
    {
        [ErrorCodeStatus(409)]
        public const string Annotated = "g:annotated";

        public const string Missing = "g:missing";
    }

    private static class ConflictingErrorCodes
    {
        [ErrorCodeStatus(409)]
        public const string First = "g:shared";

        [ErrorCodeStatus(400)]
        public const string Second = "g:shared";
    }

    private static class ExtraErrorCodes
    {
        [ErrorCodeStatus(409)]
        public const string Extra = "g:extra_code";
    }
}
