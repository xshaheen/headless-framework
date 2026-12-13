// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless;
using Headless.Api;
using Headless.Api.Identity;
using Headless.Api.Resources;
using Headless.Testing.Tests;

namespace Tests;

public sealed partial class HeadlessWireContractTests : TestBase
{
    [Fact]
    public void should_use_unified_prefix_and_lower_snake_case_for_every_wire_error_code()
    {
        var invalid = FrameworkErrorCodes
            .Read()
            .Where(entry => !_WireCodeShape.IsMatch(entry.Code))
            .Select(entry => $"{entry.Code} ({string.Join(", ", entry.Constants.Select(c => c.QualifiedName))})")
            .ToList();

        invalid
            .Should()
            .BeEmpty(
                "every framework wire error code must use g:, auth:, or user: with lower_snake_case (no kebab-case or module-specific prefixes)"
            );
    }

    [Fact]
    public void should_assign_each_error_code_to_one_owner()
    {
        var duplicates = FrameworkErrorCodes.Read().Where(entry => entry.Constants.Count > 1).ToList();

        duplicates
            .Should()
            .BeEmpty(
                "every wire code has one owner; found {0}",
                string.Join(
                    "; ",
                    duplicates.Select(entry =>
                        $"{entry.Code}: {string.Join(", ", entry.Constants.Select(c => c.QualifiedName))}"
                    )
                )
            );
    }

    [Fact]
    public void should_read_a_repeated_assembly_once()
    {
        var once = HeadlessWireContract.FindErrorCodeClasses([
            typeof(Headless.Primitives.ApiResultErrorCodes).Assembly,
        ]);
        var twice = HeadlessWireContract.FindErrorCodeClasses([
            typeof(Headless.Primitives.ApiResultErrorCodes).Assembly,
            typeof(Headless.Primitives.ApiResultErrorCodes).Assembly,
        ]);

        once.Should().Contain(typeof(Headless.Primitives.ApiResultErrorCodes));
        twice.Should().Equal(once);
    }

    [Fact]
    public void should_read_a_constant_added_to_an_error_codes_class()
    {
        var codes = HeadlessWireContract.ReadErrorCodes(FrameworkErrorCodes.WireClasses());
        var withExtra = HeadlessWireContract.ReadErrorCodes([
            .. FrameworkErrorCodes.WireClasses(),
            typeof(ExtraErrorCodes),
        ]);

        codes.Should().NotContain(code => string.Equals(code.Code, "g:extra_code", StringComparison.Ordinal));
        withExtra.Should().HaveCount(codes.Count + 1);
        withExtra
            .Single(code => string.Equals(code.Code, "g:extra_code", StringComparison.Ordinal))
            .Constants.Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be("Extra");
    }

    [Fact]
    public void should_read_every_public_error_codes_class_in_src()
    {
        var discovered = FrameworkErrorCodes
            .FindClasses()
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

    [Theory]
    [InlineData(typeof(UnauthorizedException))]
    [InlineData(typeof(ForbiddenException))]
    [InlineData(typeof(ConflictException))]
    public void should_include_each_exception_default_code_in_the_wire_contract(Type exception)
    {
        var code = (string)exception.GetField("DefaultErrorCode")!.GetRawConstantValue()!;

        FrameworkErrorCodes
            .Read()
            .Should()
            .ContainSingle(entry => string.Equals(entry.Code, code, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(IdentityErrors.Codes.Auth.RequestForgetPasswordAttemptsExceeded)]
    [InlineData(IdentityErrors.Codes.Auth.RequestForgetPasswordCooldown)]
    [InlineData(IdentityErrors.Codes.Auth.RequestVerifyEmailAttemptsExceeded)]
    [InlineData(IdentityErrors.Codes.Auth.RequestVerifyEmailCooldown)]
    public void should_include_identity_request_limit_codes_in_the_wire_contract(string code)
    {
        FrameworkErrorCodes
            .Read()
            .Should()
            .ContainSingle(entry => string.Equals(entry.Code, code, StringComparison.Ordinal));
    }

    [Fact]
    public void should_group_each_constant_by_its_class_without_the_namespace_or_codes_class()
    {
        var catalogCodes = HeadlessWireContract.ReadErrorCodes([typeof(IdentityErrors).Assembly]);
        var classCodes = HeadlessWireContract.ReadErrorCodes([typeof(ExtraErrorCodes)]);

        // A generated catalog's top-level and nested groups: the client names them after the catalog, not "Codes".
        _Constant(catalogCodes, IdentityErrors.Codes.Auth.InvalidToken)
            .Should()
            .Match<WireCodeConstant>(c =>
                c.TypeName == "Headless.Api.Identity.IdentityErrors.Codes.Auth" && c.Group == "IdentityErrors.Auth"
            );

        // An *ErrorCodes class keeps its own name and nesting, without the namespace.
        _Constant(classCodes, "g:extra_code").Group.Should().Be("HeadlessWireContractTests.ExtraErrorCodes");
    }

    private static WireCodeConstant _Constant(IReadOnlyList<WireErrorCode> codes, string code) =>
        codes.Single(entry => string.Equals(entry.Code, code, StringComparison.Ordinal)).Constants.Single();

    [Fact]
    public void should_list_the_precondition_and_challenge_headers()
    {
        var names = HeadlessWireContract.ReadHeaders().Select(header => header.Name).ToList();

        names.Should().Contain(["If-Match", "If-None-Match", "Retry-After", "WWW-Authenticate", "Idempotent-Replayed"]);
    }

    [GeneratedRegex(@"^(?:g|auth|user):[a-z][a-z0-9_]*$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _WireCodeShape { get; }

    [GeneratedRegex(@"^namespace\s+(?<ns>[\w.]+)\s*;", RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _Namespace { get; }

    [GeneratedRegex(
        @"^public\s+static\s+(?:partial\s+)?class\s+(?<name>\w+ErrorCodes)\b",
        RegexOptions.Multiline,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _PublicErrorCodesClass { get; }

    private static class ExtraErrorCodes
    {
        public const string Extra = "g:extra_code";
    }
}
