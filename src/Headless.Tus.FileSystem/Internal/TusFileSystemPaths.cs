// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus.Internal;

/// <summary>
/// The store's folder layout. tusdotnet's disk store keeps an upload as a data file named by its id plus sidecar
/// files named <c>{id}.{kind}</c>; this store adds its own sidecars beside them, and keeps each tenant's uploads in
/// <c>.tenants/{tenant}/</c> under the root.
/// </summary>
/// <remarks>
/// A file id never contains a dot (tusdotnet names the data file by the id and takes a sidecar's id as its name
/// without the extension), so a file name with no dot is a data file and every other file is a sidecar or a
/// temporary file.
/// </remarks>
internal static class TusFileSystemPaths
{
    /// <summary>The folder under the root that holds one folder per tenant. A file id cannot start with a dot.</summary>
    public const string TenantsFolder = ".tenants";

    // tusdotnet's own sidecars. Their names are not part of tusdotnet's public contract; a test pins them.
    public const string UploadLengthExtension = ".uploadlength";
    public const string MetadataExtension = ".metadata";
    public const string ExpirationExtension = ".expiration";

    /// <summary>
    /// A finished upload's removal deadline. Until the finish is recorded it holds the retention instead, which counts
    /// from the last write once every byte is stored.
    /// </summary>
    public const string RetentionExtension = ".retention";

    /// <summary>A consumer's claim on a finished upload: its token and when it expires.</summary>
    public const string ClaimExtension = ".claim";

    /// <summary>
    /// A committed removal of a finished upload: from here on the upload is being removed. Empty when a cleanup pass
    /// committed it, and not empty when a consumer did, for whom no observer is told.
    /// </summary>
    public const string RemovingExtension = ".removing";

    /// <summary>The bytes reserved for an upload whose length is deferred.</summary>
    public const string ReservedExtension = ".reserved";

    /// <summary>
    /// Where a chunk with a declared checksum starts, from before its first byte is stored until its verification
    /// answers. The bytes past it do not count as received.
    /// </summary>
    public const string UnverifiedExtension = ".unverified";

    /// <summary>
    /// The sidecars this store adds, which tusdotnet's own delete does not remove, in the order a delete removes them.
    /// The commitment goes last, so a consumer that repeats a removal that stopped part-way still finds it.
    /// </summary>
    public static readonly string[] OwnSidecars =
    [
        RetentionExtension,
        ClaimExtension,
        ReservedExtension,
        UnverifiedExtension,
        RemovingExtension,
    ];

    // Follows a sidecar's name in the name of the temporary file it is written through.
    private const string _TemporaryMark = ".tmp-";

    // Every kind of sidecar, tusdotnet's first. A file of any other kind is not this store's to delete.
    private static readonly string[] _SidecarKinds =
    [
        UploadLengthExtension,
        MetadataExtension,
        ExpirationExtension,
        ".uploadconcat",
        ".chunkstart",
        ".chunkcomplete",
        .. OwnSidecars,
    ];

    public static string Sidecar(string folder, string fileId, string extension)
    {
        return Path.Combine(folder, fileId + extension);
    }

    /// <summary>The tenant folders under <paramref name="root"/>, with the tenant each belongs to.</summary>
    public static IEnumerable<(string Folder, string? TenantId)> EnumerateFolders(string root)
    {
        yield return (root, null);

        var tenants = Path.Combine(root, TenantsFolder);

        if (!Directory.Exists(tenants))
        {
            yield break;
        }

        foreach (var folder in Directory.EnumerateDirectories(tenants))
        {
            yield return (folder, Path.GetFileName(folder));
        }
    }

    /// <summary>The ids of the uploads in <paramref name="folder"/>: every file whose name has no dot.</summary>
    public static IEnumerable<string> EnumerateFileIds(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        return Directory
            .EnumerateFiles(folder)
            .Select(Path.GetFileName)
            .Where(static name => !string.IsNullOrEmpty(name) && !name.Contains('.', StringComparison.Ordinal))
            .Select(static name => name!);
    }

    /// <summary>
    /// The sidecars in <paramref name="folder"/> with no data file beside them, and what stopped writes left of their
    /// temporary files, by the id of the upload they were stored for. A file of any other name is not listed.
    /// </summary>
    /// <remarks>
    /// A listing is no snapshot: an upload created meanwhile can be missing from it, so ask <see cref="IsDeleted"/>
    /// before deleting any of them.
    /// </remarks>
    public static ILookup<string, string> FindLeftovers(string folder)
    {
        var names = Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder).Select(static path => Path.GetFileName(path)).ToList()
            : [];
        var uploads = names
            .Where(static name => !name.Contains('.', StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        return names
            .Select(static name => (FileId: _GetSidecarOwner(name), Name: name))
            .Where(file => file.FileId is not null && !uploads.Contains(file.FileId))
            .ToLookup(static file => file.FileId!, file => Path.Combine(folder, file.Name), StringComparer.Ordinal);
    }

    /// <summary>Whether the upload is gone: it exists exactly as long as its data file does.</summary>
    /// <remarks>
    /// <see cref="File.Exists(string)"/> also answers <see langword="false"/> when the file system cannot tell, and
    /// the files of an upload that still exists would then be deleted.
    /// </remarks>
    /// <exception cref="IOException">Thrown when the file system cannot tell.</exception>
    public static bool IsDeleted(string folder, string fileId)
    {
        try
        {
            _ = File.GetAttributes(Path.Combine(folder, fileId));

            return false;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
    }

    /// <summary>
    /// Creates <paramref name="path"/> when it is missing. With <paramref name="restrict"/>, a Unix folder is
    /// readable only by the host's account, including one that already existed.
    /// </summary>
    public static void CreateDirectory(string path, bool restrict)
    {
        if (!restrict || OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);

            return;
        }

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        Directory.CreateDirectory(path, ownerOnly);

        // CreateDirectory leaves an existing folder's mode alone.
        if (File.GetUnixFileMode(path) != ownerOnly)
        {
            File.SetUnixFileMode(path, ownerOnly);
        }
    }

    /// <summary>
    /// Writes a sidecar of an existing upload through a temporary file that is moved over it, so a crash leaves either
    /// the old content or the new one, never a torn file.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the upload was deleted meanwhile. The sidecar is then not left behind.
    /// </returns>
    public static async Task<bool> TryWriteSidecarAsync(
        string folder,
        string fileId,
        string extension,
        string content,
        CancellationToken cancellationToken
    )
    {
        var path = Sidecar(folder, fileId, extension);
        var temporary = $"{path}{_TemporaryMark}{Guid.NewGuid():N}";

        try
        {
            await File.WriteAllTextAsync(temporary, content, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        catch (FileNotFoundException)
        {
            // Only a cleanup pass that found the upload deleted removes another call's temporary file.
            return false;
        }
        catch
        {
            File.Delete(temporary);

            throw;
        }

        if (!IsDeleted(folder, fileId))
        {
            return true;
        }

        // The delete may have looked for this file before it was there.
        File.Delete(path);

        return false;
    }

    /// <summary>Reads a sidecar, or <see langword="null"/> when it does not exist.</summary>
    public static async Task<string?> ReadOptionalAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            // Readers hold no lock. Windows refuses to delete a file that is open without this sharing, so a client asking
            // for the offset could fail the request that settles the chunk.
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            await using (stream.ConfigureAwait(false))
            {
                using var reader = new StreamReader(stream);

                return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// The id of the upload a sidecar or its temporary file belongs to, or <see langword="null"/> for any other file.
    /// </summary>
    private static string? _GetSidecarOwner(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);

        if (dot <= 0)
        {
            return null;
        }

        var kind = name.AsSpan(dot);
        var temporary = kind.IndexOf(_TemporaryMark, StringComparison.Ordinal);

        if (temporary > 0)
        {
            kind = kind[..temporary];
        }

        foreach (var known in _SidecarKinds)
        {
            if (kind.SequenceEqual(known))
            {
                return name[..dot];
            }
        }

        return null;
    }
}
