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
    /// A committed removal: from here on the upload is being removed, whatever its deadline or expiry says. A removal
    /// writes this file first and deletes it last, so one that stops part-way is found and finished. Empty when a
    /// cleanup pass committed it and the observers are still to be told; any text says that nobody is.
    /// </summary>
    public const string RemovingExtension = ".removing";

    /// <summary>The bytes reserved for an upload whose length is deferred.</summary>
    public const string ReservedExtension = ".reserved";

    /// <summary>
    /// Where a chunk with a declared checksum starts, from before its first byte is stored until its verification
    /// answers. The bytes past it do not count as received.
    /// </summary>
    public const string UnverifiedExtension = ".unverified";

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
    /// <see langword="false"/> when the upload was deleted meanwhile. The sidecar is then not left behind, except the
    /// commitment to the removal, which the delete or the next cleanup pass removes last.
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
        var temporary = $"{path}.tmp-{Guid.NewGuid():N}";

        try
        {
            await _WriteNewAsync(temporary, content, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        catch (FileNotFoundException)
        {
            // Only a delete of the whole upload removes another call's temporary file.
            return false;
        }
        catch
        {
            _TryDelete(temporary);

            throw;
        }

        // A delete removes the data file before it looks for sidecars: while the data file is there, such a delete still
        // finds this one, and once it is gone, this one may have come too late.
        if (File.Exists(Path.Combine(folder, fileId)))
        {
            return true;
        }

        // The delete that removed the data file may still be running, or may stop: without its commitment, nothing would
        // lead a pass to the sidecars it leaves.
        if (!string.Equals(extension, RemovingExtension, StringComparison.Ordinal))
        {
            File.Delete(path);
        }

        return false;
    }

    /// <summary>
    /// Deletes every file of an upload: the data file first, then its sidecars and what a stopped write left of their
    /// temporary files, and the commitment to the removal last, so a delete that stops part-way is found again.
    /// </summary>
    public static void DeleteUpload(string folder, string fileId)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        File.Delete(Path.Combine(folder, fileId));

        var removing = fileId + RemovingExtension;

        foreach (var path in Directory.EnumerateFiles(folder, fileId + ".*"))
        {
            var name = Path.GetFileName(path);

            // The pattern ignores case on some systems, and an id from a custom provider may differ from another by case.
            if (
                name.StartsWith(fileId + ".", StringComparison.Ordinal)
                && !string.Equals(name, removing, StringComparison.Ordinal)
            )
            {
                File.Delete(path);
            }
        }

        File.Delete(Path.Combine(folder, removing));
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

    /// <summary>Writes a new file that a delete of its upload may remove meanwhile, on Windows too.</summary>
    private static async Task _WriteNewAsync(string path, string content, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);

        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(content), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes a temporary file without hiding the failure that made it useless.</summary>
    private static void _TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The delete of the upload removes it.
        }
    }
}
