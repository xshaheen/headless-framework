// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Sms.Dev.Internal;

/// <summary>
/// Host-scoped keyed write lock that serializes appends across all development SMS senders targeting the same file.
/// </summary>
internal sealed class DevSmsFileWriteLocks : IDisposable
{
    private readonly KeyedAsyncLock _locks = new();

    public ValueTask<KeyedAsyncLock.Releaser> LockAsync(string filePath, CancellationToken cancellationToken)
    {
        return _locks.LockAsync(_NormalizeKey(filePath), cancellationToken);
    }

    public void Dispose()
    {
        _locks.Dispose();
    }

    private static string _NormalizeKey(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);

        // Case-insensitive file systems map paths differing only in casing to the same file.
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? fullPath.ToUpperInvariant() : fullPath;
    }
}
