// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless;
using Headless.Api;
using Headless.Api.Identity.Resources;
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
        // GeneralErrorCodes intentionally re-exports the five cross-cutting defaults declared in ApiResultErrorCodes
        // so Headless.Api consumers have one lookup class without duplicating string literals. Every other wire code
        // must belong to a single *ErrorCodes class.
        var allowedSharedOwners = new HashSet<string>(StringComparer.Ordinal)
        {
            Headless.Primitives.ApiResultErrorCodes.Unauthorized,
            Headless.Primitives.ApiResultErrorCodes.Forbidden,
            Headless.Primitives.ApiResultErrorCodes.Conflict,
            Headless.Primitives.ApiResultErrorCodes.PreconditionFailed,
            Headless.Primitives.ApiResultErrorCodes.RateLimitExceeded,
        };

        var duplicates = FrameworkErrorCodes.Read().Where(entry => entry.Constants.Count > 1).ToList();

        foreach (var entry in duplicates)
        {
            allowedSharedOwners
                .Should()
                .Contain(
                    entry.Code,
                    $"error code '{entry.Code}' is declared in multiple places: {string.Join(", ", entry.Constants.Select(c => c.QualifiedName))}"
                );

            entry
                .Constants.Select(c => c.TypeName)
                .Should()
                .BeEquivalentTo(
                    [typeof(Headless.Primitives.ApiResultErrorCodes).FullName!, typeof(GeneralErrorCodes).FullName!],
                    $"shared code '{entry.Code}' may only be re-exported between ApiResultErrorCodes and GeneralErrorCodes"
                );
        }

        duplicates.Select(entry => entry.Code).Should().BeEquivalentTo(allowedSharedOwners);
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
    public void should_read_a_constant_added_to_an_error_codes_class()
    {
        var codes = FrameworkErrorCodes.Read();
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
    [InlineData(IdentityErrorCodes.Passwords.RequestForgetPasswordAttemptsExceeded)]
    [InlineData(IdentityErrorCodes.Passwords.RequestForgetPasswordCooldown)]
    [InlineData(IdentityErrorCodes.Emails.RequestVerifyEmailAttemptsExceeded)]
    [InlineData(IdentityErrorCodes.Emails.RequestVerifyEmailCooldown)]
    public void should_include_identity_request_limit_codes_in_the_wire_contract(string code)
    {
        FrameworkErrorCodes
            .Read()
            .Should()
            .ContainSingle(entry => string.Equals(entry.Code, code, StringComparison.Ordinal));
    }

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
