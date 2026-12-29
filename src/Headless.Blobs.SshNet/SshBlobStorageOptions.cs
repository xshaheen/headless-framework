// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Renci.SshNet;

namespace Headless.Blobs.SshNet;

/// <summary>Configuration for the SFTP blob storage provider.</summary>
[ConfigurationSchema(SectionPath, AllowNamedSections = true, ExclusionPaths = [nameof(PrivateKey)])]
public sealed class SshBlobStorageOptions
{
    /// <summary>
    /// The canonical configuration section path for SSH/SFTP blob storage options (<c>Headless:Blobs:SshNet</c>).
    /// Default registrations bind this section; named registrations bind <c>Headless:Blobs:SshNet:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Blobs:SshNet";

    /// <summary>
    /// SFTP connection URI in the form <c>sftp://user:password@host:port</c>. Required.
    /// The password is URL-decoded before use, so special characters must be percent-encoded.
    /// </summary>
    public required string ConnectionString { get; set; }

    /// <summary>
    /// Optional proxy URI (<c>http://user:pass@host:port</c> or a SOCKS URI). When set,
    /// <see cref="ProxyType"/> is auto-detected from the scheme if left at <see cref="ProxyTypes.None"/>.
    /// </summary>
    public string? Proxy { get; set; }

    /// <summary>
    /// Proxy type to use with <see cref="Proxy"/>. Defaults to <see cref="ProxyTypes.None"/>. When a proxy
    /// URI is provided and this is <see cref="ProxyTypes.None"/>, HTTP or SOCKS proxy is auto-detected from the URI scheme.
    /// </summary>
    /// <remarks>
    /// This is a deliberate full-fidelity pass-through of the SSH.NET type <see cref="ProxyTypes"/>: the whole
    /// proxy-type vocabulary is exposed verbatim so no SSH.NET option is lost behind a lossy Headless wrapper. It
    /// intentionally couples this option to <c>SSH.NET</c>.
    /// </remarks>
    public ProxyTypes ProxyType { get; set; } = ProxyTypes.None;

    /// <summary>
    /// Optional private key stream for SSH public-key authentication. When provided, a
    /// <see cref="Renci.SshNet.PrivateKeyAuthenticationMethod"/> is added alongside any password method. The store reads
    /// the stream once, when its connection pool is created, and disposes it.
    /// </summary>
    public Stream? PrivateKey { get; set; }

    /// <summary>Passphrase for the <see cref="PrivateKey"/>, or <see langword="null"/> for unencrypted keys.</summary>
    public string? PrivateKeyPassPhrase { get; set; }

    /// <summary>
    /// Maximum concurrent operations for bulk upload/delete. Default is 4.
    /// SSH/SFTP connections have limited channel capacity, so this should be kept low.
    /// </summary>
    public int MaxConcurrentOperations { get; set; } = 4;

    /// <summary>
    /// Maximum pooled SFTP connections. Must be >= MaxConcurrentOperations.
    /// Each connection uses ~40-70KB memory. Default is 4.
    /// </summary>
    public int MaxPoolSize { get; set; } = 4;

    /// <summary>
    /// Maximum SFTP connections held by open read streams, the results of
    /// <see cref="IBlobStorage.OpenReadStreamAsync"/>. Default is 4.
    /// </summary>
    /// <remarks>
    /// A read stream keeps its connection until the caller disposes it, so a download read at a slow client's pace
    /// (for example through the signed-URL endpoint) holds the connection for the whole transfer. These connections
    /// are separate from the <see cref="MaxPoolSize"/> pool, so open streams never block uploads, deletes, listings,
    /// or info reads; once all of them are in use, the next <c>OpenReadStreamAsync</c> waits for a stream to be
    /// disposed or for its own cancellation.
    /// </remarks>
    public int MaxReadStreamConnections { get; set; } = 4;

    /// <summary>
    /// Maximum SFTP connections held by uploads whose source is not a <see cref="MemoryStream"/>. Default is 4.
    /// </summary>
    /// <remarks>
    /// Such an upload holds its connection while it reads the source, so an upload sent at a slow client's pace (for
    /// example a request body through the signed-URL endpoint) holds it for the whole transfer. A seekable source, such
    /// as a buffered request body, still counts, because it can still read from the network. These connections are
    /// separate from the <see cref="MaxPoolSize"/> pool, so slow uploads never block deletes, listings, info reads, or
    /// in-memory uploads; once all of them are in use, the next such upload waits for one to finish or for its own
    /// cancellation. All such uploads share this budget, so a slow sender can fill it. A store can therefore hold up to
    /// <see cref="MaxPoolSize"/> + <see cref="MaxReadStreamConnections"/> + <see cref="MaxUploadStreamConnections"/> SSH
    /// connections.
    /// </remarks>
    public int MaxUploadStreamConnections { get; set; } = 4;

    /// <summary>
    /// Allow none-authentication fallback. When false (default), throws if no password or private key is provided.
    /// Set to true only if intentionally using passwordless authentication.
    /// </summary>
    public bool AllowNoneAuthentication { get; set; }
}

internal sealed class SshBlobStorageOptionsValidator : AbstractValidator<SshBlobStorageOptions>
{
    public SshBlobStorageOptionsValidator()
    {
        RuleFor(x => x.ConnectionString)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(static connectionString =>
                Uri.TryCreate(connectionString, UriKind.Absolute, out var uri)
                && SftpClientPool.TryParseUserInfo(uri.UserInfo, out _, out _)
            )
            .WithMessage("ConnectionString must be an absolute URI containing a non-empty username.");

        RuleFor(x => x)
            .Must(static options =>
                options.AllowNoneAuthentication
                || options.PrivateKey is not null
                || (
                    Uri.TryCreate(options.ConnectionString, UriKind.Absolute, out var uri)
                    && SftpClientPool.TryParseUserInfo(uri.UserInfo, out _, out var password)
                    && !string.IsNullOrEmpty(password)
                )
            )
            .When(static x =>
                !string.IsNullOrEmpty(x.ConnectionString)
                && Uri.TryCreate(x.ConnectionString, UriKind.Absolute, out var uri)
                && SftpClientPool.TryParseUserInfo(uri.UserInfo, out _, out _)
            )
            .WithName(nameof(SshBlobStorageOptions.ConnectionString))
            .WithMessage(
                "ConnectionString must include a password, or provide PrivateKey, or set AllowNoneAuthentication to true."
            );

        RuleFor(x => x.Proxy)
            .Cascade(CascadeMode.Stop)
            .Must(static proxy =>
                Uri.TryCreate(proxy, UriKind.Absolute, out var uri)
                && SftpClientPool.TryParseUserInfo(uri.UserInfo, out _, out _)
            )
            .WithMessage("Proxy must be an absolute URI containing a non-empty username.")
            .Must(
                static (options, proxy) =>
                    Uri.TryCreate(proxy, UriKind.Absolute, out var uri)
                    && SftpClientPool.TryResolveProxyType(uri, options.ProxyType, out _)
            )
            .WithMessage(
                "Proxy scheme must be http, https, socks4, socks4a, socks5, or socks5h when ProxyType is None."
            )
            .When(static x => !string.IsNullOrEmpty(x.Proxy));

        RuleFor(x => x.ProxyType).IsInEnum();
        RuleFor(x => x.MaxConcurrentOperations).InclusiveBetween(1, 100);

        RuleFor(x => x.MaxPoolSize)
            .InclusiveBetween(1, 100)
            .GreaterThanOrEqualTo(x => x.MaxConcurrentOperations)
            .WithMessage("MaxPoolSize must be >= MaxConcurrentOperations");

        RuleFor(x => x.MaxReadStreamConnections).InclusiveBetween(1, 100);
        RuleFor(x => x.MaxUploadStreamConnections).InclusiveBetween(1, 100);
    }
}
