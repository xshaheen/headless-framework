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
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", "ChallengesTableName", 44)]
    [InlineData(StorageProvider.SqlServer, "SQL Server", "ChallengesTableName", 44)]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", "SessionsTableName", 40)]
    [InlineData(StorageProvider.SqlServer, "SQL Server", "SessionsTableName", 40)]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", "AuthenticatorsTableName", 60)]
    [InlineData(StorageProvider.SqlServer, "SQL Server", "AuthenticatorsTableName", 60)]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", "RecoveryCodesTableName", 46)]
    [InlineData(StorageProvider.SqlServer, "SQL Server", "RecoveryCodesTableName", 46)]
    public void should_accept_table_name_at_the_exact_postgresql_derived_identifier_limit(
        StorageProvider provider,
        string displayName,
        string propertyName,
        int length
    )
    {
        var validator = new TestRelationalAuthenticationOptionsValidator(provider, displayName);
        var options = TestRelationalAuthenticationOptions.CreateValid();
        _SetTableName(options, propertyName, new string('t', length));

        var result = validator.Validate(options);

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("ChallengesTableName", 44, true)]
    [InlineData("ChallengesTableName", 45, false)]
    [InlineData("SessionsTableName", 40, true)]
    [InlineData("SessionsTableName", 41, false)]
    [InlineData("AuthenticatorsTableName", 60, true)]
    [InlineData("AuthenticatorsTableName", 61, false)]
    [InlineData("RecoveryCodesTableName", 46, true)]
    [InlineData("RecoveryCodesTableName", 47, false)]
    public void should_enforce_derived_identifier_bounds_for_sql_server_special_identifier_characters(
        string propertyName,
        int length,
        bool expectedValid
    )
    {
        var validator = new TestRelationalAuthenticationOptionsValidator(StorageProvider.SqlServer, "SQL Server");
        var options = TestRelationalAuthenticationOptions.CreateValid();
        _SetTableName(options, propertyName, "T@$" + new string('#', length - 3));

        var result = validator.Validate(options);

        result.IsValid.Should().Be(expectedValid);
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
        _SetTableName(options, propertyName, tooLong);

        var result = validator.Validate(options);

        result.IsValid.Should().BeFalse();
        var error = result.Errors.Should().ContainSingle(e => e.PropertyName == propertyName).Subject;
        error.ErrorMessage.Should().Contain("63 bytes").And.Contain($"{expectedPrefix}{tooLong}{expectedSuffix}");
    }

    [Theory]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", 52, true)] // 14 + 4 + 44 + 40 + 52 + 46 = 200
    [InlineData(StorageProvider.SqlServer, "SQL Server", 52, true)]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL", 53, false)] // 14 + 4 + 44 + 40 + 53 + 46 = 201
    [InlineData(StorageProvider.SqlServer, "SQL Server", 53, false)]
    public void should_bound_combined_custom_table_names_by_schema_history_feature_id_limit(
        StorageProvider provider,
        string displayName,
        int authenticatorsLength,
        bool expectedValid
    )
    {
        var validator = new TestRelationalAuthenticationOptionsValidator(provider, displayName);
        var options = TestRelationalAuthenticationOptions.CreateValid();
        options.ChallengesTableName = new string('c', 44);
        options.SessionsTableName = new string('s', 40);
        options.AuthenticatorsTableName = new string('a', authenticatorsLength);
        options.RecoveryCodesTableName = new string('r', 46);

        var result = validator.Validate(options);

        result.IsValid.Should().Be(expectedValid);

        if (!expectedValid)
        {
            result.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Contain("200-character");
        }
    }

    [Theory]
    [InlineData(StorageProvider.PostgreSql, "PostgreSQL")]
    [InlineData(StorageProvider.SqlServer, "SQL Server")]
    public void should_not_emit_derived_name_errors_when_table_names_are_null_or_blank(
        StorageProvider provider,
        string displayName
    )
    {
        var validator = new TestRelationalAuthenticationOptionsValidator(provider, displayName);
        var options = TestRelationalAuthenticationOptions.CreateValid();
        options.ChallengesTableName = null!;
        options.SessionsTableName = "";
        options.AuthenticatorsTableName = "  ";
        options.RecoveryCodesTableName = "\t";

        var result = validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result
            .Errors.Should()
            .NotContain(e =>
                e.ErrorMessage.Contains("63 bytes", StringComparison.Ordinal)
                || e.ErrorMessage.Contains("200-character", StringComparison.Ordinal)
            );
    }

    private static void _SetTableName(TestRelationalAuthenticationOptions options, string propertyName, string value)
    {
        switch (propertyName)
        {
            case nameof(RelationalAuthenticationOptions.ChallengesTableName):
                options.ChallengesTableName = value;
                break;
            case nameof(RelationalAuthenticationOptions.SessionsTableName):
                options.SessionsTableName = value;
                break;
            case nameof(RelationalAuthenticationOptions.AuthenticatorsTableName):
                options.AuthenticatorsTableName = value;
                break;
            case nameof(RelationalAuthenticationOptions.RecoveryCodesTableName):
                options.RecoveryCodesTableName = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(propertyName));
        }
    }
}
