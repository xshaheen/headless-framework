// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Checks;
using Headless.Primitives;

namespace Headless.Blobs;

/// <summary>
/// Shared helpers for blob storage providers.
/// </summary>
public static class BlobStorageHelpers
{
    public const string UploadDateMetadataKey = "uploadDate";
    public const string ExtensionMetadataKey = "extension";

    /// <summary>
    /// Reserved object-key suffix used by file-system and SFTP providers to store blob metadata in
    /// a companion ("sidecar") file next to its content. Blob keys ending in this suffix are rejected at
    /// <see cref="BlobLocation"/> construction so user blobs do not collide with a sidecar.
    /// </summary>
    public const string SidecarSuffix = ".hlmeta";

    /// <summary>Returns <see langword="true"/> when <paramref name="key"/> is reserved for sidecar metadata (ends with <see cref="SidecarSuffix"/>).</summary>
    public static bool IsSidecarKey(string key)
    {
        return key.EndsWith(SidecarSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a unique temporary sibling of <paramref name="path"/> for a write that is renamed over the final path
    /// once complete.
    /// </summary>
    /// <remarks>
    /// The name ends in <see cref="SidecarSuffix"/>, so listings and deletes skip it like any sidecar and no
    /// <see cref="BlobLocation"/> can name it. The random part keeps concurrent uploads of one key apart.
    /// </remarks>
    public static string BuildTempUploadPath(string path)
    {
        return $"{path}.{Guid.NewGuid():N}.tmp{SidecarSuffix}";
    }

    /// <summary>Returns <see langword="true"/> when any <c>/</c>-delimited segment is reserved for sidecar metadata.</summary>
    public static bool HasSidecarSegment(string key)
    {
        // Span scan: Split('/') allocated a substring per segment on every blob operation in every
        // provider (this runs from key validation on upload/download/delete/exists/info alike).
        var path = key.AsSpan();

        while (!path.IsEmpty)
        {
            var separator = path.IndexOf('/');

            var segment = separator < 0 ? path : path[..separator];

            if (!segment.IsEmpty && segment.EndsWith(SidecarSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            path = separator < 0 ? [] : path[(separator + 1)..];
        }

        return false;
    }

    /// <summary>
    /// Returns a copy of <paramref name="metadata"/> with the framework-internal keys
    /// (<see cref="UploadDateMetadataKey"/>, <see cref="ExtensionMetadataKey"/>) removed, so callers see only the
    /// metadata they supplied. Returns <see langword="null"/> when nothing user-supplied remains.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ToUserMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);

        foreach (var pair in metadata)
        {
            if (
                string.Equals(pair.Key, UploadDateMetadataKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.Key, ExtensionMetadataKey, StringComparison.OrdinalIgnoreCase)
            )
            {
                continue;
            }

            result[pair.Key] = pair.Value;
        }

        return result.Count == 0 ? null : result;
    }

    [return: NotNullIfNotNull(nameof(path))]
    public static string? NormalizePath(string? path)
    {
        return path?.Replace('\\', '/');
    }

    /// <summary>
    /// Builds the effective metadata stored with an upload: a fresh copy of the caller's <paramref name="metadata"/>
    /// (never mutated, because the caller's dictionary may be shared across a <c>BulkUploadAsync</c> batch) with
    /// the framework bookkeeping keys (<see cref="UploadDateMetadataKey"/>, <see cref="ExtensionMetadataKey"/>)
    /// layered on top so they are always present regardless of what the caller supplied.
    /// </summary>
    /// <param name="metadata">The caller-supplied metadata, if any.</param>
    /// <param name="uploadDate">The upload timestamp recorded under <see cref="UploadDateMetadataKey"/>.</param>
    /// <param name="path">The blob path whose extension is recorded under <see cref="ExtensionMetadataKey"/>.</param>
    /// <returns>A new dictionary holding the caller's entries plus the two framework keys.</returns>
    public static Dictionary<string, string> BuildEffectiveMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        DateTimeOffset uploadDate,
        string path
    )
    {
        var effective = metadata is null
            ? [with(StringComparer.Ordinal)]
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);

        effective[UploadDateMetadataKey] = uploadDate.ToString("O");
        effective[ExtensionMetadataKey] = Path.GetExtension(path);

        return effective;
    }

    /// <summary>
    /// Recovers a blob's upload timestamp from its stored <paramref name="metadata"/> — the
    /// <see cref="UploadDateMetadataKey"/> value written by <see cref="BuildEffectiveMetadata"/> in round-trip
    /// (<c>"o"</c>) format — or returns <paramref name="fallback"/> when the key is absent or unparsable. The lookup
    /// honors the dictionary's own key comparer, so providers whose backend changes key casing pass a
    /// case-insensitive dictionary.
    /// </summary>
    /// <param name="metadata">The blob's stored metadata (framework keys intact), if any.</param>
    /// <param name="fallback">The provider-specific fallback timestamp.</param>
    /// <returns>The parsed upload date, or <paramref name="fallback"/>.</returns>
    public static DateTimeOffset ParseUploadDate(IReadOnlyDictionary<string, string>? metadata, DateTimeOffset fallback)
    {
        if (
            metadata is not null
            && metadata.TryGetValue(UploadDateMetadataKey, out var value)
            && DateTimeOffset.TryParseExact(
                value,
                "o",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var parsed
            )
        )
        {
            return parsed;
        }

        return fallback;
    }

    /// <summary>
    /// Returns the index of the item with the ordinal-largest key in <paramref name="items"/> — the eviction
    /// candidate in the filesystem-like providers' bounded page-window listing scans. The comparison is
    /// <see cref="string.CompareOrdinal(string, string)"/>, matching the window's sort order.
    /// </summary>
    /// <typeparam name="T">The window item type.</typeparam>
    /// <param name="items">The non-empty window.</param>
    /// <param name="keySelector">Selects an item's sort key.</param>
    /// <returns>The index of the max-key item.</returns>
    public static int IndexOfMaxKey<T>(IReadOnlyList<T> items, Func<T, string> keySelector)
    {
        var maxIndex = 0;

        for (var i = 1; i < items.Count; i++)
        {
            if (string.CompareOrdinal(keySelector(items[i]), keySelector(items[maxIndex])) > 0)
            {
                maxIndex = i;
            }
        }

        return maxIndex;
    }

    /// <summary>
    /// Turns a glob <paramref name="pattern"/> (<c>*</c> = any run of characters, <c>?</c> = any single character)
    /// into a predicate that tests whole blob keys. This is the single shared client-side matcher layered over
    /// <see cref="IBlobStorage.ListAsync"/>: providers own no private glob matcher of their own.
    /// </summary>
    /// <param name="pattern">The glob pattern.</param>
    /// <returns>A predicate returning <see langword="true"/> when a key matches <paramref name="pattern"/>.</returns>
    /// <remarks>
    /// Matching is ordinal, and neither wildcard matches a line feed. A test takes at most time proportional to the
    /// key's length times the pattern's, however many <c>*</c> the pattern has.
    /// </remarks>
    public static Func<string, bool> CreateGlobMatcher(string pattern)
    {
        Argument.IsNotNull(pattern);

        return key => _MatchesGlob(Argument.IsNotNull(key), pattern);
    }

    private static bool _MatchesGlob(string key, string pattern)
    {
        var keyIndex = 0;
        var patternIndex = 0;

        // Where to resume after a mismatch: the text after the last *, and the first key character it has not taken.
        // Only the last * ever needs to take more, because each earlier one already stopped at the first place where
        // the text after it fits.
        var resumePattern = -1;
        var resumeKey = 0;

        while (keyIndex < key.Length)
        {
            if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                resumePattern = ++patternIndex;
                resumeKey = keyIndex;
            }
            else if (
                patternIndex < pattern.Length
                && (pattern[patternIndex] == '?' ? key[keyIndex] != '\n' : pattern[patternIndex] == key[keyIndex])
            )
            {
                keyIndex++;
                patternIndex++;
            }
            else if (resumePattern >= 0 && key[resumeKey] != '\n')
            {
                keyIndex = ++resumeKey;
                patternIndex = resumePattern;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }

    /// <summary>
    /// Returns the literal (wildcard-free) head of a glob <paramref name="pattern"/>: the substring up to the first
    /// <c>*</c> or <c>?</c>, or the whole pattern when it contains no wildcard. Usable as a server-pushed prefix to
    /// narrow enumeration before the client-side matcher runs.
    /// </summary>
    /// <param name="pattern">The glob pattern.</param>
    /// <returns>The longest non-wildcard prefix of <paramref name="pattern"/>.</returns>
    public static string GetLiteralPrefix(string pattern)
    {
        var wildcardIndex = pattern.IndexOfAny(['*', '?']);

        return wildcardIndex < 0 ? pattern : pattern[..wildcardIndex];
    }

    /// <summary>
    /// Returns the directory part of a listing <paramref name="prefix"/>: everything up to and including its last
    /// <c>/</c>, or an empty string when the prefix names no directory. A provider that stores keys as a directory
    /// tree starts enumeration there instead of walking the whole container, since every matching key lives below it.
    /// </summary>
    /// <param name="prefix">The resolved key prefix, or <see langword="null"/> for no prefix.</param>
    /// <returns>The prefix's directory part ending in <c>/</c>, or an empty string.</returns>
    public static string GetPrefixDirectory(string? prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return "";
        }

        var lastSlash = prefix.LastIndexOf('/', StringComparison.Ordinal);

        // A leading slash ("/x") names no directory below the container root.
        return lastSlash <= 0 ? "" : prefix[..(lastSlash + 1)];
    }

    /// <summary>
    /// Wraps a provider's native listing cursor (a sorted page's start-after key, a native S3/Azure continuation
    /// token, or a Redis scan cursor) in the shared opaque token envelope, so every provider's malformed-token
    /// failure shape is the same clean <see cref="ArgumentException"/> from <see cref="DecodeContinuationToken"/>.
    /// </summary>
    public static string EncodeContinuationToken(string nativeCursor)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(nativeCursor));
    }

    /// <summary>Decodes a continuation token produced by <see cref="EncodeContinuationToken"/>.</summary>
    /// <exception cref="ArgumentException">The token is not a valid token produced by this provider.</exception>
    public static string? DecodeContinuationToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(token));
        }
        catch (FormatException e)
        {
            // A continuation token may round-trip through an untrusted boundary (such as a web pagination cursor), so a
            // malformed or forged token must fail as a contract error rather than leaking the FormatException out of ListAsync.
            throw new ArgumentException(
                "The continuation token is not a valid opaque token produced by this provider.",
                nameof(token),
                e
            );
        }
    }

    /// <summary>
    /// Runs a per-item bulk operation over <paramref name="items"/> with bounded parallelism, returning one
    /// <see cref="BlobBulkResult"/> per input indexed to its enumeration position (so <c>results[i]</c> always
    /// describes <c>items[i]</c> even though the parallel bodies start out of order). For each item it builds the
    /// validated <see cref="BlobLocation"/> from <paramref name="container"/> + <paramref name="pathSelector"/>, runs
    /// <paramref name="body"/>, and records whether it found the blob. An unaddressable key or any throw other than the
    /// caller's cancellation — including a backend-internal timeout <see cref="OperationCanceledException"/> that does
    /// not carry the caller's token — fails that one item without aborting the batch. This is the shared orchestration
    /// for the providers' <c>BulkUpload</c>/<c>BulkDelete</c> per-item paths.
    /// </summary>
    /// <param name="container">The top-level container the items are addressed in.</param>
    /// <param name="items">The items to process; an empty collection returns an empty result list.</param>
    /// <param name="maxParallelism">The maximum number of items processed concurrently.</param>
    /// <param name="pathSelector">Selects each item's container-relative object key.</param>
    /// <param name="body">
    /// The per-item operation. Receives the validated location and the item, and returns <see langword="false"/> when the
    /// blob does not exist.
    /// </param>
    /// <param name="cancellationToken">A token that aborts the whole batch when cancelled.</param>
    /// <returns>One <see cref="BlobBulkResult"/> per input item, position-aligned with <paramref name="items"/>.</returns>
    public static async ValueTask<IReadOnlyList<BlobBulkResult>> RunBulkAsync<T>(
        string container,
        IReadOnlyCollection<T> items,
        int maxParallelism,
        Func<T, string> pathSelector,
        Func<BlobLocation, T, CancellationToken, ValueTask<bool>> body,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (items.Count == 0)
        {
            return [];
        }

        var list = items.AsIReadOnlyList();
        var results = new BlobBulkResult[list.Count];

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallelism,
            CancellationToken = cancellationToken,
        };

        await Parallel
            .ForAsync(0, list.Count, options, async (i, ct) =>
            {
                var item = list[i];
                var path = pathSelector(item);

                try
                {
                    // Build the location (validates) inside the body so an unaddressable key (traversal sequence
                    // or reserved sidecar suffix) fails that one item only, never the whole batch.
                    var location = new BlobLocation(container, path);
                    results[i] = await body(location, item, ct).ConfigureAwait(false)
                        ? BlobBulkResult.Succeeded(location)
                        : BlobBulkResult.NotFound(location);
                }
                catch (OperationCanceledException)
                    when (cancellationToken.IsCancellationRequested || ct.IsCancellationRequested)
                {
                    // Only the caller's cancellation aborts the batch (ct is the loop token linked to it). A
                    // backend-internal timeout also surfaces as an OCE (for example HttpClient's
                    // TaskCanceledException) while neither caller token is cancelled — that is the item's failure,
                    // not a batch abort.
                    throw;
                }
                catch (Exception e)
                {
                    results[i] = BlobBulkResult.Failed(container, path, e);
                }
            })
            .ConfigureAwait(false);

        return results;
    }

    /// <summary>
    /// Shared control flow for providers whose Move is a non-atomic copy-then-delete (AWS, Azure, file system,
    /// SFTP; Redis moves atomically server-side and does not use this). The caller resolves both endpoints and
    /// short-circuits its provider-specific self-move check first: resolved-identifier equality is
    /// backend-specific (bucket+key, container+key, full path) and is never derived here. The helper owns the
    /// shared semantics: reject an occupied destination, copy, delete the source, and compensate on a faulted
    /// source delete:
    /// <list type="bullet">
    /// <item><description>The source delete returning <see langword="false"/> (source already absent — a concurrent
    /// delete raced the move) is a completed move: the destination holds the data, so it is kept and the move
    /// reports success.</description></item>
    /// <item><description>The source delete throwing triggers a rollback guarded by re-checking the source: the
    /// destination copy is rolled back only when the source is confirmed intact; when the source is confirmed gone
    /// the destination is the sole surviving copy and is kept; when the re-check itself fails, data-safety bias
    /// skips the rollback (worst case two copies survive, never zero) and the delete exception propagates.
    /// </description></item>
    /// </list>
    /// </summary>
    /// <param name="destinationExistsAsync">Checks whether the destination blob already exists.</param>
    /// <param name="copyAsync">Copies source to destination; <see langword="false"/> when the source is missing.</param>
    /// <param name="deleteSourceAsync">Deletes the source blob; <see langword="false"/> when it was already absent.</param>
    /// <param name="sourceExistsAsync">Re-checks the source blob after a faulted delete. Invoked with
    /// <see cref="CancellationToken.None"/> so compensation still runs when the move itself was cancelled.</param>
    /// <param name="rollbackDestinationAsync">Best-effort delete of the destination copy, receiving the
    /// source-delete exception; it must swallow (and log) its own failure.</param>
    /// <param name="logDestinationKeptSourceGone">Logs that a faulted source delete left the source gone and the
    /// destination copy was kept (source residue such as a metadata sidecar may remain).</param>
    /// <param name="logSourceCheckFailed">Logs that the source re-check failed and the rollback was skipped.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the blob now lives at the destination and is gone from the source.</returns>
    public static async ValueTask<bool> MoveViaCopyThenDeleteAsync(
        Func<CancellationToken, ValueTask<bool>> destinationExistsAsync,
        Func<CancellationToken, ValueTask<bool>> copyAsync,
        Func<CancellationToken, ValueTask<bool>> deleteSourceAsync,
        Func<CancellationToken, ValueTask<bool>> sourceExistsAsync,
        Func<Exception, ValueTask> rollbackDestinationAsync,
        Action<Exception> logDestinationKeptSourceGone,
        Action<Exception> logSourceCheckFailed,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (await destinationExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            // Reject an occupied destination: Move never overwrites. This also guarantees the compensating delete
            // below can only ever remove the copy this Move just created, never prior destination content.
            return false;
        }

        if (!await copyAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            // The delete result is intentionally not acted on: false means the source was already absent (a
            // concurrent delete raced the move), and the destination already holds the data — the move is complete.
            // Rolling back here would destroy the only remaining copy.
            _ = await deleteSourceAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (Exception deleteException)
        {
            bool? sourceIntact = null;

            try
            {
                // CancellationToken.None: compensation must still run when the move itself was cancelled.
                sourceIntact = await sourceExistsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception checkException)
            {
                logSourceCheckFailed(checkException);
            }

            if (sourceIntact is false)
            {
                // The delete faulted after the source blob was already removed (for example on sidecar residue):
                // the destination is the sole surviving copy — keep it; rolling back would leave zero copies.
                logDestinationKeptSourceGone(deleteException);

                return true;
            }

            if (sourceIntact is true)
            {
                // Roll back only on a confirmed-intact source: the original remains authoritative, so deleting the
                // copy this Move just created cannot lose data.
                await rollbackDestinationAsync(deleteException).ConfigureAwait(false);
            }

            // sourceIntact is null (the re-check failed): data-safety bias — skip the rollback so the worst case is
            // two surviving copies, never zero.
            throw;
        }
    }

    /// <summary>Counts successful deletes and throws when a bulk delete returned per-entry failures.</summary>
    public static int CountDeletedOrThrow(IReadOnlyCollection<BlobBulkResult> results, string operation)
    {
        var failures = results.Select(static result => result.Exception).OfType<Exception>().ToList();

        if (failures.Count > 0)
        {
            throw new AggregateException($"{operation} failed for {failures.Count} blob(s).", failures);
        }

        return results.Count(static result => result.Outcome is BlobBulkOutcome.Succeeded);
    }

    /// <summary>
    /// Builds an <c>attachment</c> <c>Content-Disposition</c> value (RFC 6266) naming <paramref name="fileName"/>:
    /// <c>attachment; filename="&lt;ASCII fallback&gt;"; filename*=UTF-8''&lt;percent-encoded name&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Clients that understand <c>filename*</c> (RFC 5987) use the exact name, including non-ASCII text such as
    /// Arabic. The quoted <c>filename</c> is for the rest: every character outside printable ASCII, and the quote,
    /// backslash, and percent sign, become <c>_</c>, so the fallback needs no escaping and no client percent-decodes
    /// it into a different name.
    /// </remarks>
    /// <param name="fileName">The file name; validated by <see cref="PresignedDownloadOptions.FileName"/>.</param>
    public static string BuildAttachmentContentDisposition(string fileName)
    {
        Argument.IsNotNullOrWhiteSpace(fileName);

        var builder = new StringBuilder((fileName.Length * 4) + 40);
        builder.Append("attachment; filename=\"");

        foreach (var rune in fileName.EnumerateRunes())
        {
            builder.Append(
                rune.Value is >= 0x20 and < 0x7F and not '"' and not '\\' and not '%' ? (char)rune.Value : '_'
            );
        }

        builder.Append("\"; filename*=UTF-8''");

        // RFC 5987 attr-char: everything else, including every byte of a multi-byte UTF-8 sequence, is percent-encoded.
        foreach (var b in Encoding.UTF8.GetBytes(fileName))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || "!#$&+-.^_`|~".Contains((char)b, StringComparison.Ordinal))
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }
}
