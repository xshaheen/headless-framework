// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.Checks;

namespace Headless.IO;

/// <summary>A helper class for Directory operations.</summary>
public static class DirectoryHelper
{
    #region Invalid DirectoryName Characters

    /// <summary>
    /// The set of characters not allowed in a directory name, shared with
    /// <see cref="FileNames.InvalidFileNameChars"/>: quote, angle brackets, pipe, colon, asterisk, question mark, both
    /// path separators (<c>\</c> and <c>/</c>), C0/DEL/C1 control characters (<c>U+0000</c>–<c>U+001F</c>,
    /// <c>U+007F</c>–<c>U+009F</c>), and Unicode bidirectional overrides/isolates (<c>U+202A</c>–<c>U+202E</c>,
    /// <c>U+2066</c>–<c>U+2069</c>). Used by <see cref="IsValidDirectoryName"/>.
    /// </summary>
    public static readonly SearchValues<char> InvalidDirectoryNameChars = FileNames.InvalidFileNameChars;

    #endregion

    #region Delete If Exists

    /// <summary>Deletes the empty directory at <paramref name="directory"/> if it exists.</summary>
    /// <param name="directory">The path of the directory to delete.</param>
    /// <exception cref="IOException">Thrown when the directory is not empty, is in use, or is read-only.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the caller does not have the required permission.</exception>
    public static void DeleteIfExists(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            Directory.Delete(directory);
        }
        catch (DirectoryNotFoundException)
        {
            // Another caller or process removed the directory between the existence check and deletion.
        }
    }

    /// <summary>Deletes the directory at <paramref name="directory"/> if it exists.</summary>
    /// <param name="directory">The path of the directory to delete.</param>
    /// <param name="recursive">
    /// <see langword="true"/> to delete the directory, its subdirectories, and all files; otherwise <see langword="false"/>.
    /// </param>
    /// <exception cref="IOException">Thrown when the directory is in use, is read-only, or (when <paramref name="recursive"/> is <see langword="false"/>) is not empty.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the caller does not have the required permission.</exception>
    public static void DeleteIfExists(string directory, bool recursive)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            Directory.Delete(directory, recursive);
        }
        catch (DirectoryNotFoundException)
        {
            // Another caller or process removed the directory between the existence check and deletion.
        }
    }

    #endregion

    #region Is Subdirectory Of

    /// <summary>
    /// Determines whether <paramref name="childDirectoryPath"/> is the same as, or a descendant of,
    /// <paramref name="parentDirectoryPath"/>.
    /// </summary>
    /// <param name="parentDirectoryPath">The path of the candidate parent (ancestor) directory.</param>
    /// <param name="childDirectoryPath">The path of the candidate child (descendant) directory.</param>
    /// <returns>
    /// <see langword="true"/> if the two paths are equal or <paramref name="childDirectoryPath"/> is nested under
    /// <paramref name="parentDirectoryPath"/>; otherwise <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="parentDirectoryPath"/> or <paramref name="childDirectoryPath"/> is <see langword="null"/>.</exception>
    public static bool IsSubDirectoryOf(string parentDirectoryPath, string childDirectoryPath)
    {
        Argument.IsNotNull(parentDirectoryPath);
        Argument.IsNotNull(childDirectoryPath);

        return IsSubDirectoryOf(new DirectoryInfo(parentDirectoryPath), new DirectoryInfo(childDirectoryPath));
    }

    /// <summary>
    /// Determines whether <paramref name="childDirectory"/> is the same as, or a descendant of,
    /// <paramref name="parentDirectory"/> by comparing their full paths.
    /// </summary>
    /// <param name="parentDirectory">The candidate parent (ancestor) directory.</param>
    /// <param name="childDirectory">The candidate child (descendant) directory.</param>
    /// <returns>
    /// <see langword="true"/> if the two directories have the same full path or <paramref name="childDirectory"/> is
    /// nested under <paramref name="parentDirectory"/>; otherwise <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="parentDirectory"/> or <paramref name="childDirectory"/> is <see langword="null"/>.</exception>
    public static bool IsSubDirectoryOf(DirectoryInfo parentDirectory, DirectoryInfo childDirectory)
    {
        Argument.IsNotNull(parentDirectory);
        Argument.IsNotNull(childDirectory);

        // File-name case sensitivity is platform-dependent: Windows (NTFS) and macOS (APFS, default) match
        // paths case-insensitively, while Linux is case-sensitive. Compare the same way the host filesystem
        // does so a differently-cased ancestor is still recognized on case-insensitive platforms.
        var comparison =
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        // DirectoryInfo.FullName keeps a trailing separator on non-root paths while Parent drops it.
        var normalizedParent = Path.TrimEndingDirectorySeparator(parentDirectory.FullName);

        for (var current = childDirectory; current is not null; current = current.Parent)
        {
            if (string.Equals(normalizedParent, Path.TrimEndingDirectorySeparator(current.FullName), comparison))
            {
                return true;
            }
        }

        return false;
    }

    #endregion

    #region Is Valid Directory Name

    /// <summary>
    /// Determines whether <paramref name="directoryName"/> is a single cross-platform directory name valid on
    /// Windows, macOS, and Linux: non-empty, not white space, not <c>.</c> or <c>..</c>, with no trailing dot or
    /// space, and containing none of <see cref="InvalidDirectoryNameChars"/>. Windows reserved device names such as
    /// <c>CON</c> are not checked.
    /// </summary>
    /// <param name="directoryName">The directory name to validate.</param>
    /// <returns>
    /// <see langword="true"/> if <paramref name="directoryName"/> is a valid directory name; otherwise
    /// <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="directoryName"/> is <see langword="null"/>.</exception>
    public static bool IsValidDirectoryName(string directoryName)
    {
        Argument.IsNotNull(directoryName);

        if (string.IsNullOrWhiteSpace(directoryName) || directoryName is "." or "..")
        {
            return false;
        }

        // Windows strips trailing dots and spaces when it resolves a path, so two names would mean one directory.
        if (directoryName[^1] is '.' or ' ')
        {
            return false;
        }

        // Vectorized scan over the whole span; the LINQ All(...Contains) form defeats SearchValues.
        return !directoryName.AsSpan().ContainsAny(InvalidDirectoryNameChars);
    }

    #endregion
}
