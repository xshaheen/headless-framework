// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation.TestHelper;
using Headless.Blobs.SshNet;
using Renci.SshNet;

namespace Tests;

public sealed class SshBlobStorageOptionsValidatorTests
{
    private readonly SshBlobStorageOptionsValidator _sut = new();

    [Fact]
    public void should_fail_when_connection_string_is_empty()
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = string.Empty;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.ConnectionString);
    }

    [Fact]
    public void should_fail_when_connection_string_is_null()
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = null!;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.ConnectionString);
    }

    [Fact]
    public void should_fail_when_proxy_type_is_invalid()
    {
        // given
        var options = _CreateValidOptions();
        options.ProxyType = (ProxyTypes)999;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.ProxyType);
    }

    [Fact]
    public void should_fail_when_max_concurrent_ops_is_zero()
    {
        // given
        var options = _CreateValidOptions();
        options.MaxConcurrentOperations = 0;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.MaxConcurrentOperations);
    }

    [Fact]
    public void should_fail_when_max_concurrent_ops_exceeds_100()
    {
        // given
        var options = _CreateValidOptions();
        options.MaxConcurrentOperations = 101;
        options.MaxPoolSize = 101;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.MaxConcurrentOperations);
    }

    [Fact]
    public void should_fail_when_max_pool_size_less_than_concurrent_ops()
    {
        // given
        var options = _CreateValidOptions();
        options.MaxConcurrentOperations = 10;
        options.MaxPoolSize = 5;

        // when
        var result = _sut.TestValidate(options);

        // then
        result
            .ShouldHaveValidationErrorFor(x => x.MaxPoolSize)
            .WithErrorMessage("MaxPoolSize must be >= MaxConcurrentOperations");
    }

    [Fact]
    public void should_pass_when_max_pool_size_equals_concurrent_ops()
    {
        // given
        var options = _CreateValidOptions();
        options.MaxConcurrentOperations = 10;
        options.MaxPoolSize = 10;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveValidationErrorFor(x => x.MaxPoolSize);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void should_fail_when_max_read_stream_connections_out_of_range(int value)
    {
        // given
        var options = _CreateValidOptions();
        options.MaxReadStreamConnections = value;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.MaxReadStreamConnections);
    }

    [Fact]
    public void should_default_max_read_stream_connections_to_four()
    {
        _CreateValidOptions().MaxReadStreamConnections.Should().Be(4);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public void should_fail_when_max_upload_stream_connections_out_of_range(int value)
    {
        // given
        var options = _CreateValidOptions();
        options.MaxUploadStreamConnections = value;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.MaxUploadStreamConnections);
    }

    [Fact]
    public void should_default_max_upload_stream_connections_to_four()
    {
        _CreateValidOptions().MaxUploadStreamConnections.Should().Be(4);
    }

    [Fact]
    public void should_pass_for_valid_options()
    {
        // given
        var options = _CreateValidOptions();

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData("sftp://user@localhost:22")]
    [InlineData("sftp://user:@localhost:22")]
    public void should_fail_when_no_password_or_private_key_and_none_auth_is_disallowed(string connectionString)
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = connectionString;
        options.PrivateKey = null;
        options.AllowNoneAuthentication = false;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.ConnectionString);
    }

    [Fact]
    public void should_pass_when_no_password_but_private_key_is_provided()
    {
        // given
        using var keyStream = new MemoryStream("dummy"u8.ToArray());
        var options = _CreateValidOptions();
        options.ConnectionString = "sftp://user@localhost:22";
        options.PrivateKey = keyStream;
        options.AllowNoneAuthentication = false;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void should_pass_when_no_password_and_allow_none_authentication_is_true()
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = "sftp://user@localhost:22";
        options.PrivateKey = null;
        options.AllowNoneAuthentication = true;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData("sftp://:secret@localhost:22")]
    [InlineData("sftp://:@localhost:22")]
    public void should_fail_when_connection_string_username_is_empty(string connectionString)
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = connectionString;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.ConnectionString);
    }

    [Theory]
    [InlineData("ftp://puser:ppass@proxy.local:21")]
    [InlineData("socks://puser:ppass@proxy.local:1080")]
    public void should_fail_when_proxy_scheme_is_unsupported_and_proxy_type_is_none(string proxy)
    {
        // given
        var options = _CreateValidOptions();
        options.Proxy = proxy;
        options.ProxyType = ProxyTypes.None;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldHaveValidationErrorFor(x => x.Proxy);
    }

    [Theory]
    [InlineData("http://puser:ppass@proxy.local:8080")]
    [InlineData("https://puser:ppass@proxy.local")]
    [InlineData("socks4://puser:ppass@proxy.local:1080")]
    [InlineData("socks4a://puser:ppass@proxy.local")]
    [InlineData("socks5://puser:ppass@proxy.local:1080")]
    [InlineData("socks5h://puser:ppass@proxy.local")]
    public void should_pass_when_proxy_uses_supported_scheme_with_default_proxy_type(string proxy)
    {
        // given
        var options = _CreateValidOptions();
        options.Proxy = proxy;
        options.ProxyType = ProxyTypes.None;

        // when
        var result = _sut.TestValidate(options);

        // then
        result.ShouldNotHaveAnyValidationErrors();
    }

    private static SshBlobStorageOptions _CreateValidOptions()
    {
        return new SshBlobStorageOptions
        {
            ConnectionString = "sftp://user:pass@localhost:22",
            ProxyType = ProxyTypes.None,
            MaxConcurrentOperations = 4,
            MaxPoolSize = 4,
        };
    }
}
