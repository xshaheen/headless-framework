// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless;
using Headless.Api;
using Headless.Api.Identity.Resources;
using Headless.Api.Resources;
using Headless.Testing.Tests;
using ErrorCodeStatusAttribute = Headless.Primitives.ErrorCodeStatusAttribute;

namespace Tests;

public sealed partial class HeadlessWireContractTests : TestBase
{
    [Fact]
    public void should_give_every_error_code_constant_a_status()
    {
        FrameworkErrorCodes.Read().Problems.Should().BeEmpty();
    }

    [Fact]
    public void should_use_unified_prefix_and_lower_snake_case_for_every_wire_error_code()
    {
        var invalid = FrameworkErrorCodes
            .Read()
            .Codes.Where(entry => !_WireCodeShape.IsMatch(entry.Code))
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

        var duplicates = FrameworkErrorCodes.Read().Codes.Where(entry => entry.Constants.Count > 1).ToList();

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
    public void should_report_a_constant_without_a_status()
    {
        var reading = HeadlessWireContract.ReadErrorCodes([typeof(UnannotatedErrorCodes)]);

        reading.Problems.Should().ContainSingle().Which.Should().Contain("UnannotatedErrorCodes.Missing");
        reading.Codes.Select(code => code.Code).Should().Equal("g:annotated");
    }

    [Fact]
    public void should_report_one_code_declared_with_two_statuses()
    {
        var reading = HeadlessWireContract.ReadErrorCodes([typeof(ConflictingErrorCodes)]);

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
    public void should_read_a_constant_added_to_an_error_codes_class()
    {
        var codes = FrameworkErrorCodes.Read().Codes;
        var withExtra = HeadlessWireContract.ReadErrorCodes([
            .. FrameworkErrorCodes.WireClasses(),
            typeof(ExtraErrorCodes),
        ]);

        codes.Should().NotContain(code => string.Equals(code.Code, "g:extra_code", StringComparison.Ordinal));
        withExtra.Codes.Should().HaveCount(codes.Count + 1);
        withExtra
            .Codes.Single(code => string.Equals(code.Code, "g:extra_code", StringComparison.Ordinal))
            .Statuses.Should()
            .Equal(409);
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

    [Fact]
    public void should_list_idempotency_key_reused_as_409_and_422()
    {
        _Entry(Headless.Idempotency.HttpIdempotencyErrorCodes.KeyReused).Statuses.Should().Equal(409, 422);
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

        _Entry(code).Statuses.Should().Equal(status);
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
        _Entry(code).Statuses.Should().Equal(429);
    }

    [Fact]
    public void should_mark_validation_rule_codes_as_422_field_errors()
    {
        var entry = _Entry("g:minimum_length");

        entry.Statuses.Should().Equal(422);
        entry.IsFieldError.Should().BeTrue();
    }

    [Fact]
    public void should_list_the_precondition_and_challenge_headers()
    {
        var names = HeadlessWireContract.ReadHeaders().Select(header => header.Name).ToList();

        names.Should().Contain(["If-Match", "If-None-Match", "Retry-After", "WWW-Authenticate", "Idempotent-Replayed"]);
    }

    private static WireErrorCode _Entry(string code)
    {
        return FrameworkErrorCodes
            .Read()
            .Codes.Single(entry => string.Equals(entry.Code, code, StringComparison.Ordinal));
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
