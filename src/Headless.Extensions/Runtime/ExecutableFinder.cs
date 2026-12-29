// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.Versioning;
using Headless.Checks;

namespace Headless;

/// <summary>Resolves the absolute path of an executable by searching the <c>PATH</c> environment variable.</summary>
public static class ExecutableFinder
{
    /// <summary>
    /// Searches for <paramref name="executableName"/> across the non-empty entries of the <c>PATH</c> environment
    /// variable (and the optional <paramref name="workingDirectory"/> first). On Unix platforms, candidates must have
    /// at least one execute permission bit set; on Windows, <c>PATHEXT</c> extensions are required and probed even
    /// when <paramref name="executableName"/> contains a dot (such as <c>python3.12</c>).
    /// </summary>
    /// <param name="executableName">The executable file name to locate, with or without an extension.</param>
    /// <param name="workingDirectory">An optional directory searched before the <c>PATH</c> entries.</param>
    /// <returns>
    /// The full path of the first matching executable, or <see langword="null"/> when no match is found on any search path.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="executableName"/> is null, empty, or whitespace.</exception>
    // https://docs.microsoft.com/en-us/windows-server/administration/windows-commands/path
    public static string? GetFullExecutablePath(string executableName, string? workingDirectory = null)
    {
        Argument.IsNotNullOrWhiteSpace(executableName);

        var isWindows = OperatingSystem.IsWindows();
        var separator = isWindows ? ';' : ':';
        var extensions = isWindows
            ? _ParsePathExtensions(Environment.GetEnvironmentVariable("PATHEXT"), separator)
            : [];

        var searchPaths = _EnumerateSearchPaths(
            workingDirectory,
            Environment.GetEnvironmentVariable("PATH"),
            separator,
            isWindows
        );

        foreach (var searchPath in searchPaths)
        {
            var result = _TryFindInDirectory(executableName, searchPath, extensions, isWindows);

            if (result is not null)
            {
                return Path.GetFullPath(result);
            }
        }

        return null;
    }

    private static string[] _ParsePathExtensions(string? pathExt, char separator)
    {
        if (string.IsNullOrWhiteSpace(pathExt))
        {
            return [".COM", ".EXE", ".BAT", ".CMD"];
        }

        return pathExt.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static IEnumerable<string> _EnumerateSearchPaths(
        string? workingDirectory,
        string? pathValue,
        char separator,
        bool isWindows
    )
    {
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var cleanedWorkingDir = isWindows ? workingDirectory.Trim().Trim('"') : workingDirectory;

            if (!string.IsNullOrWhiteSpace(cleanedWorkingDir))
            {
                yield return cleanedWorkingDir;
            }
        }

        if (string.IsNullOrEmpty(pathValue))
        {
            yield break;
        }

        foreach (var rawEntry in pathValue.Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = isWindows ? rawEntry.Trim().Trim('"') : rawEntry;

            if (!string.IsNullOrWhiteSpace(entry))
            {
                yield return entry;
            }
        }
    }

    private static string? _TryFindInDirectory(
        string executableName,
        string directory,
        string[] extensions,
        bool isWindows
    )
    {
        var fullPath = Path.Combine(directory, executableName);

        if (!isWindows)
        {
            return File.Exists(fullPath) && _IsExecutableUnixFile(fullPath) ? fullPath : null;
        }

        var hasPathExt = extensions.Any(ext => executableName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

        if (hasPathExt && File.Exists(fullPath))
        {
            return fullPath;
        }

        foreach (var extension in extensions)
        {
            var pathWithExt = fullPath + extension;

            if (File.Exists(pathWithExt))
            {
                return pathWithExt;
            }
        }

        return null;
    }

    private static bool _IsExecutableUnixFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        return _HasUnixExecuteBit(path);
    }

    [UnsupportedOSPlatform("windows")]
    private static bool _HasUnixExecuteBit(string path)
    {
        try
        {
            const UnixFileMode executeMask =
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

            return (File.GetUnixFileMode(path) & executeMask) != UnixFileMode.None;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
