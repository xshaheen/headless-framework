// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

public sealed class PostgreSqlMessagingOptionsValidatorTests : TestBase
{
    private readonly PostgreSqlMessagingOptionsValidator _sut = new();

    [Fact]
    public void should_succeed_when_connection_string_is_provided()
    {
        // given
        var options = new PostgreSqlMessagingOptions { ConnectionString = "Host=localhost;Database=test" };

        // when
        var result = _sut.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_succeed_when_data_source_is_provided()
    {
        // given
        var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=test");
        var options = new PostgreSqlMessagingOptions { DataSource = dataSource };

        // when
        var result = _sut.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
        dataSource.Dispose();
    }

    [Fact]
    public void should_succeed_when_both_connection_string_and_data_source_are_provided()
    {
        // given
        var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=test");
        var options = new PostgreSqlMessagingOptions
        {
            ConnectionString = "Host=localhost;Database=other",
            DataSource = dataSource,
        };

        // when
        var result = _sut.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
        dataSource.Dispose();
    }

    [Fact]
    public void should_fail_when_neither_connection_string_nor_data_source_is_provided()
    {
        // given
        var options = new PostgreSqlMessagingOptions();

        // when
        var result = _sut.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("DataSource"));
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("ConnectionString"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_fail_when_connection_string_is_null_or_whitespace_and_data_source_is_null(
        string? connectionString
    )
    {
        // given
        var options = new PostgreSqlMessagingOptions { ConnectionString = connectionString };

        // when
        var result = _sut.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_pass_named_options()
    {
        // given
        var options = new PostgreSqlMessagingOptions { ConnectionString = "Host=localhost;Database=test" };

        // when
        var result = _sut.Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_fail_when_lease_holder_max_length_is_too_small_for_node_identity_tags()
    {
        // given
        var options = new PostgreSqlMessagingOptions
        {
            ConnectionString = "Host=localhost;Database=test",
            LeaseHolderMaxLength = DataStorageConstants.MinimumLeaseHolderMaxLength - 1,
        };

        // when
        var result = _sut.Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(PostgreSqlMessagingOptions.LeaseHolderMaxLength));
    }

    [Theory]
    [InlineData(850, true)]
    [InlineData(851, false)]
    public void should_validate_lease_holder_max_length_upper_bound(int maxLength, bool expectedValid)
    {
        // given
        var options = new PostgreSqlMessagingOptions
        {
            ConnectionString = "Host=localhost;Database=test",
            LeaseHolderMaxLength = maxLength,
        };

        // when
        var result = _sut.Validate(options);

        // then
        result.IsValid.Should().Be(expectedValid);
        if (!expectedValid)
        {
            result
                .Errors.Should()
                .Contain(e => e.PropertyName == nameof(PostgreSqlMessagingOptions.LeaseHolderMaxLength));
        }
    }
}
