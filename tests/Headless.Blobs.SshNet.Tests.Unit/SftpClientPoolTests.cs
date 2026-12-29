// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using System.Security.Cryptography;
using Headless.Blobs.SshNet;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Renci.SshNet;

namespace Tests;

/// <summary>
/// Tests for SftpClientPool connection string parsing and pool behavior.
/// Note: Full pool behavior requires real SFTP connections (covered in integration tests).
/// These tests focus on:
/// - Options validation and configuration
/// - Disposal behavior
/// - Connection string format validation
/// </summary>
public sealed class SftpClientPoolTests : TestBase
{
    [Fact]
    public async Task should_throw_when_disposed_on_acquire()
    {
        // given
        var options = Options.Create(_CreateValidOptions());
        var pool = new SftpClientPool(options, NullLogger<SftpClientPool>.Instance);
        pool.Dispose();

        // when
        var act = async () => await pool.AcquireAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public void should_be_idempotent_on_multiple_dispose()
    {
        // given
        var options = Options.Create(_CreateValidOptions());
        using var pool = new SftpClientPool(options, NullLogger<SftpClientPool>.Instance);

        // when
        var act = () =>
        {
            pool.Dispose();
            pool.Dispose();
            pool.Dispose();
        };

        // then
        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_dispose_a_client_released_after_the_pool_is_disposed()
    {
        // given: a client still checked out when the host shuts the pool down
        var options = Options.Create(_CreateValidOptions());
        var pool = new SftpClientPool(options, NullLogger<SftpClientPool>.Instance);
        using var client = new SftpClient("localhost", "user", "pass");
        pool.Dispose();

        // when
        var act = async () => await pool.ReleaseAsync(client);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void should_serve_read_streams_from_a_separate_pool()
    {
        // given
        var options = Options.Create(_CreateValidOptions());
        using var pool = new SftpClientPool(options, NullLogger<SftpClientPool>.Instance);

        // when
        var readStreams = pool.ReadStreams;

        // then: a separate pool, whose own read-stream pool is itself (no further nesting)
        readStreams.Should().NotBeSameAs(pool);
        readStreams.ReadStreams.Should().BeSameAs(readStreams);
    }

    [Fact]
    public async Task should_dispose_the_read_stream_pool_with_the_pool()
    {
        // given
        var options = Options.Create(_CreateValidOptions());
        var pool = new SftpClientPool(options, NullLogger<SftpClientPool>.Instance);
        var readStreams = pool.ReadStreams;

        // when
        pool.Dispose();
        var act = async () => await readStreams.AcquireAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public void should_serve_upload_streams_from_a_separate_pool()
    {
        // given
        var options = Options.Create(_CreateValidOptions());
        using var pool = new SftpClientPool(options, NullLogger<SftpClientPool>.Instance);

        // when
        var uploadStreams = pool.UploadStreams;

        // then: separate from both the main and read-stream pools, with no further nesting
        uploadStreams.Should().NotBeSameAs(pool);
        uploadStreams.Should().NotBeSameAs(pool.ReadStreams);
        uploadStreams.UploadStreams.Should().BeSameAs(uploadStreams);
        uploadStreams.ReadStreams.Should().BeSameAs(uploadStreams);
    }

    [Fact]
    public async Task should_dispose_the_upload_stream_pool_with_the_pool()
    {
        // given
        var options = Options.Create(_CreateValidOptions());
        var pool = new SftpClientPool(options, NullLogger<SftpClientPool>.Instance);
        var uploadStreams = pool.UploadStreams;

        // when
        pool.Dispose();
        var act = async () => await uploadStreams.AcquireAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_offer_the_private_key_on_every_new_connection_when_the_key_is_a_stream()
    {
        // given: key auth against a port nothing listens on, so each acquire builds its credentials, then fails to
        // connect; the main, read-stream, and upload-stream pools each open connections of their own
        using var rsa = RSA.Create(2048);
        var options = _CreateValidOptions();
        options.ConnectionString = "sftp://user@127.0.0.1:1";
        options.PrivateKey = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var pool = new SftpClientPool(Options.Create(options), NullLogger<SftpClientPool>.Instance);

        // when
        var first = async () => await pool.AcquireAsync(AbortToken);
        var second = async () => await pool.AcquireAsync(AbortToken);
        var readStream = async () => await pool.ReadStreams.AcquireAsync(AbortToken);
        var uploadStream = async () => await pool.UploadStreams.AcquireAsync(AbortToken);

        // then: every attempt reaches the network instead of failing on a key stream the first one consumed
        await first.Should().ThrowAsync<SocketException>();
        await second.Should().ThrowAsync<SocketException>();
        await readStream.Should().ThrowAsync<SocketException>();
        await uploadStream.Should().ThrowAsync<SocketException>();
    }

    [Theory]
    [InlineData("sftp://user@127.0.0.1:1")]
    [InlineData("sftp://user:@127.0.0.1:1")]
    public async Task should_throw_when_no_password_or_private_key_and_none_auth_is_disallowed(string connectionString)
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = connectionString;
        options.PrivateKey = null;
        options.AllowNoneAuthentication = false;
        using var pool = new SftpClientPool(Options.Create(options), NullLogger<SftpClientPool>.Instance);

        // when
        var act = async () => await pool.AcquireAsync(AbortToken);

        // then - must fail before attempting a network connection
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("sftp://:secret@127.0.0.1:1", null)]
    [InlineData("sftp://:@127.0.0.1:1", null)]
    [InlineData("sftp://user:pass@127.0.0.1:1", "http://:secret@127.0.0.1:8080")]
    [InlineData("sftp://user:pass@127.0.0.1:1", "http://:@127.0.0.1:8080")]
    public async Task should_reject_empty_username_in_connection_string_or_proxy(string connectionString, string? proxy)
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = connectionString;
        options.Proxy = proxy;
        using var pool = new SftpClientPool(Options.Create(options), NullLogger<SftpClientPool>.Instance);

        // when
        var act = async () => await pool.AcquireAsync(AbortToken);

        // then - must throw InvalidOperationException rather than misreading the password as username or throwing IndexOutOfRangeException
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void should_allow_none_authentication_when_explicitly_enabled()
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = "sftp://user@localhost:22";
        options.AllowNoneAuthentication = true;

        // when
        var info = SftpClientPool.BuildConnectionInfo(options, privateKey: null);

        // then
        info.Username.Should().Be("user");
        info.AuthenticationMethods.Should().ContainSingle().Which.Should().BeOfType<NoneAuthenticationMethod>();
    }

    [Fact]
    public void should_preserve_colons_in_connection_string_and_proxy_passwords()
    {
        // given
        var options = _CreateValidOptions();
        options.ConnectionString = "sftp://user:pa:ss:word@localhost:22";
        options.Proxy = "http://puser:pr:oxy:pw@proxy.local:8080";

        // when
        var parsed = SftpClientPool.TryParseUserInfo("user:pa:ss:word", out var username, out var password);
        var info = SftpClientPool.BuildConnectionInfo(options, privateKey: null);

        // then
        parsed.Should().BeTrue();
        username.Should().Be("user");
        password.Should().Be("pa:ss:word");
        info.Username.Should().Be("user");
        info.AuthenticationMethods.Should().ContainSingle().Which.Should().BeOfType<PasswordAuthenticationMethod>();
        info.ProxyUsername.Should().Be("puser");
        info.ProxyPassword.Should().Be("pr:oxy:pw");
    }

    [Theory]
    [InlineData("socks4://puser:ppass@proxy.local:1081", ProxyTypes.Socks4, 1081)]
    [InlineData("socks4a://puser:ppass@proxy.local", ProxyTypes.Socks4, 1080)]
    [InlineData("socks5://puser:ppass@proxy.local:9050", ProxyTypes.Socks5, 9050)]
    [InlineData("socks5h://puser:ppass@proxy.local", ProxyTypes.Socks5, 1080)]
    public void should_auto_detect_socks_proxy_type_and_default_port_from_uri_scheme(
        string proxy,
        ProxyTypes expectedType,
        int expectedPort
    )
    {
        // given
        var options = _CreateValidOptions();
        options.Proxy = proxy;
        options.ProxyType = ProxyTypes.None;

        // when
        var info = SftpClientPool.BuildConnectionInfo(options, privateKey: null);

        // then
        info.ProxyType.Should().Be(expectedType);
        info.ProxyHost.Should().Be("proxy.local");
        info.ProxyPort.Should().Be(expectedPort);
    }

    [Theory]
    [InlineData(ProxyTypes.Socks4, "socks4://puser:ppass@proxy.local", 1080)]
    [InlineData(ProxyTypes.Socks5, "socks5://puser:ppass@proxy.local", 1080)]
    public void should_default_socks_proxy_port_when_proxy_type_is_explicit_and_port_is_omitted(
        ProxyTypes proxyType,
        string proxy,
        int expectedPort
    )
    {
        // given
        var options = _CreateValidOptions();
        options.Proxy = proxy;
        options.ProxyType = proxyType;

        // when
        var info = SftpClientPool.BuildConnectionInfo(options, privateKey: null);

        // then
        info.ProxyType.Should().Be(proxyType);
        info.ProxyPort.Should().Be(expectedPort);
    }

    [Theory]
    [InlineData("ftp://puser:ppass@proxy.local:21")]
    [InlineData("socks://puser:ppass@proxy.local:1080")]
    public void should_reject_unsupported_proxy_scheme_when_proxy_type_is_none(string proxy)
    {
        // given
        var options = _CreateValidOptions();
        options.Proxy = proxy;
        options.ProxyType = ProxyTypes.None;

        // when
        var act = () => SftpClientPool.BuildConnectionInfo(options, privateKey: null);

        // then
        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_dispose_client_when_connect_or_working_directory_fails(bool failOnConnect)
    {
        // given
        var client = Substitute.For<ISftpClient>();
        client.ConnectionInfo.Returns(new ConnectionInfo("localhost", "user", new NoneAuthenticationMethod("user")));

        if (failOnConnect)
        {
            client.ConnectAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new SocketException()));
        }
        else
        {
            client.ConnectAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            client.IsConnected.Returns(true);
            client.WorkingDirectory.Returns(_ => throw new InvalidOperationException("post-connect failure"));
        }

        using var pool = new SftpClientPool(
            Options.Create(_CreateValidOptions()),
            NullLogger<SftpClientPool>.Instance,
            _ => client
        );

        // when
        var act = async () => await pool.AcquireAsync(AbortToken);

        // then
        if (failOnConnect)
        {
            await act.Should().ThrowAsync<SocketException>();
        }
        else
        {
            await act.Should().ThrowAsync<InvalidOperationException>();
            client.Received(1).Disconnect();
        }

        client.Received(1).Dispose();
    }

    private static SshBlobStorageOptions _CreateValidOptions()
    {
        return new SshBlobStorageOptions
        {
            ConnectionString = "sftp://user:pass@localhost:22",
            MaxPoolSize = 4,
            MaxConcurrentOperations = 4,
        };
    }
}
