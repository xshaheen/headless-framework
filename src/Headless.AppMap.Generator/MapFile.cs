// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.AppMap.Generator;

/// <summary>Reads and writes a map while another build of the same project may do the same.</summary>
internal static class MapFile
{
    /// <summary>The text, or <see langword="null"/> when there is no file.</summary>
    public static string? Read(string path)
    {
        try
        {
            using var file = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            using var reader = new StreamReader(file);

            return AppMapText.Normalize(reader.ReadToEnd());
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces the file as a whole, so nobody reads half of it. Two target frameworks of one host update one file at the
    /// same time.
    /// </summary>
    public static void Write(string path, string text)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, text);

        try
        {
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException
                && string.Equals(Read(path), text, StringComparison.Ordinal)
            )
        {
            // Windows refuses the second of two moves at one moment, and the first one wrote the same text.
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
