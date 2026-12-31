// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless;
using Headless.Api;
using Headless.Api.Identity;
using Headless.Api.Resources;
using Headless.Features;
using Headless.FluentValidation;
using Headless.Permissions;
using Headless.Primitives;
using Headless.Settings;
using Headless.Testing.Tests;
using File = System.IO.File;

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
        var once = HeadlessWireContract.FindErrorCodeClasses([typeof(Headless.Primitives.CommonErrorCodes).Assembly]);
        var twice = HeadlessWireContract.FindErrorCodeClasses([
            typeof(Headless.Primitives.CommonErrorCodes).Assembly,
            typeof(Headless.Primitives.CommonErrorCodes).Assembly,
        ]);

        once.Should().Contain(typeof(Headless.Primitives.CommonErrorCodes));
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
            .Scan("src/**/*.cs")
            .SelectMany(file =>
            {
                var text = File.ReadAllText(RepositoryFiles.FullPath(file));
                var ns = _Namespace.Match(text);

                return _PublicErrorCodesClass
                    .Matches(text)
                    .Select(match => $"{(ns.Success ? ns.Groups["ns"].Value + "." : "")}{match.Groups["name"].Value}");
            })
            .ToList();

        declared.Should().NotBeEmpty();
        declared
            .Where(name => !FrameworkErrorCodes.NonWireClasses.ContainsKey(name))
            .Should()
            .OnlyContain(
                name => discovered.Contains(name),
                "every public wire *ErrorCodes class must be read: reference its package from this project and add an anchor"
            );
        discovered
            .Should()
            .NotContain(
                FrameworkErrorCodes.NonWireClasses.Keys,
                "non-wire driver classes such as SqlErrorCodes must not join the wire contract"
            );
    }

    [Fact]
    public void should_exclude_sql_error_codes_from_wire_error_codes()
    {
        var classes = HeadlessWireContract.FindErrorCodeClasses([typeof(SqlErrorCodes).Assembly]);
        var codes = HeadlessWireContract.ReadErrorCodes([typeof(SqlErrorCodes).Assembly]);

        classes.Should().NotContain(typeof(SqlErrorCodes));
        codes
            .Should()
            .NotContain(entry =>
                string.Equals(entry.Code, SqlErrorCodes.PostgreSql.UniqueViolation, StringComparison.Ordinal)
            );
    }

    [Theory]
    [InlineData(typeof(Headless.Primitives.CommonErrorCodes))]
    [InlineData(typeof(Headless.FluentValidation.FluentValidatorErrorCodes))]
    public void should_register_framework_error_code_classes_as_resource_catalogs(Type errorCodesType)
    {
        var reflected = HeadlessWireContract
            .ReadErrorCodes([errorCodesType])
            .SelectMany(entry => entry.Constants)
            .OrderBy(constant => constant.QualifiedName, StringComparer.Ordinal)
            .ToList();

        var fromCatalog = HeadlessWireContract
            .ReadResourceCatalogs([errorCodesType.Assembly])
            .Where(entry =>
                entry.Kind == Headless.Primitives.ResourceCatalogKind.Error
                && string.Equals(entry.TypeName, errorCodesType.FullName, StringComparison.Ordinal)
            )
            .Select(entry => new WireCodeConstant(entry.Code, entry.Package, entry.TypeName, entry.Name, entry.Group))
            .OrderBy(constant => constant.QualifiedName, StringComparer.Ordinal)
            .ToList();

        fromCatalog.Should().Equal(reflected);
    }

    [Fact]
    public void should_include_the_default_code_of_each_error_kind_in_the_wire_contract()
    {
        Error[] errors =
        [
            Error.InvalidRequest(),
            Error.Conflict("Taken."),
            Error.Forbidden("Not yours."),
            Error.Unauthenticated(),
            Error.PreconditionFailed(),
            Error.RateLimited(TimeSpan.FromSeconds(1)),
            Error.Unavailable(),
        ];

        // Literal values: a client that is not .NET compares against these strings, so a rename must not pass unseen.
        errors
            .Select(error => error.Code)
            .Should()
            .Equal(
                "g:invalid_request",
                "g:conflict",
                "g:forbidden",
                "g:unauthenticated",
                "g:precondition_failed",
                "g:rate_limited",
                "g:unavailable"
            );
        FrameworkErrorCodes.Read().Select(entry => entry.Code).Should().Contain(errors.Select(error => error.Code));

        // No kind has a parameterless not-found or validation error, but a 404 without one and a set of fields use these.
        CommonErrorCodes.NotFound.Should().Be("g:not_found");
        Error.Validation(("name", "Required.")).Code.Should().Be("g:validation_failed");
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
    public void should_carry_declared_params_for_catalog_errors_and_null_for_reflected_error_codes()
    {
        var frameworkCodes = FrameworkErrorCodes.Read().ToDictionary(entry => entry.Code, StringComparer.Ordinal);

        // Generated catalog error with captured param carries typed parameter metadata.
        frameworkCodes[GeneralErrors.Codes.InvalidParameterValue]
            .Params.Should()
            .Equal(new ResourceCatalogParam("parameter", ResourceCatalogParamType.String));

        // Generated catalog error with no captured params carries an empty non-null list (known empty).
        frameworkCodes[IdentityErrors.Codes.Auth.InvalidToken].Params.Should().NotBeNull().And.BeEmpty();

        // The framework sends its common codes without params, so they are known empty too.
        frameworkCodes[CommonErrorCodes.Conflict].Params.Should().NotBeNull().And.BeEmpty();

        // A reflected *ErrorCodes class declares no params, so they stay null (unknown).
        HeadlessWireContract.ReadErrorCodes([typeof(ExtraErrorCodes)]).Single().Params.Should().BeNull();
    }

    // Each of these sends params to clients, so an undeclared one publishes an empty schema in x-headless-error-codes.
    [Theory]
    [InlineData(IdentityErrors.Codes.Auth.InvalidUsername, "userName:String")]
    [InlineData(IdentityErrors.Codes.Auth.InvalidEmail, "email:String")]
    [InlineData(IdentityErrors.Codes.Auth.InvalidRole, "name:String")]
    [InlineData(IdentityErrors.Codes.Auth.DuplicateRoleName, "name:String")]
    [InlineData(IdentityErrors.Codes.Auth.AlreadyInRole, "name:String")]
    [InlineData(IdentityErrors.Codes.Auth.NotInRole, "name:String")]
    [InlineData(IdentityErrors.Codes.Auth.PasswordTooShort, "minLength:Int")]
    [InlineData(IdentityErrors.Codes.Auth.PasswordRequiresUniqueChars, "uniqueChars:Int")]
    [InlineData(IdentityErrors.Codes.Auth.RequestForgetPasswordAttemptsExceeded, "period:TimeSpan,maxAttempts:Int")]
    [InlineData(
        IdentityErrors.Codes.Auth.RequestForgetPasswordCooldown,
        "timeUntilNextRequest:TimeSpan,timeToCooldown:TimeSpan"
    )]
    [InlineData(IdentityErrors.Codes.Auth.RequestVerifyEmailAttemptsExceeded, "maxAttempts:Int,period:TimeSpan")]
    [InlineData(
        IdentityErrors.Codes.Auth.RequestVerifyEmailCooldown,
        "timeUntilNextRequest:TimeSpan,timeToCooldown:TimeSpan"
    )]
    [InlineData(IdentityErrors.Codes.User.DuplicateUsername, "userName:String")]
    [InlineData(IdentityErrors.Codes.User.DuplicateEmail, "email:String")]
    [InlineData(PermissionErrors.Codes.PermissionSomeNotDefined, "permissionNames:Any")]
    [InlineData(PermissionErrors.Codes.PermissionSomeDisabled, "permissionNames:Any")]
    [InlineData(PermissionErrors.Codes.PermissionProviderNotAllowedForSome, "providerName:String,permissionNames:Any")]
    [InlineData(PermissionErrors.Codes.PermissionVersionMismatch, "providerName:String")]
    [InlineData(FeatureErrors.Codes.FeatureCurrentlyNotAvailable, "type:String,featureNames:Any")]
    [InlineData(FeatureErrors.Codes.FeatureVersionMismatch, "providerName:String")]
    [InlineData(SettingErrors.Codes.SettingVersionMismatch, "providerName:String")]
    [InlineData(FluentValidatorErrors.Codes.InvalidOriginScheme, "scheme:String")]
    public void should_declare_every_param_that_a_framework_catalog_error_sends(string code, string expected)
    {
        var entry = FrameworkErrorCodes.Read().Single(e => string.Equals(e.Code, code, StringComparison.Ordinal));

        string.Join(',', entry.Params!.Select(param => $"{param.Name}:{param.Type}")).Should().Be(expected);
        entry.Params!.Should().OnlyContain(param => !param.IsNullable);
    }

    [Fact]
    public void should_publish_params_for_every_framework_code()
    {
        FrameworkErrorCodes.Read().Where(entry => entry.Params is null).Select(entry => entry.Code).Should().BeEmpty();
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
