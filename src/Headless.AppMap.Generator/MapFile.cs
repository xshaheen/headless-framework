// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.AppMap.Generator;

/// <summary>Reads and writes a map while another build of the same project may do the same.</summary>
internal static class MapFile
{
    private const int _Attempts = 10;

    private static readonly TimeSpan _Pause = TimeSpan.FromMilliseconds(50);

    /// <summary>The text, or <see langword="null"/> when there is no file.</summary>
    public static string? Read(string path) => _Retry(() => _Read(path), _Wait);

    /// <summary>
    /// Replaces the file as a whole, so nobody reads half of it. Two target frameworks of one host update one file at the
    /// same time.
    /// </summary>
    /// <param name="path">The file. Its folder may not exist yet.</param>
    /// <param name="text">The whole text.</param>
    /// <param name="wait">Waits before another attempt. A test passes its own.</param>
    public static void Write(string path, string text, Action? wait = null)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
        }

        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, text);

        try
        {
            _Retry(() => _Replace(path, temporary, text), wait ?? _Wait);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string? _Read(string path)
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

    private static bool _Replace(string path, string temporary, string text)
    {
        try
        {
            File.Move(temporary, path, overwrite: true);

            return true;
        }
        catch (Exception exception)
            when (_IsInUse(exception) && string.Equals(_Read(path), text, StringComparison.Ordinal))
        {
            // Windows refuses the second of two moves at one moment, and the first one wrote the same text.
            return false;
        }
    }

    // Windows refuses to replace a file that another build has open, and to open one that it replaces. Both take a moment.
    private static T _Retry<T>(Func<T> action, Action wait)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception exception) when (attempt < _Attempts && _IsInUse(exception))
            {
                wait();
            }
        }
    }

    private static bool _IsInUse(Exception exception) => exception is IOException or UnauthorizedAccessException;

    private static void _Wait() => Thread.Sleep(_Pause);
}
