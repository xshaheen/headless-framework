// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.SqlServer;
using Headless.Testing.Tests;

namespace Tests;

public sealed class SqlServerMessagingOptionsValidatorTests : TestBase
{
    private readonly SqlServerMessagingOptionsValidator _validator = new();

    [Fact]
    public void should_fail_when_connection_string_and_db_context_are_both_missing()
    {
        // given
        var options = new SqlServerMessagingOptions { ConnectionString = null! };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("ConnectionString"));
    }

    [Fact]
    public void should_fail_when_connection_string_is_empty()
    {
        // given
        var options = new SqlServerMessagingOptions { ConnectionString = "" };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_fail_when_connection_string_is_whitespace()
    {
        // given
        var options = new SqlServerMessagingOptions { ConnectionString = "   " };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_succeed_when_connection_string_is_provided()
    {
        // given
        var options = new SqlServerMessagingOptions { ConnectionString = "Server=localhost;Database=test" };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_return_success_result_type()
    {
        // given
        var options = new SqlServerMessagingOptions { ConnectionString = "Server=localhost" };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_fail_when_lease_holder_max_length_is_too_small_for_node_identity_tags()
    {
        // given
        var options = new SqlServerMessagingOptions
        {
            ConnectionString = "Server=localhost",
            LeaseHolderMaxLength = DataStorageConstants.MinimumLeaseHolderMaxLength - 1,
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(SqlServerMessagingOptions.LeaseHolderMaxLength));
    }

    [Theory]
    [InlineData(850, true)]
    [InlineData(851, false)]
    public void should_validate_lease_holder_max_length_upper_bound(int maxLength, bool expectedValid)
    {
        // given
        var options = new SqlServerMessagingOptions
        {
            ConnectionString = "Server=localhost",
            LeaseHolderMaxLength = maxLength,
        };

        // when
        var result = _validator.Validate(options);

        // then
        result.IsValid.Should().Be(expectedValid);
        if (!expectedValid)
        {
            result
                .Errors.Should()
                .Contain(e => e.PropertyName == nameof(SqlServerMessagingOptions.LeaseHolderMaxLength));
        }
    }
}
