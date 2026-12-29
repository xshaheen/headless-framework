// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.ClaimCheck.Internal;

/// <summary>
/// Stores claimed bodies in the configured container of an <see cref="IBlobStorage"/>, one blob per claim, and reads
/// them back only from the folder of the message that names them.
/// </summary>
/// <remarks>
/// The store is resolved on first use, so registration order does not matter, and a tenant-scoped store is unwrapped:
/// cleanup runs with no tenant, and a consumer may run under another tenant than the publisher.
/// </remarks>
internal sealed class BlobMessageClaimCheck(
    IServiceProvider services,
    IOptions<ClaimCheckOptions> options,
    ClaimCheckReplayWindow replayWindow,
    TimeProvider timeProvider,
    IGuidGenerator guidGenerator
) : IMessageClaimCheck
{
    private const string _ContentType = "application/octet-stream";

    private readonly Lazy<IBlobStorage> _storage = new(() => ResolveStorage(services, options.Value));

    /// <summary>Gets the blob storage claimed bodies live in, unwrapped from any tenant scope.</summary>
    public IBlobStorage Storage => _storage.Value;

    /// <summary>Gets the container claimed bodies live in.</summary>
    public string Container => options.Value.Container;

    public async ValueTask<string> StoreAsync(
        MessageClaimStoreContext context,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken
    )
    {
        var now = timeProvider.GetUtcNow();
        _ThrowIfOutlivesRetention(context, now);

        var location = new BlobLocation(
            Container,
            ClaimCheckBlobPath.NewPath(context.MessageName, guidGenerator.Create())
        );
        var stream = MemoryMarshal.TryGetArray(body, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(body.ToArray(), writable: false);

        await using (stream.ConfigureAwait(false))
        {
            await Storage
                .UploadAsync(location, stream, _ContentType, metadata: null, cancellationToken)
                .ConfigureAwait(false);
        }

        return location.Container + "/" + location.Path;
    }

    public async ValueTask<byte[]?> ReadAsync(string messageName, string location, CancellationToken cancellationToken)
    {
        var blob = _Locate(messageName, location);
        var download = await Storage.OpenReadStreamAsync(blob, cancellationToken).ConfigureAwait(false);
        if (download is null)
        {
            return null;
        }

        await using (download.ConfigureAwait(false))
        {
            var buffer =
                download.ContentLength is { } length && length >= 0 && length <= Array.MaxLength
                    ? new MemoryStream((int)length)
                    : new MemoryStream();
            await using (buffer.ConfigureAwait(false))
            {
                await download.Stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

                // A buffer sized from the reported length holds exactly the body once full, so it is returned as is
                // instead of copied a second time.
                return
                    buffer.TryGetBuffer(out var written)
                    && written.Offset == 0
                    && written.Count == written.Array!.Length
                    ? written.Array
                    : buffer.ToArray();
            }
        }
    }

    public async ValueTask<bool> ExistsAsync(string messageName, string location, CancellationToken cancellationToken)
    {
        return await Storage.ExistsAsync(_Locate(messageName, location), cancellationToken).ConfigureAwait(false);
    }

    internal static IBlobStorage ResolveStorage(IServiceProvider services, ClaimCheckOptions options)
    {
        var storage = options.StorageKey is { } key
            ? services.GetRequiredKeyedService<IBlobStorage>(key)
            : services.GetRequiredService<IBlobStorage>();

        return storage is IScopedBlobStorage scoped ? scoped.Unscoped : storage;
    }

    // A location outside this host's container may still be readable on a host configured for it, so it is retried;
    // one outside the message's own folder points at another message's body, so it never is.
    private BlobLocation _Locate(string messageName, string location)
    {
        var slash = location.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            throw new MessageClaimCheckException(
                $"The claim-check location of message '{messageName}' names no container, so its body cannot be located."
            );
        }

        var container = location[..slash];
        if (!string.Equals(container, Container, StringComparison.Ordinal))
        {
            throw new MessageClaimCheckUnavailableException(
                $"The claimed body of message '{messageName}' is in container '{container}', but this host's claim check uses '{Container}'. Configure the same container on every publisher and consumer."
            );
        }

        var path = location[(slash + 1)..];
        if (
            !ClaimCheckBlobPath.IsClaimPath(path)
            || !path.StartsWith(ClaimCheckBlobPath.FolderOf(messageName), StringComparison.Ordinal)
        )
        {
            throw new MessageClaimCheckException(
                $"The claim-check location of message '{messageName}' does not point into that message's folder, so its body is not read."
            );
        }

        return new BlobLocation(container, path);
    }

    private void _ThrowIfOutlivesRetention(MessageClaimStoreContext context, DateTimeOffset now)
    {
        var retention = options.Value.Retention;
        var wait = context.NotBefore is { } notBefore && notBefore > now ? notBefore - now : TimeSpan.Zero;
        var window = replayWindow.Value;

        if (wait > retention || window > retention - wait)
        {
            throw new InvalidOperationException(
                $"Message '{context.MessageName}' is due in {wait}, and with its replay window of {window} its claimed body would have to outlive the claim-check retention of {retention}. Send it sooner, or raise ClaimCheckOptions.Retention."
            );
        }
    }
}
