// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.FileSystem;

/// <summary>
/// Registers the file-system store for the upload endpoint scenarios the way an application does, through
/// <c>UseFileSystem</c>, over a folder of its own that the scenario's provisioning step creates.
/// </summary>
internal sealed class TusFileSystemUploadLayerBackend : ITusUploadLayerConformanceBackend
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"headless-tus-fs-{Guid.NewGuid():N}");

    // tusdotnet's disk store keeps the metadata in a file and sets no limit of its own, so this is a length a
    // client can still send in one request's headers on a server with default limits.
    public int MaxMetadataLength => 16 * 1024;

    public void ConfigureServices(IServiceCollection services) { }

    public void UseStore(HeadlessTusSetupBuilder tus)
    {
        tus.UseFileSystem(options => options.BaseDirectoryPath = _root);
    }

    public Task<IReadOnlyList<string>> ListStoredNamesAsync(CancellationToken cancellationToken)
    {
        // Named from the folder above the root, with '/' separators, as an object store names a key under a prefix.
        var parent = Path.GetDirectoryName(_root)!;
        IReadOnlyList<string> names = Directory.Exists(_root)
            ?
            [
                .. Directory
                    .EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(parent, path).Replace('\\', '/')),
            ]
            : [];

        return Task.FromResult(names);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        return ValueTask.CompletedTask;
    }
}

// The shared upload endpoint scenarios over the file-system store an application registers through UseFileSystem.

public sealed class TusFileSystemUploadLayerConformanceTests()
    : TusUploadLayerConformanceTestsBase(() => new TusFileSystemUploadLayerBackend());
