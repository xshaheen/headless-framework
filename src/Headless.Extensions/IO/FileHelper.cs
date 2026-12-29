// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Threading;

namespace Headless.IO;

/// <summary>A helper class for reading, writing, and deleting files on the local file system.</summary>
public static class FileHelper
{
    #region Save

    // A file held briefly by another process (an antivirus scan, an indexer) usually frees within a few hundred
    // milliseconds, so retries back off exponentially from 100 ms rather than using a short jittered window.
    private const int _IoMaxAttempts = 4;
    private static readonly TimeSpan _IoRetryBaseDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Saves each blob in <paramref name="blobs"/> as a file under <paramref name="directoryPath"/>, creating the
    /// directory if needed. Each save is attempted independently; a per-blob failure is captured in the
    /// returned array rather than thrown, so the array always has one entry per input blob.
    /// </summary>
    /// <param name="blobs">The blobs to save, each pairing a source stream with the file name to write it under.</param>
    /// <param name="directoryPath">The target directory; created if it does not already exist.</param>
    /// <param name="token">A token to observe while saving.</param>
    /// <returns>
    /// An array with one entry per input blob, in input order: <see langword="null"/> when the blob was saved, or the
    /// exception that its save raised. When <paramref name="token"/> is cancelled, the call still returns this array
    /// rather than throwing, with an <see cref="OperationCanceledException"/> in each unsaved slot and no files or
    /// subdirectories created for those entries.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="blobs"/> or <paramref name="directoryPath"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="blobs"/> or <paramref name="directoryPath"/> is empty.</exception>
    /// <exception cref="IOException">Thrown when <paramref name="directoryPath"/> cannot be created.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the caller lacks permission to create <paramref name="directoryPath"/>.</exception>
    public static async ValueTask<Exception?[]> SaveToLocalFileAsync(
        this IEnumerable<(Stream BlobStream, string BlobName)> blobs,
        string directoryPath,
        CancellationToken token = default
    )
    {
        Argument.IsNotNull(blobs);
        var items = blobs.AsIReadOnlyList();
        Argument.IsNotEmpty(items, paramName: nameof(blobs));
        Argument.IsNotNullOrEmpty(directoryPath);

        Directory.CreateDirectory(directoryPath);

        var failures = new Exception?[items.Count];

        // Bound concurrency so a large batch does not open unbounded FileStreams at once (amplified by the
        // per-file retry pipeline). Leave CancellationToken off ParallelOptions so cancellation does not throw
        // and discard the per-blob results; each unsaved entry captures OperationCanceledException instead.
        await Parallel
            .ForAsync(
                0,
                items.Count,
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                async (index, _) =>
                {
                    var (blobStream, blobName) = items[index];

                    try
                    {
                        await _BaseSaveFileAsync(blobStream, blobName, directoryPath, token).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        failures[index] = e;
                    }
                }
            )
            .ConfigureAwait(false);

        return failures;
    }

    /// <summary>
    /// Saves <paramref name="blobStream"/> as a file named <paramref name="blobName"/> under
    /// <paramref name="directoryPath"/>, creating the directory and any nested parent directories if needed.
    /// </summary>
    /// <remarks>
    /// The stream is staged to a temporary file in the target folder and moved into place only after every byte is
    /// written. An existing file is replaced as a whole, so a failed or cancelled save leaves it intact. Because the
    /// replacement is a new file, it receives the default permissions of a new file, and a symbolic link at the target
    /// path is replaced rather than followed. Transient <see cref="IOException"/> failures are retried during the copy
    /// only when <paramref name="blobStream"/> can seek; moving the finished file into place is retried for every
    /// stream on transient <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>.
    /// </remarks>
    /// <param name="blobStream">The source stream to write.</param>
    /// <param name="blobName">
    /// The relative file name to write under <paramref name="directoryPath"/>; may include relative subdirectories,
    /// must not end with a directory separator or a <c>.</c> segment, and must not contain path traversal sequences or
    /// be rooted.
    /// </param>
    /// <param name="directoryPath">The target directory; created if it does not already exist.</param>
    /// <param name="token">A token to observe while saving.</param>
    /// <returns>A task that represents the asynchronous save operation.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="blobStream"/> is <see langword="null"/>, or when <paramref name="directoryPath"/> or <paramref name="blobName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="directoryPath"/> is empty, when <paramref name="blobName"/> is empty or white space,
    /// or when <paramref name="blobName"/> is not a valid relative file path (it ends with a directory separator or a
    /// <c>.</c> segment, contains traversal sequences, or is rooted).
    /// </exception>
    /// <exception cref="IOException">Thrown when the directory or file cannot be created or written after retries are exhausted.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the caller lacks permission to create or write the file.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="token"/> is cancelled.</exception>
    public static async ValueTask SaveToLocalFileAsync(
        this Stream blobStream,
        string blobName,
        string directoryPath,
        CancellationToken token = default
    )
    {
        Argument.IsNotNullOrEmpty(directoryPath);

        await _BaseSaveFileAsync(blobStream, blobName, directoryPath, token).ConfigureAwait(false);
    }

    private static async ValueTask _BaseSaveFileAsync(
        Stream blobStream,
        string blobName,
        string directoryPath,
        CancellationToken token
    )
    {
        Argument.IsNotNull(blobStream);
        Argument.IsNotNullOrWhiteSpace(blobName);
        _EnsureSafePathSegment(blobName);

        token.ThrowIfCancellationRequested();

        var filePath = Path.Combine(directoryPath, blobName);
        var targetDirectory = Path.GetDirectoryName(filePath) ?? directoryPath;
        Directory.CreateDirectory(targetDirectory);

        // Keep the staging name independent of the target name so a long file name plus a suffix cannot exceed the
        // 255-byte file name limit on common file systems.
        var temporaryFilePath = Path.Combine(targetDirectory, $".{Guid.NewGuid():N}.tmp");

        try
        {
            // Only a seekable stream can be rewound to the start after a partial read; retrying a non-seekable
            // stream would silently truncate the saved file.
            var copyMaxAttempts = blobStream.CanSeek ? _IoMaxAttempts : 1;

            await TransientRetry
                .RunAsync(
                    ct => writeTemporaryFileAsync((temporaryFilePath, blobStream), ct),
                    _IsTransientCopyException,
                    copyMaxAttempts,
                    _GetRetryDelay,
                    TimeProvider.System,
                    token
                )
                .ConfigureAwait(false);

            await TransientRetry
                .RunAsync(
                    _ =>
                    {
                        File.Move(temporaryFilePath, filePath, overwrite: true);
                        return ValueTask.CompletedTask;
                    },
                    _IsTransientMoveException,
                    _IoMaxAttempts,
                    _GetRetryDelay,
                    TimeProvider.System,
                    token
                )
                .ConfigureAwait(false);
        }
        finally
        {
            _DeleteTemporaryFile(temporaryFilePath);
        }

        return;

        static async ValueTask writeTemporaryFileAsync(
            (string TemporaryFilePath, Stream BlobStream) state,
            CancellationToken ct
        )
        {
            // Reset position so every retry attempt writes the full stream from the start; the retry
            // can re-invoke this delegate after a partial write that advanced the source position.
            if (state.BlobStream.CanSeek && state.BlobStream.Position != 0)
            {
                state.BlobStream.Seek(0, SeekOrigin.Begin);
            }

            // Stage into a private temporary file with FileShare.None so readers never observe a partial write.
            await using var fileStream = new FileStream(
                state.TemporaryFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true
            );
            await state.BlobStream.CopyToAsync(fileStream, ct).ConfigureAwait(false);
            await fileStream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static TimeSpan _GetRetryDelay(int failedAttempt)
    {
        return _IoRetryBaseDelay * Math.Pow(2, failedAttempt - 1);
    }

    private static bool _IsTransientCopyException(Exception exception)
    {
        // Derived IOException subtypes (such as DirectoryNotFoundException, PathTooLongException, or
        // StreamSizeLimitExceededException) report permanent failures that retrying cannot clear.
        return exception.GetType() == typeof(IOException);
    }

    private static bool _IsTransientMoveException(Exception exception)
    {
        // Windows reports UnauthorizedAccessException when replacing a file briefly held open by another process.
        return exception.GetType() == typeof(IOException) || exception is UnauthorizedAccessException;
    }

    private static void _DeleteTemporaryFile(string path)
    {
        try
        {
            // A no-op after a successful move because the temporary file is no longer at this path.
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup so a delete failure never hides the primary copy or move exception.
        }
    }

    private static void _EnsureSafePathSegment(string blobName)
    {
        // Defense in depth: the name is combined with the target directory via Path.Combine, so a name
        // containing traversal sequences or a rooted/absolute path could escape the directory and write
        // anywhere on disk. Path.IsPathRooted rejects every rooted form for the current platform, including
        // Windows drive-qualified (C:\x, D:/x, C:x) and UNC (\\server\share) names that a bare '/' or '\'
        // prefix check would miss. A trailing separator (a backslash on every platform) and a final '.' segment
        // name a directory rather than a file and must be refused before parent directories are created. Mirrors
        // Headless.Blobs PathValidation semantics, kept local to avoid a dependency on the Blobs packages.
        var isSafePathSegment = !(
            blobName.Contains("../", StringComparison.Ordinal)
            || blobName.Contains("..\\", StringComparison.Ordinal)
            || blobName.Contains("/..", StringComparison.Ordinal)
            || blobName.Contains("\\..", StringComparison.Ordinal)
            || blobName.StartsWith("..", StringComparison.Ordinal)
            || blobName.EndsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(blobName)
            || Path.EndsInDirectorySeparator(blobName)
            || blobName is "." or [.., '\\'] or [.., '/' or '\\', '.']
        );

        Argument.IsTrue(
            isSafePathSegment,
            "The file name must be a relative path to a file, without traversal sequences and not ending in a "
                + "directory separator or a '.' segment.",
            nameof(blobName)
        );
    }

    #endregion

    #region Delete If Exists

    /// <summary>Deletes the file at <paramref name="filePath"/> if it exists.</summary>
    /// <param name="filePath">Path of the file.</param>
    /// <returns><see langword="true"/> if the file existed and was deleted; <see langword="false"/> if it did not exist.</returns>
    /// <exception cref="IOException">Thrown when the file is in use or cannot be deleted.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the caller lacks permission, or the path is a directory or read-only file.</exception>
    public static bool DeleteIfExists(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        File.Delete(filePath);

        return true;
    }

    #endregion

    #region Read Content

    /// <summary>
    /// Opens a text file, reads its entire content as a string, decoding it without a byte-order mark, then closes the file.
    /// </summary>
    /// <param name="path">The file to open for reading.</param>
    /// <param name="cancellationToken">A token to observe while reading.</param>
    /// <returns>The file content as a string, or <see langword="null"/> when the file is empty.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="path"/> is <see langword="null"/>.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the file at <paramref name="path"/> is not found.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when the directory in <paramref name="path"/> is not found.</exception>
    /// <exception cref="IOException">Thrown when an I/O error occurs while reading the file.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the caller lacks permission to read the file.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled.</exception>
    public static async Task<string?> ReadFileWithoutBomAsync(
        string path,
        CancellationToken cancellationToken = default
    )
    {
        var bytes = await ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);

        return StringHelper.ConvertFromBytesWithoutBom(bytes);
    }

    /// <summary>Opens a binary file, reads its entire content into a byte array, and then closes the file.</summary>
    /// <param name="path">The file to open for reading.</param>
    /// <param name="cancellationToken">A token to observe while reading.</param>
    /// <returns>A byte array containing the entire content of the file.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="path"/> is <see langword="null"/>.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the file at <paramref name="path"/> is not found.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when the directory in <paramref name="path"/> is not found.</exception>
    /// <exception cref="IOException">Thrown when an I/O error occurs while reading the file.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the caller lacks permission to read the file.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled.</exception>
    public static Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default)
    {
        return File.ReadAllBytesAsync(path, cancellationToken);
    }

    /// <summary>Opens a text file, reads all lines of the file, and then closes the file.</summary>
    /// <param name="path">The file to open for reading.</param>
    /// <param name="encoding">Encoding of the file. Default is UTF8</param>
    /// <param name="fileMode">Specifies how the operating system should open a file. Default is Open</param>
    /// <param name="fileAccess">
    /// Defines constants for read, write, or read/write access to a file. Default
    /// is Read
    /// </param>
    /// <param name="fileShare">
    /// Contains constants for controlling the kind of access other FileStream objects can have to the
    /// same file. Default is Read
    /// </param>
    /// <param name="bufferSize">Length of StreamReader buffer. Default is 4096.</param>
    /// <param name="fileOptions">
    /// Indicates FileStream options. Default is Asynchronous (The file is to be used for
    /// asynchronous reading.) and SequentialScan (The file is to be accessed sequentially from beginning
    /// to end.)
    /// </param>
    /// <param name="cancellationToken">A token to observe while reading.</param>
    /// <returns>An array containing all lines of the file, one element per line.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file at <paramref name="path"/> is not found.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when the directory in <paramref name="path"/> is not found.</exception>
    /// <exception cref="IOException">Thrown when an I/O error occurs while reading the file.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the caller lacks permission to read the file.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled.</exception>
    public static async Task<string[]> ReadAllLinesAsync(
        string path,
        Encoding? encoding = null,
        FileMode fileMode = FileMode.Open,
        FileAccess fileAccess = FileAccess.Read,
        FileShare fileShare = FileShare.Read,
        int bufferSize = 4096,
        FileOptions fileOptions = FileOptions.Asynchronous | FileOptions.SequentialScan,
        CancellationToken cancellationToken = default
    )
    {
        encoding ??= Encoding.UTF8;

        var lines = new List<string>();

        await using (var stream = new FileStream(path, fileMode, fileAccess, fileShare, bufferSize, fileOptions))
        using (var reader = new StreamReader(stream, encoding))
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                lines.Add(line);
            }
        }

        return lines.AsArray();
    }

    #endregion
}
