// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Authentication;
using Headless.Testing.Tests;

namespace Tests;

public sealed class RelationalAuthenticationOptionsValidatorTests : TestBase
{
    private sealed class TestRelationalAuthenticationOptions()
        : RelationalAuthenticationOptions(
            "authentication_challenges",
            "authentication_sessions",
            "authentication_authenticators",
            "authentication_recovery_codes"
        )
    {
        public static TestRelationalAuthenticationOptions CreateValid() =>
            new() { ConnectionString = "Host=localhost;Database=app" };
    }

    private sealed class TestRelationalAuthenticationOptionsValidator(StorageProvider provider, string displayName)
        : RelationalAuthenticationOptionsValidator<TestRelationalAuthenticationOptions>(provider, displayName);

    [Theory]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL")]
    [InlineData(StorageProvider.SqlServer, "SQL Server")]
    public void should_accept_default_table_names_for_both_providers(StorageProvider provider, string displayName)
    {
        var validator = new TestRelationalAuthenticationOptionsValidator(provider, displayName);

        var result = validator.Validate(TestRelationalAuthenticationOptions.CreateValid());

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL")]
    [InlineData(StorageProvider.SqlServer, "SQL Server")]
    public void should_accept_table_names_at_the_exact_postgresql_derived_identifier_limit(
        StorageProvider provider,
        string displayName
    )
    {
        var validator = new TestRelationalAuthenticationOptionsValidator(provider, displayName);
        var options = TestRelationalAuthenticationOptions.CreateValid();
        options.ChallengesTableName = new string('c', 44); // ix_ + 44 + _purpose_subject = 63 bytes
        options.SessionsTableName = new string('s', 40); // ix_ + 40 + _absolute_expires_at = 63 bytes
        options.AuthenticatorsTableName = new string('a', 60); // pk_ + 60 = 63 bytes
        options.RecoveryCodesTableName = new string('r', 46); // fk_ + 46 + _authenticator = 63 bytes

        var result = validator.Validate(options);

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", "ChallengesTableName", 45, "ix_", "_purpose_subject")]
    [InlineData(StorageProvider.SqlServer, "SQL Server", "ChallengesTableName", 45, "ix_", "_purpose_subject")]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", "SessionsTableName", 41, "ix_", "_absolute_expires_at")]
    [InlineData(StorageProvider.SqlServer, "SQL Server", "SessionsTableName", 41, "ix_", "_absolute_expires_at")]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", "AuthenticatorsTableName", 61, "pk_", "")]
    [InlineData(StorageProvider.SqlServer, "SQL Server", "AuthenticatorsTableName", 61, "pk_", "")]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", "RecoveryCodesTableName", 47, "fk_", "_authenticator")]
    [InlineData(StorageProvider.SqlServer, "SQL Server", "RecoveryCodesTableName", 47, "fk_", "_authenticator")]
    public void should_reject_table_name_whose_longest_derived_identifier_exceeds_postgresql_limit(
        StorageProvider provider,
        string displayName,
        string propertyName,
        int length,
        string expectedPrefix,
        string expectedSuffix
    )
    {
        var validator = new TestRelationalAuthenticationOptionsValidator(provider, displayName);
        var options = TestRelationalAuthenticationOptions.CreateValid();
        var tooLong = new string('t', length);

        switch (propertyName)
        {
            case nameof(RelationalAuthenticationOptions.ChallengesTableName):
                options.ChallengesTableName = tooLong;
                break;
            case nameof(RelationalAuthenticationOptions.SessionsTableName):
                options.SessionsTableName = tooLong;
                break;
            case nameof(RelationalAuthenticationOptions.AuthenticatorsTableName):
                options.AuthenticatorsTableName = tooLong;
                break;
            case nameof(RelationalAuthenticationOptions.RecoveryCodesTableName):
                options.RecoveryCodesTableName = tooLong;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(propertyName));
        }

        var result = validator.Validate(options);

        result.IsValid.Should().BeFalse();
        var error = result.Errors.Should().ContainSingle(e => e.PropertyName == propertyName).Subject;
        error.ErrorMessage.Should().Contain("63 bytes").And.Contain($"{expectedPrefix}{tooLong}{expectedSuffix}");
    }

    [Theory]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL")]
    [InlineData(StorageProvider.SqlServer, "SQL Server")]
    public void should_not_emit_derived_name_errors_when_table_names_are_blank(
        StorageProvider provider,
        string displayName
    )
    {
        var validator = new TestRelationalAuthenticationOptionsValidator(provider, displayName);
        var options = TestRelationalAuthenticationOptions.CreateValid();
        options.ChallengesTableName = "";
        options.SessionsTableName = " ";
        options.AuthenticatorsTableName = "  ";
        options.RecoveryCodesTableName = "\t";

        var result = validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().NotContain(e => e.ErrorMessage.Contains("63 bytes", StringComparison.Ordinal));
    }
}
