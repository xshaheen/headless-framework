// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Tus.Internal;

/// <summary>
/// Offers the store's root folder as a provisioned resource, so a deploy step creates it with
/// <c>resources provision -k TusDirectory</c> and a starting host only checks it.
/// </summary>
internal sealed class TusFileSystemProvisioner(TusFileSystemStoreOptions options) : IResourceProvisioner
{
    public string Kind => SetupTusFileSystem.DirectoryResourceKind;

    public string Name => options.BaseDirectoryPath;

    public Task ProvisionAsync(CancellationToken cancellationToken)
    {
        TusFileSystemPaths.CreateDirectory(options.BaseDirectoryPath, options.RestrictDirectoryAccess);

        return Task.CompletedTask;
    }

    // Writability is the one thing a serving host needs from the folder, and only a write proves it. The probe is
    // deleted as its handle closes, so the check leaves nothing behind.
    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        var root = options.BaseDirectoryPath;

        if (!Directory.Exists(root))
        {
            throw new ResourceProvisioningException(
                $"The tus upload folder '{root}' does not exist. Run 'resources provision -k {SetupTusFileSystem.DirectoryResourceKind}' to create it."
            );
        }

        var probe = Path.Combine(root, $".write-probe-{Guid.NewGuid():N}");

        try
        {
            var stream = new FileStream(
                probe,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose
            );

            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            throw new ResourceProvisioningException(
                $"The tus upload folder '{root}' is not writable by the host: {e.Message}",
                e
            );
        }
    }

    public Task PurgeAsync(CancellationToken cancellationToken)
    {
        var root = new DirectoryInfo(options.BaseDirectoryPath);

        if (!root.Exists)
        {
            return Task.CompletedTask;
        }

        foreach (var file in root.EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            file.Delete();
        }

        foreach (var directory in root.EnumerateDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();
            directory.Delete(recursive: true);
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(CancellationToken cancellationToken)
    {
        if (Directory.Exists(options.BaseDirectoryPath))
        {
            Directory.Delete(options.BaseDirectoryPath, recursive: true);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken)
    {
        var exists = Directory.Exists(options.BaseDirectoryPath);

        IReadOnlyList<KeyValuePair<string, string>> status =
        [
            new("folder", exists ? "exists" : "missing"),
            new("path", options.BaseDirectoryPath),
        ];

        return Task.FromResult(status);
    }
}
