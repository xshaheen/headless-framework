// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Blobs;

/// <summary>Mints and verifies the data-protection tokens carried in signed blob URLs.</summary>
/// <remarks>
/// The token authenticates every field, so a URL for one blob, store, or verb cannot be replayed for another. Expiry
/// travels inside the payload and is checked against the injected <see cref="TimeProvider"/> rather than through
/// <c>ITimeLimitedDataProtector</c>, which reads the system clock directly.
/// </remarks>
internal sealed class BlobSignedUrlSigner(
    IServiceProvider serviceProvider,
    TimeProvider timeProvider,
    IOptions<BlobSignedUrlOptions> options
)
{
    // Bumping the version invalidates every URL minted with the previous payload layout instead of misreading it.
    private const byte _PayloadVersion = 2;

    // Resolved on first use, not at construction. The signer is built while its store is being built, and a key ring
    // persisted to blob storage (PersistKeysToBlobStorage) resolves that same store when data protection starts, so an
    // eager dependency would deadlock the container on the half-built singleton.
    private readonly Lazy<IDataProtector> _protector = new(() =>
        serviceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Headless.Blobs.SignedUrl")
    );

    public PresignedBlobUrl CreateUrl(
        BlobSignedUrlAccess access,
        string? store,
        BlobLocation location,
        TimeSpan expiry,
        string? contentType = null,
        long? maxLength = null,
        string? fileName = null
    )
    {
        // The token stores whole milliseconds, so report the instant Read later enforces.
        var expiresAt = timeProvider.GetUtcNow().Add(expiry).TruncateToMilliseconds();
        var grant = new BlobSignedUrlGrant(access, store, location, expiresAt, contentType, maxLength, fileName);

        var token = Base64Url.EncodeToString(_protector.Value.Protect(_Serialize(grant)));
        var settings = options.Value;

        var url = new Uri(
            $"{settings.BaseUrl!.AbsoluteUri.TrimEnd('/')}{settings.RoutePrefix.TrimEnd('/')}/{token}",
            UriKind.Absolute
        );

        return new PresignedBlobUrl(url, expiresAt);
    }

    /// <summary>
    /// Verifies <paramref name="token"/> and returns why it is or is not usable for <paramref name="access"/>. The
    /// endpoint answers every failure with the same 404; the status only feeds its log entry.
    /// </summary>
    /// <param name="token">The token from the URL.</param>
    /// <param name="access">The operation the request asks for.</param>
    /// <param name="grant">The decoded grant whenever the token is authentic, even when it is rejected.</param>
    public BlobSignedUrlTokenStatus Read(string token, BlobSignedUrlAccess access, out BlobSignedUrlGrant? grant)
    {
        grant = null;

        try
        {
            grant = _Deserialize(_protector.Value.Unprotect(Base64Url.DecodeFromChars(token)));
        }
        catch (Exception e)
            when (e is FormatException or CryptographicException or EndOfStreamException or ArgumentException)
        {
            return BlobSignedUrlTokenStatus.Unreadable;
        }

        if (grant.Access != access)
        {
            return BlobSignedUrlTokenStatus.WrongOperation;
        }

        return grant.ExpiresAt <= timeProvider.GetUtcNow()
            ? BlobSignedUrlTokenStatus.Expired
            : BlobSignedUrlTokenStatus.Valid;
    }

    private static byte[] _Serialize(BlobSignedUrlGrant grant)
    {
        using var stream = new MemoryStream();

        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(_PayloadVersion);
            writer.Write((byte)grant.Access);
            _WriteNullable(writer, grant.Store);
            writer.Write(grant.Location.Container);
            writer.Write(grant.Location.Path);
            writer.Write(grant.ExpiresAt.ToUnixTimeMilliseconds());
            _WriteNullable(writer, grant.ContentType);
            writer.Write(grant.MaxLength.HasValue);

            if (grant.MaxLength.HasValue)
            {
                writer.Write(grant.MaxLength.Value);
            }

            _WriteNullable(writer, grant.FileName);
        }

        return stream.ToArray();
    }

    private static BlobSignedUrlGrant _Deserialize(byte[] payload)
    {
        using var reader = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);

        if (reader.ReadByte() != _PayloadVersion)
        {
            throw new FormatException("Unsupported signed blob URL payload version.");
        }

        var access = (BlobSignedUrlAccess)reader.ReadByte();
        var store = _ReadNullable(reader);
        var location = new BlobLocation(container: reader.ReadString(), path: reader.ReadString());
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64());
        var contentType = _ReadNullable(reader);
        long? maxLength = reader.ReadBoolean() ? reader.ReadInt64() : null;
        var fileName = _ReadNullable(reader);

        return new BlobSignedUrlGrant(access, store, location, expiresAt, contentType, maxLength, fileName);
    }

    private static void _WriteNullable(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);

        if (value is not null)
        {
            writer.Write(value);
        }
    }

    private static string? _ReadNullable(BinaryReader reader)
    {
        return reader.ReadBoolean() ? reader.ReadString() : null;
    }
}

internal enum BlobSignedUrlAccess : byte
{
    Download = 1,
    Upload = 2,
}

/// <summary>What a verified token grants: one verb on one blob of one store, until an instant.</summary>
/// <param name="Store">The named store, or <see langword="null"/> for the default (unkeyed) store.</param>
/// <param name="ContentType">
/// For an upload, the media type the request must declare; for a download, the media type the response declares.
/// </param>
/// <param name="MaxLength">For an upload, the largest body the request may send.</param>
/// <param name="FileName">For a download, the file name the response's <c>Content-Disposition</c> carries.</param>
internal sealed record BlobSignedUrlGrant(
    BlobSignedUrlAccess Access,
    string? Store,
    BlobLocation Location,
    DateTimeOffset ExpiresAt,
    string? ContentType,
    long? MaxLength,
    string? FileName
);

/// <summary>Why a signed-URL token is or is not usable for the request.</summary>
internal enum BlobSignedUrlTokenStatus
{
    Valid = 0,
    Unreadable = 1,
    WrongOperation = 2,
    Expired = 3,
}
